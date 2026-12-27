using System;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Factory.Sorters;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Mafi.Core.Simulation;

namespace CoISimProfiler;

// Physical inlet state belongs to the device. Only the identity of the
// receiver and the last compatible product live beside the network edge.
// A prior refusal can skip dispatch only after reading the real slot again.
internal sealed partial class FluxInline
{
    private struct LinkedDevice
    {
        internal Zipper? Zip;
        internal Sorter? Sort;
        internal ProductProto? Product;
    }

    private LinkedDevice[]? inlets;

    internal static class DeviceDoors
    {
        internal static int Mode;
        private static int cap;
        private static int endpoints;
        internal static long checkedDoors,stillClosed,reopened,blocked,zipped,sorted,units;
        internal static void BeginWindow()=>checkedDoors=stillClosed=reopened=blocked=zipped=sorted=units=0;
        internal static void Reset()
        {
            Mode=cap=endpoints=0;
            BeginWindow();
        }
        internal static string Report()=>
            $"dd_cap={cap} dd_mode={Mode} dd_endpoints={endpoints} dd_checks={checkedDoors} dd_closed={stillClosed} dd_reopen={reopened} dd_blocked={blocked} dd_zip={zipped} dd_sort={sorted} dd_units={units}";
        private static bool Clean(int t)=>!(Harmony.GetPatchInfo(typeof(Zipper).Module.ResolveMethod(0x06000000|t)!)?.Owners.Count>0);

        internal static void Select(int requested)
        {
            if((uint)requested>3) throw new ArgumentOutOfRangeException(nameof(requested));
            cap=Mode=0;
            BeginWindow();
            if(typeof(Zipper).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
               typeof(Queueue<ZipBuffProduct>).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b") ||
               !new[]{0x668e,0x6498,0x2afb,0x8f38,0x8f3a,0x8214,0x8215,0x8219,0x8220}.All(Clean)) return;
            if(Clean(0x80f6) && Clean(0x80d6) && Clean(0x80d7)) cap|=1;
            if(new[]{0x8666,0x8655,0x8657,0x8658,0x8114}.All(Clean)) cap|=2;
            if(cap!=0) Mode=requested;
        }

        internal static void Bind(FluxInline net)
        {
            if(!net.direct || net.send.Target!=null ||
               net.send.Method!=AccessTools.DeclaredMethod(typeof(ResidentPorts),nameof(ResidentPorts.Send))) return;
            endpoints=0;
            for(int j=0;j<net.exits.Length;++j)
            {
                ref var edge=ref net.exits[j];
                if(edge.To>=0 || !edge.Data.IsConnected || edge.Gate!=null) continue;
                var peer=edge.Data.ConnectedTo.ValueOrNull;
                if(peer==null || peer.IsDestroyed || peer is IEntityWithPortsEarlyExit) continue;
                bool zip=peer.GetType()==typeof(Zipper);
                if(!zip && peer.GetType()!=typeof(Sorter)) continue;
                if(net.inlets==null) net.inlets=new LinkedDevice[net.exits.Length];
                if(zip) net.inlets[j].Zip=(Zipper)peer;
                else net.inlets[j].Sort=(Sorter)peer;
                ++endpoints;
            }
        }

        // The input clock must be the unmodified simulation clock. A custom
        // provider is observable before a same-step stack attempt.
        private static readonly AccessTools.FieldRef<Zipper,ISimLoopEvents> ZClock=Field<Zipper,ISimLoopEvents>("m_simLoopEvents");
        private static readonly AccessTools.FieldRef<Zipper,bool> ZLow=Field<Zipper,bool>("m_isMissingPower");
        private static readonly AccessTools.FieldRef<Zipper,bool> ZAllow=Field<Zipper,bool>("m_canWorkOnLowPower");
        private static readonly AccessTools.FieldRef<Zipper,MixedPile[]> SlotsIn=Field<Zipper,MixedPile[]>("m_inputBuffer");
        private static readonly AccessTools.FieldRef<Zipper,SimStep[]> Stamps=Field<Zipper,SimStep[]>("m_inputBufferSteps");
        private static readonly AccessTools.FieldRef<Zipper,Quantity> InputQuantity=Field<Zipper,Quantity>("<QuantityInInputBuffer>k__BackingField");
        private static readonly AccessTools.FieldRef<Sorter,ISimLoopEvents> SClock=Field<Sorter,ISimLoopEvents>("m_simLoopEvents");
        private static readonly AccessTools.FieldRef<Sorter,bool> SLow=Field<Sorter,bool>("m_isMissingPower");
        private static readonly AccessTools.FieldRef<Sorter,bool> SAllow=Field<Sorter,bool>("m_canWorkOnLowPower");
        private static readonly AccessTools.FieldRef<Sorter,Queueue<ZipBuffProduct>> Queue=Field<Sorter,Queueue<ZipBuffProduct>>("m_outputBuffer");
        private static readonly AccessTools.FieldRef<Sorter,Quantity> OutputQuantity=Field<Sorter,Quantity>("<QuantityInOutputBuffer>k__BackingField");
        private static readonly AccessTools.FieldRef<Sorter,Duration> Hold=Field<Sorter,Duration>("m_consumePowerFor");
        private static readonly Func<Duration> DurationNow=Timer();
        private static Func<Duration> Timer()
        {
            var d=new DynamicMethod("ReadSorterHold",typeof(Duration),Type.EmptyTypes,typeof(DeviceDoors),true);
            var il=d.GetILGenerator();
            il.Emit(OpCodes.Ldsfld,AccessTools.Field(typeof(Sorter),"CONSUME_POWER_FOR"));
            il.Emit(OpCodes.Ret);
            return (Func<Duration>)d.CreateDelegate(typeof(Func<Duration>));
        }

