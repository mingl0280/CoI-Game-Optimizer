using System;
using System.Collections.Generic;
using HarmonyLib;
using Mafi.Collections;
using Mafi.Core.Entities.Static;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Ports;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Input=Mafi.Core.Factory.Machines.Machine.MachineInputBuffer;

namespace CoISimProfiler;

// Each published value answers just one question. Would this exact physical
// connection carrying this exact, non-mixed product have to reject without
// any other effect? Invalidation is synchronous, including removals performed
// by the machine itself between two senders in the same tick.
internal static class MachineRefusals
{
    private sealed class Edge
    {
        internal readonly Machine Target;
        internal readonly int Index;
        internal readonly int Port;
        internal readonly Edge? Next;
        internal Input? Buffer;
        internal Edge(Machine target,int index,int port,Edge? next)
        { Target=target; Index=index; Port=port; Next=next; }
    }
    private static readonly AccessTools.FieldRef<Input,Machine> Parent=
        AccessTools.FieldRefAccess<Input,Machine>("m_entity");
    private static readonly AccessTools.FieldRef<Input,bool> Registered=
        AccessTools.FieldRefAccess<Input,bool>("m_isRegisteredToLogistics");
    private static readonly AccessTools.FieldRef<Machine,LystStruct<Input>> Inputs=
        AccessTools.FieldRefAccess<Machine,LystStruct<Input>>("m_inputBuffers");
    private static readonly Dictionary<int,Edge> heads=new Dictionary<int,Edge>();
    private static readonly List<Edge> links=new List<Edge>();
    private static int[] slots=Array.Empty<int>();
    private static long connected,tracked,proofs,wakes,changes,rechecks,errors;
    internal static bool Enabled;
    internal static string Report()=>$"mr_on={(Enabled?1:0)} mr_links={connected} mr_lookups={tracked} mr_proofs={proofs} mr_wakes={wakes} mr_changes={changes} mr_review={rechecks} mr_errors={errors}";
    internal static void Reset()
    {
        Detach();
        Enabled=false;
        connected=tracked=proofs=wakes=changes=rechecks=errors=0;
    }
    internal static void Detach()
    {
        if(slots.Length>0) Array.Clear(slots,0,slots.Length);
        heads.Clear();
        links.Clear();
        slots=Array.Empty<int>();
    }

    internal static void Install(Harmony h)
    {
        var core=typeof(Machine).Module;
        if(core.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b"))
            throw new NotSupportedException("Unsupported buffer ABI");
        // Cover the actual non-constructor mutators. Patching just the tiny
        // property setters misses inline calls on Mono. Positive stores never
        // free space. Transfers can release space even with reports disabled.
        void Watch(string name,params int[] rids)
        {
            var prefix=new HarmonyMethod(typeof(MachineRefusals),name){priority=Priority.First};
            foreach(int rid in rids)
            {
                var m=core.ResolveMethod(0x06000000|rid)!;
                if(m.IsStatic || Harmony.GetPatchInfo(m)?.Owners.Count>0)
                    throw new NotSupportedException("Changed machine mutator "+m);
                h.Patch(m,prefix:prefix);
            }
        }
        Watch(nameof(Change),0x936e,0x936f,0x9370,0x9371,0x9372,0x9376,0x9379,0x937c,0x9388,0x9389,0x939a,
            0x8929,0x892a,0x892b,0x892c,0x892e);
        // In particular, invalidate at the recipe decision, before the first
        // removal. The runtime can inline small buffer calls after warming.
        Watch(nameof(Wake),0x88df,0x88e5,0x88e9,0x88f9,0x88fc,0x88ff);
        Enabled=true;
    }
    internal static void Link(int[] values,IoPortData port,int index)
    {
        if(!(port.ConnectedTo.ValueOrNull is Machine m) || m.GetType()!=typeof(Machine) || !port.IsConnected) return;
        if(slots.Length!=0 && !ReferenceEquals(slots,values)) throw new InvalidOperationException("Mixed refusal tables");
        slots=values;
        int id=m.Id.Value;
        heads.TryGetValue(id,out var node);
        int physical=port.ConnectedPortToken.PortIndex;
        for(var other=node;other!=null;other=other.Next)
            if(!ReferenceEquals(other.Target,m) || other.Port==physical)
                throw new NotSupportedException("Ambiguous machine endpoint");
        heads[id]=new Edge(m,index,physical,node);
        links.Add(heads[id]);
        ++connected;
    }
    private static void Change(ProductBuffer __instance)
    {
        if(__instance is Input input) Wake(Parent(input));
    }
    private static void Wake(Machine __instance)
    {
        if(!Enabled || heads.Count==0 || __instance==null) return;
        ++changes;
        if(!heads.TryGetValue(__instance.Id.Value,out var head)) return;
        for(Edge? e=head;e!=null;e=e.Next)
        {
            if(slots[e.Index]!=0) ++wakes;
            slots[e.Index]=0;
        }
    }

    internal static bool Refuse(Machine target,int port,ProductProto product,IoPortData source)
    {
        if(!Enabled || !heads.TryGetValue(target.Id.Value,out var node)) return false;
        ++tracked;
        for(Edge? e=node;e!=null;e=e.Next)
        {
            if(e.Port!=port) continue;
            if(!ReferenceEquals(e.Target,target) || target.IsDestroyed || !target.IsEnabled ||
               !WaveEndpoints.Refuses(target,product,source.AllowedProductType)) return false;
            ref var rows=ref Inputs(target);
            var items=rows.GetBackingArray();
            for(int j=0;j<rows.Count;++j)
            {
                var b=items[j];
                if(!ReferenceEquals(b.Product,product)) continue;
                if(Registered(b)) return false;
                e.Buffer=b;
                slots[e.Index]=1+product.SlimId.Value;
                ++proofs;
                return true;
            }
            return false;
        }
        return false;
    }
    internal static void Refresh()
    {
        // Also check the actual buffers after commands and service callbacks
        // outside the dispatch interval. Even direct writes and inlined
        // DoNotReport calls must wake a newly opened slot.
        var data=slots;
        for(int i=0;i<links.Count;++i)
        {
            var e=links[i];
            if(data[e.Index]==0) continue;
            var b=e.Buffer!;
            if(!b.IsDestroyed && !Registered(b) &&
               (b.MinCapacity.Value==0 || b.Quantity.Value>=b.Capacity.Value)) continue;
            ++wakes;
            data[e.Index]=0;
        }
    }
    internal static void Verify(ProductProto[] products)
    {
        // Out-of-band checkpoint, never repair a stale proof silently.
        foreach(var pair in heads)
        for(Edge? e=pair.Value;e!=null;e=e.Next)
        {
            int id=slots[e.Index]-1;
            if(id<0) continue;
            ++rechecks;
            var p=products[id];
            if(!e.Target.IsDestroyed && e.Target.IsEnabled && WaveEndpoints.Refuses(e.Target,p,p.Type)) continue;
            ++errors;
            throw new InvalidOperationException($"Stale refusal on {pair.Key}/{e.Port} for {id}");
        }
    }
}
