using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Entities;
using Mafi.Core.Factory;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports;
using Mafi.Core.Ports.Io;
using Mafi.Core.Simulation;
using Ports = Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.Core.Ports.Io.IoPortData>;

namespace CoISimProfiler;

// Event-driven transport scheduling. Inactive rows own no inventory copy.
// A sleep proof is either an empty queue or a complete, read-only refusal by
// every outbound gate. The reverse graph revokes proofs before the upstream
// cursor can observe an opening. Machine/storage/lift replies are never cached.
internal static partial class Flux
{
    private static AccessTools.FieldRef<T,V> Field<T,V>(string name) where T:class =>
        AccessTools.FieldRefAccess<T,V>(name);
    private static readonly AccessTools.FieldRef<Transport,bool> Pending = Field<Transport,bool>("m_pendingEndsRefresh");
    private static readonly AccessTools.FieldRef<Transport,bool> Packed = Field<Transport,bool>("m_allProductsAreImmediatelyBehindFirstProduct");
    private static readonly AccessTools.FieldRef<Transport,int> Stop = Field<Transport,int>("m_endStopIndex");
    private static readonly AccessTools.FieldRef<Transport,IoPortData> Exit = Field<Transport,IoPortData>("m_endOutputPortFast");
    private static readonly AccessTools.FieldRef<Transport,ProductivityCounter> Count = Field<Transport,ProductivityCounter>("m_productivityCounter");
    private static readonly AccessTools.FieldRef<Transport,bool> Low = Field<Transport,bool>("m_powerLow");
    private static readonly AccessTools.FieldRef<MiniZipper,Quantity> Total = Field<MiniZipper,Quantity>("m_quantityInInputBuffer");
    private static readonly AccessTools.FieldRef<MiniZipper,Ports> Output = Field<MiniZipper,Ports>("m_connectedOutputPortsCache");
    private static readonly AccessTools.FieldRef<MiniZipper,int> Cursor = Field<MiniZipper,int>("m_lastUsedOutputPortIndex");
    private static readonly AccessTools.FieldRef<MiniZipper,SimStep[]> Times = Field<MiniZipper,SimStep[]>("m_inputBufferSteps");
    private static readonly AccessTools.FieldRef<MiniZipper,MixedPile> Reserve = Field<MiniZipper,MixedPile>("m_reservePile");
    private static readonly AccessTools.FieldRef<MiniZipper,SimStep> Stamp = Field<MiniZipper,SimStep>("m_reserveStep");
    private static readonly AccessTools.FieldRef<MiniZipper,ISimLoopEvents> HubClock = Field<MiniZipper,ISimLoopEvents>("m_simLoopEvents");
    private static readonly AccessTools.FieldRef<EntitiesManager,ISimLoopEvents> Clock = Field<EntitiesManager,ISimLoopEvents>("m_simLoopEvents");

    private enum Op:byte { Live, FreeBelt, FullBelt, FreeHub, FullHub, DeviceBelt, DeviceHub }
    private struct Link
    {
        internal int Upstream, Next;
    }
    private sealed partial class Map
    {
        internal readonly EntitiesManager Manager;
        internal readonly ISimLoopEvents Events;
        internal readonly IEntityWithSimUpdate[] Owners;
        internal readonly Op[] Program;
        // Slot zero in these tables means no row / no edge.
        private readonly int[] ids, first;
        private Link[] incoming;
        private int used;
        private readonly bool[] watching;
        private readonly int[] quantities;
        internal int Last;
        internal bool Invalid;