        // -1 asks the caller to use the original port, 0 means closed, and
        // 1 means open. A null product never mutates state.
        private static int Apply(ref LinkedDevice link,ref Edge edge,ProductProto? product,int amount)
        {
            if(link.Zip is Zipper z)
            {
                if(z.IsDestroyed || z.Id.Value!=edge.Peer || (cap&1)==0) return -1;
                if(!z.IsEnabled || ZLow(z) && !ZAllow(z)) return 0;
                int k=edge.Port;
                var cells=SlotsIn(z);
                if(!(ZClock(z) is SimLoopEvents clock) || cells==null || (uint)k>=(uint)cells.Length ||
                   Stamps(z)==null || (uint)k>=(uint)Stamps(z).Length) return -1;
                // MixedPile.Stack requires two mixed piles. A full plain
                // inlet refuses even a second same-product delivery this tick.
                if(cells[k].IsNotEmpty) return 0;
                if(product==null) return 1;
                var qty=new Quantity(amount);
                cells[k]=MixedPile.FromPlain(product,qty);
                Stamps(z)[k]=clock.CurrentStep;
                InputQuantity(z)+=qty;
                ++zipped;
                return 1;
            }
            if(link.Sort is Sorter s)
            {
                if(s.IsDestroyed || s.Id.Value!=edge.Peer || (cap&2)==0) return -1;
                if(!s.IsEnabled || SLow(s) && !SAllow(s) || s.QuantityInOutputBuffer>=s.MaxBufferSize) return 0;
                if(!(SClock(s) is SimLoopEvents clock) || Queue(s)==null) return -1;
                if(product==null) return 1;
                // The capacity test is before the offer. A successful full
                // packet may carry the queue beyond MaxBufferSize.
                var qty=new Quantity(amount);
                Queue(s).Enqueue(new ZipBuffProduct(MixedPile.FromPlain(product,qty),clock.CurrentStep));
                OutputQuantity(s)+=qty;
                Hold(s)=DurationNow();
                ++sorted;
                return 1;
            }
            return -1;
        }
        internal static bool Recheck(FluxInline net,int j,int key)
        {
            ref var edge=ref net.exits[j];
            ref var link=ref net.inlets![j];
            ++checkedDoors;
            if((Mode&1)!=0 && link.Product is ProductProto p && key==1+p.SlimId.Value &&
               Apply(ref link,ref edge,null,0)==0)
            {
                ++stillClosed;
                return true;
            }
            ++reopened;
            net.proof[edge.Proof]=0;
            return false;
        }
        internal static bool Offer(FluxInline net,int j,ProductProto product,int request,
                                   out int moved,out int stable)
        {
            stable=moved=0;
            ref var link=ref net.inlets![j];
            if(Mode==0 || link.Zip==null && link.Sort==null || !ReferenceEquals(net,Exchange.current)) return false;
            ref var edge=ref net.exits[j];
            if(!ReferenceEquals(product,link.Product))
            {
                net.proof[edge.Proof]=0;
                if(!Plain(product) || product.MixedMember.HasValue || !product.Type.Matches(edge.Data.AllowedProductType) ||
                   (uint)product.SlimId.Value>=(uint)net.db.Length || !ReferenceEquals(net.db[product.SlimId.Value],product))
                    return false;
                link.Product=product;
            }
            int amount=Math.Min(Transfer,request);
            if(amount<=0 || amount>0xffffff) return false;
            bool write=(Mode&2)!=0;
            int verdict=Apply(ref link,ref edge,write?product:null,amount);
            if(verdict<0 || verdict>0 && !write) return false;
            if(verdict==0)
            {
                ++blocked;
                if((Mode&1)!=0)
                {
                    int key=1+product.SlimId.Value;
                    net.proof[edge.Proof]=key;
                    stable=-key;
                }
            }
            else
            {
                net.proof[edge.Proof]=0;
                units+=amount;
                moved=amount;
            }
            ++net.outgoing;
            ++ResidentPorts.OutOffers;
            ResidentPorts.OutAccepted+=moved;
            return true;
        }
    }
}
