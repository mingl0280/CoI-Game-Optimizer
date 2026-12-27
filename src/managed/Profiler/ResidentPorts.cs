using System;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Entities;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;

namespace CoISimProfiler;

// The solver never holds a managed pointer. An offer leaves the solver at the
// transmitting entity's original roster position. The physical port remains
// responsible for clamping, radiation, and synchronous inventory notifications.
// During a managed entity update, the reverse path substitutes only the actual
// destination's owned receive queue. All other sources and destinations work
// normally, including a non-owned network subgraph.
internal static class ResidentPorts
{
    [ThreadStatic] private static IResidentLane? active;
    [ThreadStatic] private static ProductProto[]? database;
    private static readonly AccessTools.FieldRef<MixedMemberProductProto,byte> MemberIndex =
        AccessTools.FieldRefAccess<MixedMemberProductProto,byte>("MemberIndex");
    internal static long Gates,InOffers,InAccepted,OutOffers,OutAccepted,Refused;
    private static long liftRejected;
    internal static void Begin(IResidentLane lane,ProductProto[] products)
    {
        if(active!=null || lane==null || products==null) throw new InvalidOperationException("Invalid network session");
        database=products;
        active=lane;
    }

    internal static void End() { active=null; database=null; }
    internal static void Reset()
    {
        End();
        liftRejected=Gates=InOffers=InAccepted=OutOffers=OutAccepted=Refused=0;
    }
    internal static string Report()=>$"rp_gate={Gates} rp_in={InOffers} rp_in_quantity={InAccepted} rp_out={OutOffers} rp_out_quantity={OutAccepted} rp_refused={Refused} rp_lift_refused={liftRejected}";

    internal static void Install(Harmony h,int features=0)
    {
        var module=typeof(Transport).Module;
        if(module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b"))
            throw new NotSupportedException("Unsupported transport port ABI");
        foreach(int n in new[]{0x80ae,0x80af,0x83b4,0x83b5,0x83b6,0x83b7,0x6498})
        {
            var m=module.ResolveMethod(0x06000000|n)!;
            if(Harmony.GetPatchInfo(m)?.Owners.Count>0)
                throw new NotSupportedException("Modified port observer "+m);
        }
        foreach(int n in new[]{0x80ae,0x80af,0x83b4,0x83b5})
        {
            bool query=n==0x80ae || n==0x83b4;
            string hook=query ? nameof(Gate) : nameof(Receive);
            if(query && (features&Flux.Resident.StockGates)!=0) continue;
            if(!query && (features&Flux.Resident.StockInput)!=0) hook=nameof(Notify);
            h.Patch(module.ResolveMethod(0x06000000|n)!,prefix:new HarmonyMethod(typeof(ResidentPorts),hook));
        }
    }
    // The in-place lane needs only a write barrier. Let the game's concrete
    // queues perform the entire admission, mutation and notification chain.
    private static void Notify(IEntity __instance)
    {
        if(active is FluxInline live)
        {
            if(live.ObserveInput(__instance)) ++InOffers;
        }
        else if(active==null && Flux.Resident.Enabled) Flux.Resident.Barrier();
    }

    private static bool Gate(IEntity __instance,IoPortToken __0,ref bool __result)
    {
        var lane=active;
        if(lane==null || !lane.Owns(__instance.Id.Value)) return true;
        ++Gates;
        __result=lane.CouldReceive(__instance.Id.Value,__0.PortIndex);
        return false;
    }

    private static bool Receive(IEntity __instance,ProductQuantity __0,IoPortToken __1,ref Quantity __result)
    {
        var lane=active;
        if(lane==null && Flux.Resident.Enabled) Flux.Resident.Barrier();
        if(lane==null || !lane.Owns(__instance.Id.Value)) return true;
        var p=__0.Product;
        // Preserve stock checks *and* invalid-product destruction. The paths
        // returning true here exit before the first stock queue mutation.
        if(__instance is Transport t)
        {
            if(__0.Quantity.Value<=0 || !t.CanReceiveProducts ||
               !t.Prototype.PortsShape.AllowedProductType.Matches(p.Type)) return true;
        }
        else if(!((MiniZipper)__instance).IsEnabled) return true;
        var member=p as MixedMemberProductProto;
        if(member is null ? p.MixedCategory.HasValue || p.IsPhantom : MemberIndex(member)==0) return true;
        var holder=member?.Category.PlaceholderProduct;
        int quantity=__0.Quantity.Value;
        if((uint)p.SlimId.Value>=(uint)database!.Length || !ReferenceEquals(database[p.SlimId.Value],p) ||
           quantity<=0 || (holder!=null && ((uint)holder.SlimId.Value>=(uint)database.Length ||
           !ReferenceEquals(database[holder.SlimId.Value],holder))))
            throw new InvalidOperationException("Unresolved resident input");
        int stored=lane.Receive(__instance.Id.Value,__1.PortIndex,p.SlimId.Value,quantity,
            p.MaxQuantityPerTransportedProduct.Value,holder?.SlimId.Value ?? -1,holder?.MaxQuantityPerTransportedProduct.Value ?? 0);
        if((uint)stored>(uint)quantity) throw new InvalidOperationException("Resident receive overflow");
        ++InOffers;
        InAccepted+=stored;
        __result=new Quantity(quantity-stored);
        return false;
    }

    internal static int Send(int senderId,int receiverId,int receiverPort,int productId,int offered,IoPortData source,bool checkGate=true)
    {
        var peer=source.ConnectedTo.ValueOrNull;
        if(active==null || peer==null || peer.Id.Value!=receiverId || source.ConnectedPortToken.PortIndex!=receiverPort ||
           offered<=0 || (uint)productId>=(uint)database!.Length || database[productId] is null)
            throw new InvalidOperationException("Changed resident output "+senderId);
        ++OutOffers;
        if(MachineRefusals.Enabled && peer is Mafi.Core.Factory.Machines.Machine machine &&
           !(peer is IEntityWithPortsEarlyExit) && MachineRefusals.Refuse(machine,receiverPort,database[productId],source))
        {
            ++Refused;
            return 0;
        }
        if(checkGate && peer is IEntityWithPortsEarlyExit gate && !gate.CouldReceiveFromPortEarlyExit(source.ConnectedPortToken))
        {
            if(peer is Mafi.Core.Factory.Lifts.Lift) ++liftRejected;
            ++Refused;
            return 0;
        }
        var rest=source.SendAsMuchAs(database[productId].WithQuantity(new Quantity(offered))).Value;
        if((uint)rest>(uint)offered) throw new InvalidOperationException("Resident output overflow");
        OutAccepted+=offered-rest;
        return offered-rest;
    }
}
