using System;
using System.Collections.Generic;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities.Static;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Mafi.Core.Simulation;

namespace CoISimProfiler;
internal sealed partial class FluxInline
{
    internal static unsafe partial class Turn
    {
        private static class Intakes
        {
            internal static readonly Read<StorageBase> Base=Compile<StorageBase>(
                "1:i:m_transferLimitUsed/Value","2:i:m_nextTransferResetSimStep/Value",
                "3:i:<LastProductStoreStep>k__BackingField/Value","6:r:m_proto","11:r:m_simLoopEvents");
            internal static readonly Read<Storage> Warehouse=Compile<Storage>(
                "4:s:<LastReceivedProductId>k__BackingField/Value","5:i:<TransportUntilPercent>k__BackingField/RawValue");
            internal static readonly Read<LogisticsBuffer> Inventory=Compile<LogisticsBuffer>(
                "14:i:<Capacity>k__BackingField/Value","15:b:<CleaningMode>k__BackingField");
            internal static readonly Read<StorageBaseProto> Limits=Compile<StorageBaseProto>(
                "9:i:TransferLimit/Value","10:i:TransferLimitDuration/Ticks");
            internal static readonly Read<SimLoopEvents> Step=Compile<SimLoopEvents>("13:i:<CurrentStep>k__BackingField/Value");
            internal static readonly AccessTools.FieldRef<StorageBase,ISimLoopEvents> Clock=
                Field<StorageBase,ISimLoopEvents>("m_simLoopEvents");
            internal static readonly AccessTools.FieldRef<StorageBase,StorageBaseProto> Type=
                Field<StorageBase,StorageBaseProto>("m_proto");
            internal static readonly Read<Lift> Hold=Compile<Lift>("4:i:m_pendingInputStep/Value","5:b:m_canWorkOnLowPower");
        }

        private sealed partial class Table
        {
            private bool PrepareStore(int row,Storage s,IoPortData port,IntPtr* p)
            {
                var dock=(IntPtr*)State->Rows[row].Data;
                if(State->Rows[row].End!=Valve.Marker || dock[Slots+18]==IntPtr.Zero ||
                   !(s.Buffer.ValueOrNull is LogisticsBuffer b) || b.GetType()!=Payment.StockType ||
                   !ProductOK(b.Product) || !ReferenceEquals(b.Product,b.Product.MixedMemberOrSelf) ||
                   !b.Product.Type.Matches(port.AllowedProductType) ||
                   !(Cargo.Accounts.GetValue(b) is ProductStats balance) ||
                   !(Intakes.Clock(s) is SimLoopEvents clock) || Intakes.Type(s)==null) return false;
                var proto=Intakes.Type(s);
                Pin(proto); Pin(clock);
                p[0]=(IntPtr)dock;
                Intakes.Base(s,p); Intakes.Warehouse(s,p); Intakes.Inventory(b,p);
                Intakes.Limits(proto,p); Intakes.Step(clock,p);
                p[7]=(IntPtr)(-1);
                p[8]=*(IntPtr*)p[6];
                p[12]=*(IntPtr*)p[11];
                Cargo.Stock(b,p+16);
                BindOutput(p+16,balance,b.Product);
                return true;
            }
            private long BindIntakes(VaultHeader* h)
            {
                if(h->Inlets==IntPtr.Zero || h->Outlets==IntPtr.Zero) return 0;
                bool store=Cargo.Allowed(0x9f69,0x9f6a,0x9f6b,0x9f6d,0x9f6f,0x9e7a,0x9eb8,
                    0x9ea2,0x9f3f,0x9e89,0x9e38,0x9f27,0x9f28,0x13c7);
                bool lift=Cargo.Allowed(0x8a59,0x8a5a,0x8210,0x8219,0x8220);
                if(!store && !lift) return 0;
                var rows=new Dictionary<int,int>();
                for(int i=0;i<Owner.Length;++i)
                {
                    int tag=State->Rows[i].Type&7;
                    if(tag==4 && store || tag==3 && lift) rows.Add(Owner[i].Id.Value,i);
                }
                long bytes=0;
                var entries=(IntPtr*)h->Inlets;
                var outlets=(IntPtr*)h->Outlets;
                for(int j=0;j<Lane.exits.Length;++j)
                {
                    ref var e=ref Lane.exits[j];
                    if(e.To>=0 || entries[j]!=IntPtr.Zero || e.Gate==null || !e.Data.IsConnected || !e.Data.IsValid ||
                       !rows.TryGetValue(e.Peer,out int i) || !ReferenceEquals(e.Gate,Owner[i]) ||
                       !ReferenceEquals(e.Data.ConnectedTo.ValueOrNull,Owner[i])) continue;
                    if(Owner[i] is Storage storage)
                    {
                        var p=Block<IntPtr>(36);
                        bytes+=36*8;
                        if(PrepareStore(i,storage,e.Data,p)) entries[j]=(IntPtr)p;
                    }
                    if(Owner[i] is Lift elevator && outlets[i]!=IntPtr.Zero)
                    {
                        var p=Block<IntPtr>(8);
                        var valid=Block<byte>(Lane.db.Length);
                        for(int k=0;k<Lane.db.Length;++k)
                        {
                            var proto=Lane.db[k];
                            if(Board->Proto[k].Ok!=0 && ProductOK(proto) && proto.Type.Matches(e.Data.AllowedProductType))
                                valid[k]=1;
                        }
                        p[0]=State->Rows[i].Data;
                        p[1]=outlets[i];
                        p[2]=(IntPtr)i;
                        p[3]=(IntPtr)valid;
                        Intakes.Hold(elevator,p);
                        p[7]=(IntPtr)(-2);
                        bytes+=8*8+Lane.db.Length;
                        entries[j]=(IntPtr)p;
                    }
                }
                return bytes;
            }
        }
    }
}
