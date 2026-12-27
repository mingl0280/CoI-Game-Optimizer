using System;
using System.Reflection;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Entities;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Mafi.Core.Prototypes;
using Input = Mafi.Core.Factory.Machines.Machine.MachineInputBuffer;

namespace CoISimProfiler;

// A stationary transmitter can stop before calling the receiving port only
// when the *actual* first matching buffer would reject without side effects.
// Never reuse the answer across offers (including within one tick).
internal static class WaveEndpoints
{
    private static readonly AccessTools.FieldRef<Machine,LystStruct<Input>> Buffers =
        AccessTools.FieldRefAccess<Machine,LystStruct<Input>>("m_inputBuffers");
    private static readonly AccessTools.FieldRef<Input,bool> Registered =
        AccessTools.FieldRefAccess<Input,bool>("m_isRegisteredToLogistics");
    private static readonly AccessTools.FieldRef<MiniZipper,MixedPile[]> Slots =
        AccessTools.FieldRefAccess<MiniZipper,MixedPile[]>("m_inputBuffer");
    private static readonly AccessTools.FieldRef<Transport,IProductsManager> Products =
        AccessTools.FieldRefAccess<Transport,IProductsManager>("m_productsManager");

    private static long attempts,t,z;
    internal static void Reset() => attempts=t=z=0;
    internal static string Report()=>$"ep_calls={attempts} ep_belt={t} ep_zip={z}";

    internal static void Validate()
    {
        UnifiedMachineInput.Validate();
        var core=typeof(Transport).Module;
        if(core.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b"))
            throw new NotSupportedException("Unsupported endpoint protocol");
        // Calls bypassed on the transmitting side. Never suppress an observer.
        foreach(var id in new[]{0x668e,0x8221,0x62bf,0x6549,0x6558,0x65e5,0x83af,0x80b0})
        {
            var m=core.ResolveMethod(0x06000000|id)!;
            if(Harmony.GetPatchInfo(m)?.Owners.Count>0)
                throw new NotSupportedException("Modified sender "+m);
        }
    }

    internal static bool Closed(IEntityWithSimUpdate source,IoPortData port)
    {
        if(!(port.ConnectedTo.ValueOrNull is Machine m) || m.GetType()!=typeof(Machine) ||
            m.IsDestroyed || !m.IsEnabled || !port.IsConnected) return false;
        ++attempts;
        if(source is Transport belt)
        {
            if(belt.GetType()!=typeof(Transport) || !(Products(belt) is ProductsManager manager)) return false;
            var q=belt.TransportedProducts;
            if(q.Count==0) return false;
            var first=q[0];
            if(first.HasMembers || first.Quantity.Value<=0) return false;
            var db=manager.SlimIdManager;
            if(db==null || first.SlimId.Value>=db.ManagedProtos.Length) return false;
            var product=db.ManagedProtos[first.SlimId.Value];
            if(!Refuses(m,product,port.AllowedProductType)) return false;
            ++t;
            return true;
        }
        if(!(source is MiniZipper hub)) return false;
        // Dead slots are harmless. A disconnected slot with stale data can
        // only make us fall back. Each valid product must be rejected.
        var slots=Slots(hub);
        if(slots==null) return false;
        ProductProto? last=null;
        for(int i=0;i<slots.Length;++i)
        {
            ref var pile=ref slots[i];
            if(pile.IsEmpty) continue;
            if(pile.HasMembers || pile.Product is null || pile.Quantity.Value<=0) return false;
            if(ReferenceEquals(pile.Product,last)) continue;
            if(!Refuses(m,pile.Product,port.AllowedProductType)) return false;
            last=pile.Product;
        }
        if(last is null) return false;
        ++z;
        return true;
    }

    internal static bool Refuses(Machine m,ProductProto product,ProductType allowed)
    {
        if(product is null || product is MixedMemberProductProto || product.IsPhantom ||
            product.MixedMember.HasValue || product.MixedCategory.HasValue ||
            !ReferenceEquals(product.PlaceholderOrSelf,product) || product.IsRadioactive ||
            !product.Type.Matches(allowed)) return false;
        ref var list=ref Buffers(m);
        var rows=list.GetBackingArray();
        if(rows==null || (uint)list.Count>(uint)rows.Length) return false;
        for(int j=0;j<list.Count;++j)
        {
            var b=rows[j];
            if(b is null) return false;
            var target=b.Product;
            if(!ReferenceEquals(target,product))
            {
                if(target is null || ((Proto)target).Id.Equals(((Proto)product).Id)) return false;
                continue;
            }
            if(b.IsDestroyed) return false;
            if(b.MinCapacity.Value==0) return true;
            if(m.LogisticsInputMode==EntityLogisticsMode.Auto && Registered(b)) return false;
            return b.MinCapacity.Value>0 && b.Capacity.Value>=0 && b.Quantity.Value>=b.Capacity.Value;
        }
        return false;
    }
}
