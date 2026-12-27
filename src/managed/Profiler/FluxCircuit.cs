using System;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Entities;
using Mafi.Core.Factory;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Mafi.Core.Prototypes;
using Mafi.Core.Simulation;
using Ports=Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.Core.Ports.Io.IoPortData>;
using Inlet=Mafi.Core.Factory.Machines.Machine.MachineInputBuffer;

namespace CoISimProfiler;

internal static partial class Flux
{
    // Carry an immutable route while a transmitter is stalled. We own the
    // identity of its front product until a real receipt or a topology edit.
    // The receiving buffer itself is deliberately live at the time of use.
    internal static class Circuit
    {
        internal const int Belts=1, Junctions=2, Elevators=4;
        internal static int mode;
        internal static long belts,hubs,opened,linked,atLifts,atMachines;
        internal static void Select(int flags)
        {
            mode=flags;
            belts=hubs=opened=linked=atLifts=atMachines=0;
            map=null;
        }
        internal static string Report()=>$"cc_mode={mode} cc_belts={belts} cc_hubs={hubs} cc_open={opened} cc_links={linked} cc_lift={atLifts} cc_machine={atMachines}";
    }

    private static readonly AccessTools.FieldRef<Machine,LystStruct<Inlet>> Inlets=Field<Machine,LystStruct<Inlet>>("m_inputBuffers");
    private static readonly AccessTools.FieldRef<Inlet,bool> RegisteredInlet=Field<Inlet,bool>("m_isRegisteredToLogistics");
    private static readonly AccessTools.FieldRef<Transport,IProductsManager> BeltManager=Field<Transport,IProductsManager>("m_productsManager");
    private static readonly AccessTools.FieldRef<MiniZipper,MixedPile[]> HubPiles=Field<MiniZipper,MixedPile[]>("m_inputBuffer");
    private static readonly AccessTools.FieldRef<Lift,MixedPile> LiftWaiting=Field<Lift,MixedPile>("m_pendingInput");
    private static readonly AccessTools.FieldRef<Lift,SimStep> LiftStep=Field<Lift,SimStep>("m_pendingInputStep");
    private static readonly AccessTools.FieldRef<Lift,ISimLoopEvents> LiftTime=Field<Lift,ISimLoopEvents>("m_simLoopEvents");

    private struct Demand
    {
        internal Machine? Machine;
        internal Lift? Lift;
        internal ProductProto? Product;
        internal Demand[]? More;
        internal Islands.Prefix Prefix;
        internal bool Test(int now)
        {
            var m=Machine;
            if(m!=null)
            {
                if((Islands.Mode&Islands.Doors)!=0) return Islands.Full(m,Product!,ref Prefix);
                if(m.IsDestroyed || !m.IsEnabled) return false;
                ref var list=ref Inlets(m);
                var items=list.GetBackingArray();
                if(items==null || (uint)list.Count>(uint)items.Length) return false;
                var product=Product!;
                // Recipe edits and deliveries may replace or reorder the list
                // without changing Count. Always honor its first match.
                for(int k=0;k<list.Count;++k)
                {
                    var b=items[k];
                    if(b==null) return false;
                    var p=b.Product;
                    if(!ReferenceEquals(p,product))
                    {
                        if(p==null || ((Proto)p).Id.Equals(((Proto)product).Id)) return false;
                        continue;
                    }
                    if(b.IsDestroyed || RegisteredInlet(b)) return false;
                    if(b.MinCapacity.Value==0) return true;
                    return b.MinCapacity.Value>0 && b.Capacity.Value>=0 && b.Quantity.Value>=b.Capacity.Value;
                }
                return false;
            }
            var lift=Lift!;
            ref var pile=ref LiftWaiting(lift);
            return !lift.IsDestroyed && lift.IsEnabled && !pile.IsEmpty && (LiftStep(lift).Value!=now || !pile.CanStackMore);
        }
    }

