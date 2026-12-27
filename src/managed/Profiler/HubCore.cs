using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports;
using Mafi.Core.Ports.Io;
using Mafi.Core.Simulation;
using Ports = Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.Core.Ports.Io.IoPortData>;
using Ring = Mafi.Collections.Queueue<Mafi.Core.Factory.Transports.TransportedProductMutable>;

namespace CoISimProfiler;

// Dense rows are indexed by the dispatcher's hub ordinal. Cache only topology.
// Quantity, port cursors, incoming step and reserve are aliases into live game
// state. Callbacks (including a reentrant receive) see the original commit order.
internal static class HubCore
{
    internal struct Slot
    {
        internal IoPortData[]? InputMap;
        internal ulong Inputs;
        internal Transport? Target;
        internal Ring? Queue;
    }

    private delegate void Tick(MiniZipper hub, ref Slot slot);
    private delegate bool Probe(MiniZipper hub, IoPortToken port);
    private static Tick? tick;
    private static Probe? probe;
    internal static bool Enabled;
    private static long checks, refused, sent, refresh, offers;

    internal static void Reset()
    {
        Enabled=false;
        checks=refused=sent=refresh=offers=0;
    }
    internal static string Report() =>
        $"hub_checks={checks} hub_veto={refused} hub_transfers={sent} hub_maps={refresh} hub_incoming={offers}";