        internal Map(EntitiesManager manager,IEntityWithSimUpdate[] items,int n,int now)
        {
            Manager=manager; Events=Clock(manager);
            Last=now;
            Owners=new IEntityWithSimUpdate[n];
            Array.Copy(items,Owners,n);
            Program=new Op[n];
            if(Circuit.mode!=0) devices=new Demand[n];
            quantities=new int[n]; watching=new bool[n];
            first=new int[n]; incoming=new Link[Math.Max(2,n+1)];
            int max=0;
            for(int i=0;i<n;++i)
            {
                var e=Owners[i];
                if(!(e is Transport || e is MiniZipper)) continue;
                int id=e.Id.Value;
                if((uint)id<=MaxId) max=Math.Max(max,id);
            }
            ids=new int[max+1];
            for(int i=0;i<n;++i)
            {
                var e=Owners[i];
                if(!(e is Transport || e is MiniZipper)) continue;
                int id=e.Id.Value;
                if((uint)id>=(uint)ids.Length) continue;
                ids[id]=ids[id]==0?i+1:-1; // an ambiguous ID cannot participate
            }
            // One-time topology compilation. Every sleeper's output must
            // map to the exact receiver reference in this simulation roster.
            for(int i=0;i<n;++i)
            {
                var e=Owners[i];
                if(e is Transport b && b.GetType()==typeof(Transport)) Connect(i,Exit(b));
                else if(e is MiniZipper z)
                {
                    var exits=Output(z);
                    if(!exits.IsEmpty)
                        for(int k=0;k<exits.Length;++k) Connect(i,exits[k]);
                }
            }
            for(int i=0;i<n;++i) Arm(i,now);
        }
        private const uint MaxId=2097151;
        private int Find(IEntity? target)
        {
            if(!(target is Transport || target is MiniZipper)) return -1;
            int id=target.Id.Value;
            if((uint)id>=(uint)ids.Length) return -1;
            int index=ids[id]-1;
            return index>=0 && ReferenceEquals(Owners[index],target) ? index : -1;
        }
        private void Connect(int from,IoPortData port)
        {
            int to=Find(port.ConnectedTo.ValueOrNull);
            if(to<0) return;
            if(++used==incoming.Length) Array.Resize(ref incoming,checked(used*2));
            incoming[used]=new Link{Upstream=from,Next=first[to]};
            first[to]=used;
        }

        private bool Blocked(IoPortData port,int now)
        {
            var target=port.ConnectedTo.ValueOrNull;
            int j=Find(target);
            if(j<0 || target!.IsDestroyed) return false;
            // Refuse to use a post-rewire target missing a compiled edge.
            if(target is MiniZipper z)
            {
                // Only old, occupied slots plus an old, occupied reserve
                // remain closed across ticks. Same-step stacks are live.
                if(Events.GetType()!=typeof(SimLoopEvents) || !ReferenceEquals(Events,HubClock(z)) ||
                   Reserve(z).IsEmpty || Stamp(z).Value>=now) return false;
                var times=Times(z);
                int p=port.ConnectedPortToken.PortIndex;
                if(times==null || (uint)p>=(uint)times.Length || times[p].Value>=now) return false;
            }
            else if(target.GetType()!=typeof(Transport)) return false;
            return !((IEntityWithPortsEarlyExit)target).CouldReceiveFromPortEarlyExit(port.ConnectedPortToken);
        }
        private bool Subscribe(int i,IoPortData port)
        {
            int j=Find(port.ConnectedTo.ValueOrNull);
            if(j<0) return false;
            for(int a=first[j];a>0;a=incoming[a].Next)
            {
                if(incoming[a].Upstream!=i) continue;
                watching[j]=true;
                if(Owners[j] is MiniZipper z) quantities[j]=Total(z).Value;
                return true;
            }
            return false;
        }

