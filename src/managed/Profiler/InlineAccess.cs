using System;
using Mafi.Core.Entities;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Products;

namespace CoISimProfiler;

// State stays in the game. Only immutable prototype relationships are
// memoized. Every use reads the actual first matching slot in its current
// position. This removes both the pre-step machine sweep and mutator hooks.
internal sealed partial class FluxInline
{
    private struct Door
    {
        internal Machine? Receiver;
        internal ProductProto? Match;
        internal Flux.Islands.Prefix Seen;
    }
    private Door[]? doors;
    internal void UseLocalProof()
    {
        if(active || linked || disposed || passes!=0 || MachineRefusals.Enabled)
            throw new InvalidOperationException("Inconsistent inline gate owner");
        doors=new Door[exits.Length];
        for(int j=0;j<exits.Length;j++)
        {
            ref var edge=ref exits[j];
            if(edge.To<0 && edge.Data.IsConnected && edge.Data.ConnectedTo.ValueOrNull is Machine m &&
                m.GetType()==typeof(Machine) && !(edge.Data.ConnectedTo.ValueOrNull is Mafi.Core.Ports.IEntityWithPortsEarlyExit))
                doors[j].Receiver=m;
        }
        DeviceDoors.Bind(this);
        Grow.Bind(this);
    }
    private bool StillFull(int j,int key)
    {
        ref var door=ref doors![j];
        if(door.Receiver==null && pads!=null && pads[j]!=null) return Grow.Recheck(this,j,key);
        if(door.Receiver==null && inlets!=null) return DeviceDoors.Recheck(this,j,key);
        var p=door.Match;
        if(p!=null && p.SlimId.Value+1==key && Flux.Islands.Full(door.Receiver!,p,ref door.Seen)) return true;
        proof[exits[j].Proof]=0;
        return false;
    }
    private bool ClosedMachine(int j,ProductProto p)
    {
        ref var d=ref doors![j];
        var m=d.Receiver;
        if(m==null) return Grow.Offer(this,j,p);
        ref var e=ref exits[j];
        if(!ReferenceEquals(p,d.Match))
        {
            proof[e.Proof]=0;
            if(!Plain(p) || p.MixedMember.HasValue || !ReferenceEquals(p.PlaceholderOrSelf,p) ||
                !p.Type.Matches(e.Data.AllowedProductType)) return false;
            d.Match=p;
            d.Seen=default;
        }
        bool closed=Flux.Islands.Full(m,p,ref d.Seen);
        proof[e.Proof]=closed?1+p.SlimId.Value:0;
        return closed;
    }
    internal bool ObserveInput(IEntity target)
    {
        if(disposed || !active || cancelled) return false;
        int i=Find(target.Id.Value);
        if(i<0 || !ReferenceEquals(target,(object?)belts[i]??hubs[i])) return false;
        Wake(i);
        return true;
    }
}