    // Compile a typed adapter once. No object offsets, unmanaged pointers or
    // marshalled buffers. All interior references expire on return.
    private static T Bind<T>(string name, params string[] fields) where T:Delegate
    {
        var args=typeof(T).GetMethod("Invoke")!.GetParameters().Select(x=>x.ParameterType).ToArray();
        var impl=AccessTools.DeclaredMethod(typeof(HubCore),name);
        var dm=new DynamicMethod("CSL_"+name,impl.ReturnType,args,typeof(HubCore),true);
        var il=dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        int i=2;
        foreach(string field in fields)
        {
            var f=AccessTools.Field(typeof(MiniZipper),"m_"+field);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda,f);
            if(f.FieldType==typeof(Ports))
            {
                f=AccessTools.Field(typeof(Ports),"m_items");
                il.Emit(OpCodes.Ldflda,f);
            }
            if(f.FieldType.MakeByRefType()!=impl.GetParameters()[i++].ParameterType)
                throw new NotSupportedException(field);
        }
        il.Emit(OpCodes.Call,impl);
        il.Emit(OpCodes.Ret);
        return (T)dm.CreateDelegate(typeof(T));
    }

    internal static void Prepare()
    {
        const string gate="Mafi.Core.Ports.IEntityWithPortsEarlyExit.CouldReceiveFromPortEarlyExit";
        var h=typeof(MiniZipper);
        if(!h.IsSealed || h.Module.ModuleVersionId!=new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") ||
           typeof(Ports).Module.ModuleVersionId!=new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19") ||
           !AccessTools.Field(typeof(Transport),"m_products").IsInitOnly)
            throw new NotSupportedException("Unsupported hub version");
        foreach(var m in new[]{AccessTools.DeclaredMethod(h,"SimUpdate"),
                AccessTools.DeclaredMethod(h,"trySendFromSlot"),AccessTools.DeclaredMethod(h,gate),
                AccessTools.DeclaredMethod(typeof(Transport),gate),
                AccessTools.PropertyGetter(typeof(Transport),"TransportedProducts"),
                AccessTools.DeclaredPropertyGetter(typeof(Transport),"Prototype"),
                AccessTools.PropertyGetter(typeof(TransportedProductMutable),"Quantity"),
                AccessTools.DeclaredMethod(typeof(Ports),"get_Item",new[]{typeof(int)})})
            if(m==null || Harmony.GetPatchInfo(m)?.Owners.Count>0)
                throw new NotSupportedException("Overlapping hub implementation "+m?.Name);
        tick=Bind<Tick>(nameof(Run),"connectedInputPortsCache","connectedOutputPortsCache",
            "inputBuffer","inputBufferSteps","quantityInInputBuffer","lastUsedInputPortIndex",
            "lastUsedOutputPortIndex","reservePortIndex","reservePile","reserveStep");
        probe=Bind<Probe>(nameof(Receive),"inputBuffer","inputBufferSteps","simLoopEvents",
            "reservePortIndex","reservePile","reserveStep");
    }

    internal static bool CanAccept(MiniZipper hub,IoPortToken port)
    {
        if(!Enabled || probe==null) return ((IEntityWithPortsEarlyExit)hub).CouldReceiveFromPortEarlyExit(port);
        ++offers;
        return probe(hub,port);
    }
    private static bool Receive(MiniZipper hub, IoPortToken port, ref MixedPile[] piles,
        ref SimStep[] times,ref ISimLoopEvents clock,ref int spare,ref MixedPile reserve,ref SimStep stamp)
    {
        int p=port.PortIndex;
        ref var pile=ref piles[p];
        if(pile.IsEmpty) return true;
        var now=clock.CurrentStep;
        if(times[p]==now) return pile.CanStackMore;
        return reserve.IsEmpty || (spare==p && stamp==now && reserve.CanStackMore);
    }

    internal static bool TryTick(MiniZipper hub,ref Slot entry)
    {
        if(!Enabled || tick==null) return false;
        tick(hub,ref entry);
        return true;
    }

    private static int Wrap(int next,int n) => (uint)next<(uint)n ? next : next==n ? 0 : next%n;

    private static void Run(MiniZipper hub,ref Slot entry,ref IoPortData[] inputs,ref IoPortData[] outputs,
        ref MixedPile[] piles,ref SimStep[] times,ref Quantity total,ref int input,ref int output,
        ref int spare,ref MixedPile reserve,ref SimStep stamp)
    {
        if(hub.IsNotEnabled || outputs==null || outputs.Length==0 || total.Value<=0) return;
        int n=inputs.Length, start=input, retry=-1;
        for(int k=1;k<=n;k++)
        {
            int index=Wrap(unchecked(start+k),n);
            var ports=inputs;
            int p;
            if(ports.Length<=8 && (uint)index<(uint)ports.Length)
            {
                if(!ReferenceEquals(entry.InputMap,ports))
                {
                    ulong map=0;
                    for(int i=0;i<ports.Length;i++) map|=(ulong)ports[i].PortIndex<<(i*8);
                    entry.Inputs=map;
                    entry.InputMap=ports;
                    ++refresh;
                }
                p=(byte)(entry.Inputs>>(index*8));
            }
            else p=ports[index].PortIndex;
            ref var pile=ref piles[p];
            if(pile.Quantity.Value==0) continue;
            if(!Drain(hub,ref entry,ref pile,outputs,ref total,ref output)) return;
            if(spare==p)
            {
                piles[p]=reserve;
                times[p]=stamp;
                reserve=MixedPile.None;
                spare=-1;
                retry=p;
            }
            input=index;
        }
        if(retry>=0) Drain(hub,ref entry,ref piles[retry],outputs,ref total,ref output);
    }

    internal static bool BeltReady(Transport belt,ref Slot entry)
    {
        if(!ReferenceEquals(entry.Target,belt))
        {
            entry.Queue=(Ring)belt.TransportedProducts;
            entry.Target=belt;
        }
        var ring=entry.Queue!;
        if(ring.IsEmpty) return true;
        var tail=ring.Last;
        var proto=belt.Prototype;
        return unchecked(tail.TrajectoryIndexRelative+belt.ProductsIndexBase-proto.ProductSpacingWaypoints)>=0 ||
               (tail.QuantityAndData&3)<proto.MaxQuantityPerTransportedProduct.Value;
    }

    private static bool Drain(MiniZipper hub,ref Slot entry,ref MixedPile cell,IoPortData[] outputs,
        ref Quantity total,ref int cursor)
    {
        // Snapshot both the outgoing pile and the output list for this send.
        // A gate may alter the live input, output cursor or topology.
        var pending=cell;
        var initial=pending.Quantity;
        int n=outputs.Length;
        for(int k=0;k<n;k++)
        {
            cursor=Wrap(unchecked(cursor+1),n);
            var port=outputs[cursor];
            var dest=port.ConnectedTo.ValueOrNull;
            ++checks;
            bool open=dest is Transport t && t.GetType()==typeof(Transport)
                ? BeltReady(t,ref entry)
                : !(dest is IEntityWithPortsEarlyExit gate) || gate.CouldReceiveFromPortEarlyExit(port.ConnectedPortToken);
            if(!open) { ++refused; continue; }
            MixedPile.SendAsMuchAs(port,ref pending,hub.Context.ProductsManager);
            if(pending.IsEmpty) break;
        }
        var delta=initial-pending.Quantity;
        if(delta.IsZero) return false;
        ++sent;
        total-=delta;
        bool empty=pending.IsEmpty;
        cell=empty ? MixedPile.None : pending;
        return empty;
    }
}