        // Read only at rebuild or on a staggered sweep of previously live
        // rows. A speculative proof never calls a receive or an external gate.
        internal void Arm(int i,int now)
        {
            if(Program[i]!=Op.Live) return;
            var owner=Owners[i];
            if(owner is Transport belt && belt.GetType()==typeof(Transport))
            {
                if(belt.IsDestroyed || !belt.IsEnabled || belt.IsMoving || Pending(belt) ||
                   belt.RecentlyExitedProduct.HasValue || Find(belt)!=i) return;
                var q=belt.TransportedProducts;
                if(q.Count==0) { Program[i]=Op.FreeBelt; return; }
                if(!Packed(belt) || belt.ProductsIndexBase+q[0].TrajectoryIndexRelative<Stop(belt)) return;
                var port=Exit(belt);
                if(Blocked(port,now) && Subscribe(i,port)) Program[i]=Op.FullBelt;
                else if(devices!=null && DeviceBelt(i,belt,port)) Program[i]=Op.DeviceBelt;
            }
            else if(owner is MiniZipper hub)
            {
                if(hub.IsDestroyed || Find(hub)!=i) return;
                if(Total(hub).Value<=0) { Program[i]=Op.FreeHub; return; }
                var exits=Output(hub);
                if(exits.IsEmpty || (uint)Cursor(hub)>=(uint)exits.Length) return;
                // An entire unsuccessful round restores a valid output cursor.
                // No send means the input cursor, reserve and slots do not move.
                for(int k=0;k<exits.Length;++k)
                    if(!Blocked(exits[k],now))
                    {
                        if(devices!=null && DeviceHub(i,hub,exits,now)) Program[i]=Op.DeviceHub;
                        return;
                    }
                for(int k=0;k<exits.Length;++k)
                    if(!Subscribe(i,exits[k])) return;
                Program[i]=Op.FullHub;
            }
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool Listening(int index) => watching[index];
        internal void After(int i)
        {
            // A partial delivery from a single-item belt can open its input
            // without setting IsMoving. Always ask the actual belt gate.
            var owner=Owners[i];
            if(owner is MiniZipper z ? Total(z).Value!=quantities[i] :
               ((IEntityWithPortsEarlyExit)owner).CouldReceiveFromPortEarlyExit(default))
                Release(i);
        }
        internal void Write(Entity target)
        {
            int i=Find(target);
            if(i<0) return;
            DirtyIsland(i);
            if(Program[i]!=Op.Live)
            {
                Program[i]=Op.Live;
                ++unpark;
            }
            if(watching[i]) Release(i);
        }
        private void Release(int i)
        {
            watching[i]=false;
            if(outlet!=null) outlet[i]=0;
            for(int edge=first[i];edge>0;edge=incoming[edge].Next)
            {
                int row=incoming[edge].Upstream;
                var op=Program[row];
                if(op!=Op.FullHub && op!=Op.FullBelt && op!=Op.DeviceHub) continue;
                Program[row]=Op.Live;
                ++unpark;
            }
        }
    }

    private static bool enabled, busy;
    private static Map? map;
    private static long steps, builds, errors, nested, dropped, unpark, freeT, fullT, freeZ, fullZ;
    private static Func<Transport,bool> move=null!;
    private static Action<Transport,Map,int> packedTick=null!;

    internal static void Select(bool on)
    {
        enabled=on;
        map=null;
        steps=builds=errors=nested=dropped=unpark=freeT=fullT=freeZ=fullZ=0;
    }
    internal static void Reset()
    {
        Hot.Select(0);
        Circuit.Select(0);
        Resident.Reset();
        Select(false);
    }
    internal static string Report() =>
        $"flux_steps={steps} flux_maps={builds} flux_drop={dropped} flux_wakes={unpark} flux_idle_t={freeT} flux_held_t={fullT} flux_idle_z={freeZ} flux_held_z={fullZ} flux_errors={errors} flux_nested={nested}";

    private static void Invalidate()
    {
        if(Resident.Enabled) Resident.Barrier();
        var g=map;
        if(g==null || g.Invalid) return;
        g.Invalid=true;
        ++dropped;
    }
    private static void Write(Entity target)
    {
        var g=map;
        if(g!=null && !g.Invalid) g.Write(target);
    }

    // A blocked, stationary belt with no exit animation still owns real
    // electrical and monthly accounting. Called at its original cursor.
    private static void Account(Transport b,Map g,int i,ref ProductivityCounter counter,
        ref Option<IElectricityConsumer> power,ref bool tolerate,ref bool low,ref bool moving,ref int moved)
    {
        if(g.Program[i]==Op.DeviceBelt)
        {
            DeviceAccount(b,g,i,ref counter,ref power,ref tolerate,ref low,ref moving,ref moved);
            return;
        }
        if(power.HasValue && !b.IsProductsRemovalInProgress)
        {
            var consumer=power.Value;
            low=!consumer.CanConsume(tolerate);
            if(low && !tolerate) { counter.ReportCategoryD(); return; }
            // An electricity callback can change the receiver or the queue.
            // Resume after CanConsume exactly once, never restart SimUpdate.
            if(g.Invalid || g.Program[i]!=Op.FullBelt || consumer.GetType()!=typeof(ElectricityConsumer))
            {
                if(!g.Invalid) g.Write(b);
                if(move(b))
                {
                    ++moved; moving=true;
                    if(!low) power.ValueOrNull?.TryConsume(false);
                    counter.ReportCategoryA();
                    return;
                }
            }
        }
        counter.ReportCategoryB();
    }

