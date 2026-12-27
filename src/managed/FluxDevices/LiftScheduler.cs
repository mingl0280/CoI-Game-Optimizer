using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports.Io;
using Mafi.Core.Simulation;
using Roster=Mafi.Collections.LystMutableDuringIter<Mafi.Core.Entities.IEntityWithSimUpdate>;
using Ring=Mafi.Collections.Queueue<Mafi.Core.Factory.Zippers.ZipBuffProduct>;

namespace CoISimProfiler;

internal sealed partial class FluxDevices
{
    private static class LiftApi
    {
        private static AccessTools.FieldRef<Lift,T> F<T>(string name)=>AccessTools.FieldRefAccess<Lift,T>(name);
        internal static readonly AccessTools.FieldRef<Lift,Ring> Queue=F<Ring>("m_outputBuffer");
        internal static readonly AccessTools.FieldRef<Lift,MixedPile> Pending=F<MixedPile>("m_pendingInput");
        internal static readonly AccessTools.FieldRef<Lift,SimStep> PendingAt=F<SimStep>("m_pendingInputStep");
        internal static readonly AccessTools.FieldRef<Lift,ISimLoopEvents> Clock=F<ISimLoopEvents>("m_simLoopEvents");
        internal static readonly AccessTools.FieldRef<Lift,Duration> Power=F<Duration>("m_consumePowerFor");
        internal static readonly AccessTools.FieldRef<Lift,Duration> Delay=F<Duration>("m_delay");
        internal static readonly AccessTools.FieldRef<Lift,Percent> Speed=F<Percent>("m_animationSpeed");
        internal static readonly AccessTools.FieldRef<Lift,Quantity> Units=F<Quantity>("<QuantityInOutputBuffer>k__BackingField");
        internal static readonly AccessTools.FieldRef<Lift,IElectricityConsumer> Consumer=F<IElectricityConsumer>("m_electricityConsumer");
        internal static readonly AccessTools.FieldRef<Lift,bool> Missing=F<bool>("m_isMissingPower");
        internal static readonly AccessTools.FieldRef<Lift,bool> Low=F<bool>("m_canWorkOnLowPower");
        internal static readonly AccessTools.FieldRef<Lift,IoPortData?> Exit=F<IoPortData?>("m_outputPort");
        internal static readonly Duration ActiveTime=(Duration)AccessTools.Field(typeof(Lift),"CONSUME_POWER_FOR").GetValue(null)!;
        internal static readonly Func<Lift,bool> Release=(Func<Lift,bool>)AccessTools.DeclaredMethod(typeof(Lift),"tryReleaseFirstProduct")
            .CreateDelegate(typeof(Func<Lift,bool>));
    }
    private static class LiftGateApi
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int Register(IntPtr context,IntPtr slots,int count,[In]int[] edges,int words);
        internal static readonly Register fr_lifts=ResidentLibrary.Bind<Register>(nameof(fr_lifts));
    }
    private sealed class Route
    {
        internal readonly Lift Target;
        internal readonly int Order,Slot;
        internal Route(Lift target,int order,int slot) { Target=target; Order=order; Slot=slot; }
    }
    [ThreadStatic] private static FluxDevices? guard;
    private Dictionary<int,Route>? liftIndex;
    private Route[] routeList=Array.Empty<Route>();
    private int[] liftStops=new int[2];
    private GCHandle stopPin;
    private bool liftSteps;
    private Route? pendingRoute;
    private long updated,waiting,stopped,merged,original,admitted,paused,invalidated;

    private static bool CompatibleLift()
    {
        var mod=typeof(Lift).Module;
        if(mod.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b")) return false;
        bool Match(int rid,int bytes)
        {
            var m=mod.ResolveMethod(0x06000000|rid)!;
            return m.DeclaringType==typeof(Lift) && m.GetMethodBody()?.GetILAsByteArray()?.Length==bytes &&
                   !(Harmony.GetPatchInfo(m)?.Owners.Count>0);
        }
        if(!Match(0x8a57,328) || !Match(0x8a59,59) || !Match(0x8a5a,202) || !Match(0x8a5b,483)) return false;
        var version=AccessTools.DeclaredMethod(typeof(Ring),"incVersion");
        return version?.GetMethodBody()?.GetILAsByteArray()?.Length==1 && !(Harmony.GetPatchInfo(version)?.Owners.Count>0);
    }
    private static MethodBase LiftEdit(int rid)=>typeof(Lift).Module.ResolveMethod(0x06000000|rid)!;
    internal static void InstallLiftGuard(Harmony h)
    {
        if(!CompatibleLift()) return;
        var patch=new HarmonyMethod(typeof(FluxDevices),nameof(InvalidateLift)){priority=Priority.First};
        foreach(int rid in new[]{0x8a5f,0x8a64}) // ReversePorts, clearAllProducts
        {
            var m=LiftEdit(rid);
            if(m.DeclaringType!=typeof(Lift) || Harmony.GetPatchInfo(m)?.Owners.Count>0)
                throw new NotSupportedException("Unrecognized lift edit");
            h.Patch(m,prefix:patch);
        }
    }
    private static void InvalidateLift(Lift __instance)
    {
        var self=guard;
        if(self?.liftIndex==null || !self.liftIndex.TryGetValue(__instance.Id.Value,out var route)) return;
        self.liftStops[route.Slot]=0;
        ++self.invalidated;
    }

    private void ConfigureLifts(Roster entries,bool fast,bool gates,IoPortData[][] outputs)
    {
        if(!(fast || gates) || !CompatibleLift()) return;
        liftSteps=fast;
        if(!gates) return;
        var patch=AccessTools.DeclaredMethod(typeof(FluxDevices),nameof(InvalidateLift));
        foreach(int rid in new[]{0x8a5f,0x8a64})
            if(Harmony.GetPatchInfo(LiftEdit(rid))?.Prefixes.Any(p=>p.PatchMethod==patch)!=true)
                throw new NotSupportedException("Missing lift invalidation guard");
        var ready=new Dictionary<int,int>();
        for(int i=0;i<entries.Count;++i)
            if(entries[i] is Lift lift && lift.GetType()==typeof(Lift) && !lift.IsDestroyed && lift.IsConstructed)
                ready.Add(lift.Id.Value,i);
        var byId=new Dictionary<int,Route>();
        var links=new List<int>();
        for(int row=0;row<outputs.Length;++row)
        for(int port=0;port<outputs[row].Length;++port)
        {
            if(!(outputs[row][port].ConnectedTo.ValueOrNull is Lift target)) continue;
            int id=target.Id.Value;
            if(!ready.TryGetValue(id,out int order) || !ReferenceEquals(entries[order],target)) continue;
            if(!byId.TryGetValue(id,out var route))
            {
                route=new Route(target,order,byId.Count+2);
                byId.Add(id,route);
            }
            links.Add(row); links.Add(port); links.Add(route.Slot);
        }
        if(links.Count==0) return;
        liftIndex=byId;
        routeList=byId.Values.ToArray();
        liftStops=new int[byId.Count+2];
        stopPin=GCHandle.Alloc(liftStops,GCHandleType.Pinned);
        if(LiftGateApi.fr_lifts(ctx,stopPin.AddrOfPinnedObject(),liftStops.Length,links.ToArray(),links.Count)!=1)
            throw new NotSupportedException("Lift proof binding failed");
    }
    private bool Closed(Lift l)
    {
        ref var pending=ref LiftApi.Pending(l);
        return !pending.IsEmpty && (LiftApi.PendingAt(l).Value!=now || !pending.CanStackMore);
    }
    private void BeginLifts()
    {
        if(liftIndex==null) return;
        guard=this;
        pendingRoute=null;
        // Until the lift's own position the only writes to a full pending
        // slot keep it closed. The two edit methods cancel that proof first.
        foreach(var route in routeList) liftStops[route.Slot]=Closed(route.Target)?route.Order:0;
    }
    private void EndLifts()
    {
        if(ReferenceEquals(guard,this)) guard=null;
        pendingRoute=null;
    }
    private void ReleaseLifts()
    {
        EndLifts();
        if(stopPin.IsAllocated) stopPin.Free();
    }
    private void PublishLastLift()
    {
        var route=pendingRoute;
        if(route==null) return;
        pendingRoute=null;
        liftStops[route.Slot]=Closed(route.Target)?int.MaxValue:0;
    }

    // Called after Advance(i), instead of item.SimUpdate() when true.
    // If only the native gate option is selected, leave the whole update
    // alone and inspect the result immediately before the next advance.
    internal bool TryLift(Lift l)
    {
        PublishLastLift();
        if(liftIndex!=null) liftIndex.TryGetValue(l.Id.Value,out pendingRoute);
        if(!liftSteps || l.GetType()!=typeof(Lift) || !l.IsConstructed || l.IsDestroyed) return false;
        ++updated;
        var animation=l.AnimationStatesProvider;
        if(!l.IsEnabled) { animation.Pause(); ++paused; return true; }
        ref var power=ref LiftApi.Power(l);
        ref var n=ref LiftApi.Units(l);
        if(n.IsPositive && power.IsPositive) animation.Step(LiftApi.Speed(l),Percent.Zero);
        else animation.Pause();
        while(n.IsPositive && ReleaseOne(l)) power=LiftApi.ActiveTime;
        ref var pending=ref LiftApi.Pending(l);
        if(!pending.IsEmpty && n<l.MaxBufferSize)
        {
            LiftApi.Queue(l).Enqueue(new ZipBuffProduct(pending,LiftApi.Clock(l).CurrentStep));
            n+=pending.Quantity;
            pending=MixedPile.None;
            ++admitted;
        }
        if(power.IsPositive)
        {
            bool failed=!LiftApi.Consumer(l).TryConsume(LiftApi.Low(l));
            LiftApi.Missing(l)=failed;
            if(!failed) power-=Duration.OneTick;
        }
        return true;
    }

    private bool ReleaseOne(Lift l)
    {
        var q=LiftApi.Queue(l);
        var step=LiftApi.Clock(l).CurrentStep;
        var delay=LiftApi.Delay(l);
        var first=q.Peek();
        if(step-first.EnqueuedAtStep<delay) { ++waiting; return false; }
        var dest=LiftApi.Exit(l);
        if(dest.HasValue && dest.Value.ConnectedTo.ValueOrNull is IEntityWithSimUpdate target)
        {
            int id=target.Id.Value;
            if(lane.Owns(id) && ReferenceEquals(rows[ids[id]-1],target) &&
                !Open(ids[id]-1,dest.Value.ConnectedPortToken.PortIndex))
            {
                // The T/Z gate is pure, reads no lift state, and was just
                // established to be closed. Preserve the stock merge even
                // on refusal. Two pops then push-front equal one pop plus
                // an overwrite of the second slot, with the original age.
                if(q.Count>1 && !first.Pile.HasMembers)
                {
                    var next=q[1];
                    if(step-next.EnqueuedAtStep>=delay && next.Pile.Product==first.Pile.Product && !next.Pile.HasMembers)
                    {
                        var combo=MixedPile.FromPlain(first.Pile.Product,first.Pile.Quantity+next.Pile.Quantity);
                        q.Dequeue();
                        q.GetRefFirst()=new ZipBuffProduct(combo,first.EnqueuedAtStep);
                        ++merged;
                    }
                }
                ++stopped;
                return false;
            }
        }
        ++original;
        return LiftApi.Release(l);
    }
    private string LiftReport()=>
        $" fd_lift_step={(liftSteps?1:0)} fd_lift_links={routeList.Length} fd_lift_tries={liftStops[0]} fd_lift_denied={liftStops[1]} fd_lift_edits={invalidated} fd_lift_rows={updated} fd_lift_late={waiting} fd_lift_full={stopped} fd_lift_pairs={merged} fd_lift_stock={original} fd_lift_admit={admitted} fd_lift_paused={paused}";
}
