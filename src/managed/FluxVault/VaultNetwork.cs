using System;
using System.Collections.Generic;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Buildings.Farms;
using Mafi.Core.Entities.Static;
using Mafi.Core.Factory.Sorters;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports;
using Mafi.Core.Products;
using Mafi.Core.Simulation;
using DispatchQueue=Mafi.Collections.Queueue<Mafi.Core.Factory.Zippers.ZipBuffProduct>;

namespace CoISimProfiler;
internal sealed partial class FluxInline
{
    internal static unsafe partial class Turn
    {
        private static class NetworkDoors
        {
            internal static readonly AccessTools.FieldRef<Zipper,ISimLoopEvents> ClockZ=Field<Zipper,ISimLoopEvents>("m_simLoopEvents");
            internal static readonly AccessTools.FieldRef<Sorter,ISimLoopEvents> ClockS=Field<Sorter,ISimLoopEvents>("m_simLoopEvents");
            internal static readonly AccessTools.FieldRef<Zipper,MixedPile[]> SlotsIn=Field<Zipper,MixedPile[]>("m_inputBuffer");
            internal static readonly AccessTools.FieldRef<Zipper,SimStep[]> Times=Field<Zipper,SimStep[]>("m_inputBufferSteps");
            internal static readonly AccessTools.FieldRef<Sorter,DispatchQueue> Queue=Field<Sorter,DispatchQueue>("m_outputBuffer");
            internal static readonly Read<Zipper> Zip=Compile<Zipper>(
                "0:b:<IsEnabled>k__BackingField","1:b:<IsDestroyed>k__BackingField","2:b:m_isMissingPower","3:b:m_canWorkOnLowPower",
                "5:i:<QuantityInInputBuffer>k__BackingField/Value","8:r:m_inputBuffer","10:r:m_inputBufferSteps");
            internal static readonly Read<Sorter> Sort=Compile<Sorter>(
                "0:b:<IsEnabled>k__BackingField","1:b:<IsDestroyed>k__BackingField","2:b:m_isMissingPower","3:b:m_canWorkOnLowPower",
                "5:i:<QuantityInOutputBuffer>k__BackingField/Value","8:r:m_outputBuffer","10:i:<MaxBufferSize>k__BackingField/Value","11:i:m_consumePowerFor/Ticks");
            internal static readonly Read<SimLoopEvents> Frame=Compile<SimLoopEvents>("4:i:<CurrentStep>k__BackingField/Value");
            internal static readonly AccessTools.FieldRef<Farm,ProductBuffer> Water=Field<Farm,ProductBuffer>("m_importedWaterBuffer");
            internal static readonly Read<Farm> FieldInput=Compile<Farm>(
                "0:b:<IsEnabled>k__BackingField","1:b:<IsDestroyed>k__BackingField",
                "2:i:<StoredFertilizerCount>k__BackingField/Value","3:i:<StoredFertilizerCapacity>k__BackingField/Value",
                "8:r:m_importedWaterBuffer");
            internal static readonly Read<ProductBuffer> Supply=Compile<ProductBuffer>(
                "10:i:<Quantity>k__BackingField/Value","11:i:<Capacity>k__BackingField/Value",
                "12:r:<Product>k__BackingField","13:b:<IsDestroyed>k__BackingField");
            internal static readonly int Duration=((Duration)AccessTools.Field(typeof(Sorter),"CONSUME_POWER_FOR").GetValue(null)!).Ticks;
            internal static readonly Read<MixedPile[]>[] Bits=new Read<MixedPile[]>[16];
            internal static readonly Read<SimStep[]>[] Ticks=new Read<SimStep[]>[16];
            static NetworkDoors()
            {
                for(int i=0;i<Bits.Length;i++) {
                    Bits[i]=CompileAt<MixedPile[]>(i,"12:u:m_packed");
                    Ticks[i]=CompileAt<SimStep[]>(i,"13:i:Value");
                }
            }
        }
        private sealed partial class Table
        {
            internal int ZipBindings,SortBindings,FieldBindings;
            private long BindNetwork(VaultHeader* header)
            {
                if(header->Inlets==IntPtr.Zero ||
                   typeof(DispatchQueue).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b") ||
                   !Cargo.Allowed(0x668e,0x6498,0x2afb,0x8f38,0x8f3a,0x8214,0x8215,0x8219,0x8220)) return 0;
                bool zip=Cargo.Allowed(0x80f6,0x80d6,0x80d7);
                bool sort=Cargo.Allowed(0x8666,0x8655,0x8657,0x8658,0x8114) && Clean(typeof(DispatchQueue),"Enqueue");
                bool farm=Cargo.Allowed(0xab29,0xab2b,0xab4f,0x934c,0x934d,0x9351,0x9353,0x9364,0x9366,0x9367);
                var addresses=(IntPtr*)header->Inlets;
                // The game normally supplies one directed edge per input.
                // Reject aliases instead of creating two virtual slot heads.
                var linked=new Dictionary<long,int>();
                for(int i=0;i<Lane.exits.Length;i++) {
                    ref var e=ref Lane.exits[i];
                    if(e.To>=0 || !e.Data.IsConnected || !(e.Data.ConnectedTo.ValueOrNull is Zipper)) continue;
                    var id=((long)e.Peer<<32)|(uint)e.Port;
                    linked[id]=linked.ContainsKey(id)?-1:i;
                }
                long bytes=0;
                for(int j=0;j<Lane.exits.Length;j++)
                {
                    ref var e=ref Lane.exits[j];
                    if(e.To>=0 || e.Gate!=null || addresses[j]!=IntPtr.Zero || !e.Data.IsConnected || !e.Data.IsValid) continue;
                    var peer=e.Data.ConnectedTo.ValueOrNull;
                    if(peer==null || peer is IEntityWithPortsEarlyExit || peer.Id.Value!=e.Peer || peer.IsDestroyed) continue;
                    IntPtr* p;
                    if(zip && peer.GetType()==typeof(Zipper) && peer is Zipper z)
                    {
                        int k=e.Port;
                        var slots=NetworkDoors.SlotsIn(z);
                        var times=NetworkDoors.Times(z);
                        if(!(NetworkDoors.ClockZ(z) is SimLoopEvents clock) || slots==null || times==null ||
                           slots.Length>16 || (uint)k>=(uint)slots.Length || (uint)k>=(uint)times.Length ||
                           linked[((long)e.Peer<<32)|(uint)k]!=j || e.Data.ConnectedPortToken.PortIndex!=k) continue;
                        Pin(z); Pin(slots); Pin(times); Pin(clock);
                        p=Block<IntPtr>(18);
                        NetworkDoors.Zip(z,p); NetworkDoors.Frame(clock,p);
                        NetworkDoors.Bits[k](slots,p); NetworkDoors.Ticks[k](times,p);
                        p[7]=(IntPtr)(-3); p[11]=*(IntPtr*)p[10];
                        ++ZipBindings;
                    }
                    else if(sort && peer.GetType()==typeof(Sorter) && peer is Sorter s)
                    {
                        var queue=NetworkDoors.Queue(s);
                        if(!(NetworkDoors.ClockS(s) is SimLoopEvents clock) || queue==null ||
                           NetworkDoors.Duration<=0 || s.MaxBufferSize.Value<=0) continue;
                        Pin(s); Pin(queue); Pin(clock);
                        p=Block<IntPtr>(18);
                        NetworkDoors.Sort(s,p); NetworkDoors.Frame(clock,p);
                        p[7]=(IntPtr)(-4);
                        p[12]=(IntPtr)NetworkDoors.Duration;
                        p[13]=(IntPtr)1;
                        ++SortBindings;
                    }
                    else if(farm && peer.GetType()==typeof(Farm) && peer is Farm f)
                    {
                        char port=e.Data.ConnectedPortToken.Name;
                        if(port!='A' && port!='B') continue;
                        var supply=NetworkDoors.Water(f);
                        if(port=='A' && (supply==null || supply.GetType()!=typeof(ProductBuffer) || !ProductOK(supply.Product)))
                            continue;
                        Pin(f);
                        p=Block<IntPtr>(18);
                        NetworkDoors.FieldInput(f,p);
                        if(port=='A') { Pin(supply!); NetworkDoors.Supply(supply!,p); }
                        p[7]=(IntPtr)(port=='A'?-5:-6);
                        ++FieldBindings;
                    }
                    else continue;
                    var accepted=Block<byte>(Lane.db.Length);
                    for(int k=0;k<Lane.db.Length;k++)
                    {
                        var product=Lane.db[k];
                        if(Board->Proto[k].Ok!=0 && ProductOK(product) && product.Type.Matches(e.Data.AllowedProductType))
                            accepted[k]=1;
                    }
                    bytes+=18*IntPtr.Size+Lane.db.Length;
                    p[6]=(IntPtr)accepted;
                    p[9]=*(IntPtr*)p[8];
                    p[16]=(IntPtr)(j+1);
                    addresses[j]=(IntPtr)p;
                }
                return bytes;
            }
            internal void ApplyNetwork()
            {
                int next=Plan->NetHead;
                var edges=(IntPtr*)Plan->Inlets;
                while(next!=0)
                {
                    int index=next-1;
                    var p=(IntPtr*)edges[index];
                    ref var e=ref Lane.exits[index];
                    var peer=e.Data.ConnectedTo.ValueOrNull!;
                    var pile=MixedPile.FromPlain(Lane.db[(int)p[14]-1],new Quantity((int)p[15]));
                    if((int)p[7]==-3) NetworkDoors.SlotsIn((Zipper)peer)[e.Port]=pile;
                    else NetworkDoors.Queue((Sorter)peer).Enqueue(new ZipBuffProduct(pile,Lane.now));
                    next=(int)p[17];
                    p[14]=p[15]=p[17]=IntPtr.Zero;
                }
                Plan->NetHead=Plan->NetTail=0;
            }
        }
    }
}