    private sealed partial class Map
    {
        private Demand[]? devices;
        private static bool Plain(ProductProto? p) => p!=null && !(p is MixedMemberProductProto) &&
            !p.IsPhantom && !p.MixedMember.HasValue && !p.MixedCategory.HasValue &&
            !p.IsRadioactive && ReferenceEquals(p.PlaceholderOrSelf,p);
        private bool DemandAt(IoPortData port,ProductProto product,out Demand gate)
        {
            gate=default;
            if(!port.IsConnected || !product.Type.Matches(port.AllowedProductType)) return false;
            var peer=port.ConnectedTo.ValueOrNull;
            if(peer is Machine m && m.GetType()==typeof(Machine))
            {
                gate.Machine=m;
                gate.Product=product;
                if(!gate.Test(Last)) return false;
                ++Circuit.atMachines;
                return true;
            }
            if((Circuit.mode&Circuit.Elevators)!=0 && peer is Lift lift &&
               lift.GetType()==typeof(Lift) && lift.IsConstructed && Events.GetType()==typeof(SimLoopEvents) &&
               ReferenceEquals(Events,LiftTime(lift)))
            {
                gate.Lift=lift;
                if(!gate.Test(Last)) return false;
                ++Circuit.atLifts;
                return true;
            }
            return false;
        }
        private bool DeviceBelt(int i,Transport b,IoPortData port)
        {
            if((Circuit.mode&Circuit.Belts)==0 || b.IsProductsRemovalInProgress ||
               !(BeltManager(b) is ProductsManager manager)) return false;
            var head=b.TransportedProducts[0];
            if(head.HasMembers || head.Quantity.Value<=0) return false;
            var db=manager.SlimIdManager;
            if(db==null || head.SlimId.Value>=db.ManagedProtos.Length) return false;
            var p=db.ManagedProtos[head.SlimId.Value];
            if(!Plain(p) || !DemandAt(port,p,out devices![i])) return false;
            ++Circuit.linked;
            return true;
        }
        private bool DeviceHub(int i,MiniZipper z,Ports exits,int now)
        {
            if((Circuit.mode&Circuit.Junctions)==0) return false;
            var piles=HubPiles(z);
            if(piles==null) return false;
            ProductProto? p=null;
            for(int j=0;j<piles.Length;++j)
            {
                ref var pile=ref piles[j];
                if(pile.IsEmpty) continue;
                if(pile.HasMembers || pile.Quantity.Value<=0 || pile.Product==null ||
                   (p!=null && !ReferenceEquals(p,pile.Product))) return false;
                p=pile.Product;
            }
            if(p==null || !Plain(p)) return false;
            int external=0;
            for(int k=0;k<exits.Length;++k)
            {
                var port=exits[k];
                if(Find(port.ConnectedTo.ValueOrNull)<0) { ++external; continue; }
                if(!Blocked(port,now)) return false;
            }
            if(external==0) return false;
            ref var gate=ref devices![i];
            var more=gate.More;
            int count=0;
            for(int k=0;k<exits.Length;++k)
            {
                var port=exits[k];
                if(Find(port.ConnectedTo.ValueOrNull)>=0)
                {
                    if(!Subscribe(i,port)) return false;
                    continue;
                }
                if(!DemandAt(port,p,out var target)) return false;
                if(count==0) gate=target;
                else
                {
                    if(more==null || more.Length!=external-1) more=new Demand[external-1];
                    more[count-1]=target;
                }
                ++count;
            }
            gate.More=count==1?null:more;
            ++Circuit.linked;
            return true;
        }

        internal bool Still(int row)
        {
            ref var gate=ref devices![row];
            if(gate.Test(Last))
            {
                var more=gate.More;
                if(more==null) return true;
                int i=0;
                while(i<more.Length && more[i].Test(Last)) ++i;
                if(i==more.Length) return true;
            }
            ++Circuit.opened;
            return false;
        }
    }

    private static void DeviceAccount(Transport b,Map g,int i,ref ProductivityCounter counter,
        ref Option<IElectricityConsumer> power,ref bool tolerate,ref bool low,ref bool moving,ref int moved)
    {
        // Evaluate the gate after the real power callback, since that callback
        // may release a buffer. Once past this point never repeat CanConsume.
        if(power.HasValue)
        {
            low=!power.Value.CanConsume(tolerate);
            if(low && !tolerate) { counter.ReportCategoryD(); return; }
        }
        if(!g.Invalid && g.Program[i]==Op.DeviceBelt && g.Still(i))
        {
            ++Circuit.belts;
            counter.ReportCategoryB();
            return;
        }
        if(!g.Invalid) g.Write(b);
        if(move(b))
        {
            ++moved;
            moving=true;
            if(!low) power.ValueOrNull?.TryConsume(false);
            counter.ReportCategoryA();
        }
        else counter.ReportCategoryB();
    }
}