    // Enter inside the stock enumerator's try/finally. All three references
    // remain live across arbitrary callbacks (including removal and growth).
    private static bool Walk(EntitiesManager manager,ref int index,ref int limit,ref IEntityWithSimUpdate[] items)
    {
        if(!enabled) return false;
        if(busy) { ++nested; Invalidate(); return false; }
        if(index!=-1 || (uint)limit>(uint)items.Length) { Invalidate(); return false; }
        if(Resident.Enabled) return Resident.Walk(manager,ref index,ref limit,ref items);
        var g=map;
        int now=Clock(manager).CurrentStep.Value;
        bool sample=PulseSurvey.Active;
        long mark=sample?System.Diagnostics.Stopwatch.GetTimestamp():0;
        try
        {
            if(g==null || g.Invalid || !ReferenceEquals(g.Manager,manager) || g.Owners.Length!=limit ||
               !ReferenceEquals(g.Events,Clock(manager)) || (long)now-g.Last!=1L)
            {
                ++builds;
                map=g=new Map(manager,items,limit,now);
            }
            else
            {
                g.Last=now;
                // An active route can become idle again. Spread the proof
                // checks out, never defer a wakeup or a real offer.
                for(int row=now&31;row<limit;row+=32) g.Arm(row,now);
            }
        }
        catch(Exception ex)
        {
            ++errors;
            enabled=false;
            map=null;
            Log.Info("[CSL] Flux disabled before dispatch "+ex);
            return false;
        }
        bool complete=false;
        busy=true;
        try
        {
            g.BeginIslands();
            ++steps;
            bool hot=(Hot.mode&1)!=0;
            if(sample)
            {
                ++Hot.run;
                long entered=System.Diagnostics.Stopwatch.GetTimestamp();
                Hot.build+=entered-mark;
                mark=entered;
            }
            var code=g.Program;
            var owners=g.Owners;
            while(++index<limit)
            {
                if(hot && !g.Invalid && (uint)index<(uint)code.Length && code[index]!=Op.Live)
                {
                    long begin=sample?System.Diagnostics.Stopwatch.GetTimestamp():0;
                    try { Hot.Pump(g,ref index,limit,items); }
                    catch(Exception ex)
                    {
                        ++errors;
                        Invalidate();
                        ReportFailure(items[index],ex);
                        continue;
                    }
                    if(sample) Hot.hotTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-begin;
                    if(index==limit) break;
                }
                int i=index;
                if(i>=Stream.next) Stream.Advance(i);
                var item=items[i];
                if(item.IsDestroyed)
                {
                    Invalidate();
                    Log.Error(string.Format("SimStep on destroyed entity '{0}'",item));
                    manager.RemoveAndDestroyEntityNoChecks(item,default);
                    continue;
                }
                try
                {
                    if(!g.Invalid && ((uint)i>=(uint)owners.Length || !ReferenceEquals(item,owners[i])))
                        Invalidate();
                    if(!g.Invalid)
                    {
                        switch(code[i])
                        {
                            case Op.Live:
                                if(g.ApplyIsland(i,item)) continue;
                                break;
                            case Op.DeviceHub:
                                if(g.Still(i)) { ++Circuit.hubs; continue; }
                                g.Write((MiniZipper)item);
                                break;
                            case Op.DeviceBelt:
                                var source=(Transport)item;
                                if(!source.IsEnabled || source.IsProductsRemovalInProgress) { g.Write(source); break; }
                                packedTick(source,g,i);
                                continue;
                            case Op.FreeHub: ++freeZ; continue;
                            case Op.FullHub: ++fullZ; continue;
                            case Op.FreeBelt:
                            case Op.FullBelt:
                                var b=(Transport)item;
                                if(!b.IsEnabled) { g.Write(b); break; }
                                if(code[i]==Op.FreeBelt) { Count(b).ReportCategoryB(); ++freeT; }
                                else { packedTick(b,g,i); ++fullT; }
                                continue;
                        }
                    }
                    if(FluxDocks.Step(item)) continue;
                    Plant.Cursor(i);
                    if(PulseSurvey.Active) PulseSurvey.Track(item); else
                    item.SimUpdate();
                    if(!g.Invalid && g.Listening(i)) g.After(i);
                }
                catch(Exception ex)
                {
                    ++errors;
                    Invalidate();
                    ReportFailure(item,ex);
                }
            }
            complete=true;
            return true;
        }
        finally
        {
            try { g.EndIslands(); }
            finally { busy=false; }
            if(sample) Hot.dispatch+=System.Diagnostics.Stopwatch.GetTimestamp()-mark;
            if(!complete) Invalidate();
            busy=false;
        }
    }
}
