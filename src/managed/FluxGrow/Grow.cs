using System;
using System.Linq;
using HarmonyLib;
using Mafi.Core.Buildings.Farms;
using Mafi.Core.Entities.Static;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.WellPumps;
using Mafi.Core.Maintenance;
using Mafi.Core.Ports;
using Mafi.Core.Products;

namespace CoISimProfiler;
internal sealed partial class FluxInline
{
    private sealed class Pad
    {
        internal Farm? Field;
        internal Machine? Depot;
        internal char Port;
        internal ProductProto? Product;
        internal Flux.Islands.Prefix Compared;
    }
    private Pad?[]? pads;
    internal static class Grow
    {
        private const int Crops=1,Depots=2;
        private static readonly AccessTools.FieldRef<Farm,ProductBuffer> Water=Field<Farm,ProductBuffer>("m_importedWaterBuffer");
        private static int allowed,mode,farm,mill;
        private static long checks,drip,soil,machines,reused,released;
        internal static void Reset()
        {
            allowed=farm=mill=0;
            Select(0);
        }
        internal static void Select(int flags)
        {
            if((uint)flags>3) throw new ArgumentOutOfRangeException(nameof(flags));
            mode=flags&allowed;
            checks=drip=soil=machines=reused=released=0;
        }
        internal static string Report()=>$"grow_cap={allowed} grow_mode={mode} grow_fields={farm} grow_subtypes={mill} grow_checks={checks} grow_water={drip} grow_soil={soil} grow_machine={machines} grow_hits={reused} grow_open={released}";
        internal static int Install(int flags)
        {
            Reset();
            var mod=typeof(Machine).Module;
            bool Clean(int token)=>!(Harmony.GetPatchInfo(mod.ResolveMethod(0x06000000|token)!)?.Owners.Count>0);
            bool Original(Type type)
            {
                var map=type.GetInterfaceMap(typeof(IEntityWithPorts));
                return map.TargetMethods.Any(m=>m.Module==mod && m.MetadataToken==0x060088eb);
            }
            if(mod.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
                !new[]{0x668e,0x934d,0x9353,0x9364,0x9366,0x9367}.All(Clean)) return 0;
            if(new[]{0xab29,0xab2b,0xab4f}.All(Clean)) allowed|=Crops;
            if(new[]{0x88a5,0x88ea,0x88eb,0x8927,0x892b}.All(Clean) &&
               Original(typeof(MaintenanceDepot)) && Original(typeof(WellInjectionPump))) allowed|=Depots;
            Select(flags);
            return allowed;
        }
        internal static void Bind(FluxInline net)
        {
            if(allowed==0 || !net.direct || net.send.Target!=null ||
               net.send.Method!=AccessTools.DeclaredMethod(typeof(ResidentPorts),nameof(ResidentPorts.Send))) return;
            farm=mill=0;
            for(int j=0;j<net.exits.Length;++j)
            {
                ref var edge=ref net.exits[j];
                if(edge.To>=0 || !edge.Data.IsConnected || edge.Gate!=null) continue;
                var peer=edge.Data.ConnectedTo.ValueOrNull;
                if(peer==null || peer.IsDestroyed || peer is IEntityWithPortsEarlyExit || peer.Id.Value!=edge.Peer) continue;
                var t=peer.GetType();
                Pad entry;
                if((allowed&Crops)!=0 && t==typeof(Farm))
                {
                    var port=edge.Data.ConnectedPortToken.Name;
                    if(port!='A' && port!='B') continue;
                    entry=new Pad{Field=(Farm)peer,Port=port};
                    ++farm;
                }
                else if((allowed&Depots)!=0 && (t==typeof(MaintenanceDepot) || t==typeof(WellInjectionPump)))
                {
                    entry=new Pad{Depot=(Machine)peer};
                    ++mill;
                }
                else continue;
                (net.pads??=new Pad?[net.exits.Length])[j]=entry;
            }
        }
        // Every proof reads the actual entity. A previously closed slot is
        // only a reason to check once more, never a stock answer.
        private static bool Closed(FluxInline net,int j,Pad entry,ProductProto product)
        {
            ++checks;
            var id=product.SlimId.Value;
            ref var edge=ref net.exits[j];
            if(Transfer<=0 || (uint)id>=(uint)net.db.Length || !ReferenceEquals(net.db[id],product) ||
               !Plain(product) || product.MixedMember.HasValue || !ReferenceEquals(product.PlaceholderOrSelf,product) ||
               !product.Type.Matches(edge.Data.AllowedProductType))
                return false;
            if(entry.Field is Farm f)
            {
                if((mode&Crops)==0 || f.IsDestroyed || !f.IsEnabled ||
                   !ReferenceEquals(edge.Data.ConnectedTo.ValueOrNull,f) || edge.Data.ConnectedPortToken.Name!=entry.Port) return false;
                if(entry.Port=='B')
                {
                    // The farm checks this before asking for fertilizer
                    // parameters or updating the product ledger.
                    if(f.StoredFertilizerCount.Value<f.StoredFertilizerCapacity.Value) return false;
                    ++soil;
                    return true;
                }
                var b=Water(f);
                if(b==null || b.GetType()!=typeof(ProductBuffer) || !ReferenceEquals(b.Product,product) || b.IsDestroyed ||
                   b.Quantity.Value<0 || b.Capacity.Value<0 || b.Quantity.Value<b.Capacity.Value) return false;
                ++drip;
                return true;
            }
            var m=entry.Depot;
            if((mode&Depots)==0 || m==null || !ReferenceEquals(m,edge.Data.ConnectedTo.ValueOrNull) ||
               !Flux.Islands.Full(m,product,ref entry.Compared)) return false;
            ++machines;
            return true;
        }
        internal static bool Offer(FluxInline net,int j,ProductProto product)
        {
            if(mode==0 || net.pads==null || net.pads[j] is not Pad entry) return false;
            if(!ReferenceEquals(entry.Product,product))
            {
                entry.Product=product;
                entry.Compared=default;
            }
            bool stop=Closed(net,j,entry,product);
            net.proof[net.exits[j].Proof]=stop?1+product.SlimId.Value:0;
            return stop;
        }
        internal static bool Recheck(FluxInline net,int j,int key)
        {
            var entry=net.pads![j]!;
            if(mode!=0 && entry.Product is ProductProto p && p.SlimId.Value+1==key && Closed(net,j,entry,p))
            { ++reused; return true; }
            ++released;
            net.proof[net.exits[j].Proof]=0;
            return false;
        }
    }
}
