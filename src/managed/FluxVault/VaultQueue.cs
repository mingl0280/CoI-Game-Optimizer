using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Buildings.Farms;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities;
using Mafi.Core.Factory;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.Sorters;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports.Io;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Simulation;
using Ring=Mafi.Collections.Queueue<Mafi.Core.Factory.Zippers.ZipBuffProduct>;

namespace CoISimProfiler;
internal sealed partial class FluxInline
{
    // The last two columns of the inactive legacy planes. A negative
    // link denotes a possible rollover and always uses the host counter.
    // Rows at the end of a full queue also use the original operation.
    private unsafe int* checkpoint;
    private unsafe int* transferLog;
    private int transferCount;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private unsafe bool PostMonth(int row,bool moved)
    {
        if(transferLog==null || checkpoint[row]<0 || transferCount>=nodes.Length-1) return false;
        int size=++transferCount;
        transferLog[size]=moved?~row:row;
        System.Threading.Volatile.Write(ref transferLog[0],size);
        return true;
    }
    internal static unsafe partial class Turn
    {
        private static class Queues
        {
            internal const int Width=55,Stride=14;
            internal static readonly int Duration=((Duration)AccessTools.Field(typeof(Zipper),"CONSUME_POWER_FOR").GetValue(null)!).Ticks;
            internal static readonly AccessTools.FieldRef<Zipper,Ring> FIFO=Field<Zipper,Ring>("m_outputBuffer");
            internal static readonly AccessTools.FieldRef<Zipper,IElectricityConsumer> PowerZ=Field<Zipper,IElectricityConsumer>("m_electricityConsumer");
            internal static readonly AccessTools.FieldRef<Sorter,IElectricityConsumer> PowerS=Field<Sorter,IElectricityConsumer>("m_electricityConsumer");
            internal static readonly AccessTools.FieldRef<Zipper,LystStruct<IoPortData>> Out=Field<Zipper,LystStruct<IoPortData>>("m_allPorts");
            internal static readonly AccessTools.FieldRef<Zipper,Option<int[]>> First=Field<Zipper,Option<int[]>>("m_priorityOutputPortIndices");
            internal static readonly AccessTools.FieldRef<Zipper,Option<int[]>> Next=Field<Zipper,Option<int[]>>("m_nonPriorityOutputPortIndices");
            internal static readonly AccessTools.FieldRef<Sorter,IoPortData?> Special=Field<Sorter,IoPortData?>("m_specialOutputPort");
            internal static readonly AccessTools.FieldRef<Sorter,IoPortData?> Normal=Field<Sorter,IoPortData?>("m_normalOutputPort");
            internal static readonly Read<Ring> Queue=Compile<Ring>("14:i:m_count","16:r:m_array","18:i:m_head");
            internal static readonly Read<Zipper> Zip=Compile<Zipper>(
                "0:b:<IsEnabled>k__BackingField","1:b:<IsDestroyed>k__BackingField","2:b:m_isMissingPower",
                "5:i:<QuantityInOutputBuffer>k__BackingField/Value","6:i:m_consumePowerFor/Ticks",
                "7:i:m_delay/Ticks","8:r:m_outputBuffer","10:r:m_simLoopEvents",
                "13:i:<MaxBufferSize>k__BackingField/Value","15:r:m_electricityConsumer",
                "21:i:<QuantityInInputBuffer>k__BackingField/Value","22:i:m_onlyPriorityOutputsBelowThreshold/Value",
                "23:b:<ForceEvenOutputs>k__BackingField","24:r:m_priorityOutputPortIndices/Value",
                "26:r:m_nonPriorityOutputPortIndices/Value","28:i:m_previousPriorityOutputPortIndexCache",
                "29:i:m_previousNonPriorityOutputPortIndexCache","33:r:m_allPorts/m_items","35:i:m_allPorts/<Count>k__BackingField");
            internal static readonly Read<Sorter> Sort=Compile<Sorter>(
                "0:b:<IsEnabled>k__BackingField","1:b:<IsDestroyed>k__BackingField","2:b:m_isMissingPower",
                "5:i:<QuantityInOutputBuffer>k__BackingField/Value","6:i:m_consumePowerFor/Ticks",
                "7:i:m_delay/Ticks","8:r:m_outputBuffer","10:r:m_simLoopEvents","15:r:m_electricityConsumer");
            private static readonly FieldInfo[] Fields=typeof(IoPortData?).GetFields(BindingFlags.Instance|BindingFlags.NonPublic);
            private static readonly string Present=Fields.Single(f=>f.FieldType==typeof(bool)).Name;
            private static readonly string Value=Fields.Single(f=>f.FieldType==typeof(IoPortData)).Name;
            internal static readonly Read<Sorter>[] SPorts=new[]{"m_specialOutputPort/","m_normalOutputPort/"}
                .Select(name=>Compile<Sorter>("13:b:"+name+Present,"0:r:"+name+Value+"/ConnectedTo/Value",
                    "2:j:"+name+Value+"/ConnectedPortToken/PortIndex","7:c:"+name+Value+"/Name",
                    "9:r:"+name+Value+"/AllowedProductType/m_protoType")).ToArray();
        }
        private sealed partial class Table
        {
            internal int BoundQueues;
            internal void ApplyQueues()
            {
                while(Plan->Resume>=0)
                {
                    int index=Plan->Resume;
                    var cmd=(IntPtr*)((IntPtr*)Plan->Outlets)[index];
                    var fifo=Queues.FIFO((Zipper)Owner[index]);
                    var head=fifo.Dequeue();
                    if(cmd[41]!=IntPtr.Zero)
                        fifo.EnqueueFirst(new ZipBuffProduct(MixedPile.FromPlain(head.Pile.Product,new Quantity((int)cmd[41])),head.EnqueuedAtStep));
                    Plan->Resume=(int)cmd[42]-1;
                }
            }
            private bool QueuePort(IoPortData port,IntPtr* p,byte* allowed)
            {
                if(!port.IsValid || !port.IsConnected ||
                   !(port.ConnectedTo.ValueOrNull is Entity peer) || !Link(port,p)) return false;
                Payment.Receiver(peer,p);
                p[8]=(IntPtr)port.Name;
                p[10]=*(IntPtr*)p[9];
                for(int k=0;k<Lane.db.Length;k++)
                {
                    var product=Lane.db[k];
                    if(allowed[k]!=0 && (!product.Type.Matches(port.AllowedProductType) ||
                       !Cargo.Connection(port,product))) allowed[k]=0;
                }
                return true;
            }
            private bool QueueOutputs(Zipper z,IntPtr* p,byte* allowed)
            {
                var first=Queues.First(z).ValueOrNull;
                var next=Queues.Next(z).ValueOrNull;
                ref var ports=ref Queues.Out(z);
                var items=ports.GetBackingArray();
                if(first==null || next==null || first.Length+next.Length>8 || items==null ||
                   ports.Count<0 || ports.Count>8 || items.Length<ports.Count) return false;
                Pin(first); Pin(next); Pin(items);
                p[25]=*(IntPtr*)p[24];
                p[27]=*(IntPtr*)p[26];
                p[30]=(IntPtr)first.Length;
                p[31]=(IntPtr)next.Length;
                p[34]=*(IntPtr*)p[33];
                p[36]=(IntPtr)ports.Count;
                var r=(IntPtr*)p[32];
                foreach(var indices in new[]{first,next})
                {
                    for(int j=0;j<indices.Length;j++,r+=Queues.Stride)
                    {
                        int slot=indices[j];
                        if((uint)slot>=(uint)ports.Count) return false;
                        Payment.Ports[slot](items,r);
                        r[11]=ArrayAt<int>.At(indices,j);
                        r[12]=(IntPtr)slot;
                        if(!QueuePort(items[slot],r,allowed)) return false;
                    }
                }
                return true;
            }
            private bool QueueOutputs(Sorter s,IntPtr* p,byte* allowed)
            {
                var r=(IntPtr*)p[32];
                for(int j=0;j<2;j++,r+=Queues.Stride)
                {
                    Queues.SPorts[j](s,r);
                    var data=j==0?Queues.Special(s):Queues.Normal(s);
                    if(!data.HasValue) { r[0]=IntPtr.Zero; continue; }
                    if(!QueuePort(data.Value,r,allowed)) return false;
                }
                p[31]=(IntPtr)2;
                return true;
            }
            private long BindQueues(VaultHeader* plan)
            {
                if(plan->Outlets==IntPtr.Zero || !Valve.Supported ||
                   !Cargo.Allowed(0x8f38,0x8f3a,0x8221,0x8215,0x8113,0x820b,0x820c,0x820d) ||
                   !Clean(typeof(Ring),"Dequeue") || !Clean(typeof(Ring),"EnqueueFirst") ||
                   !Clean(typeof(Ring),"Peek") || !Clean(typeof(Ring),"incVersion")) return 0;
                bool zip=Queues.Duration>0 && Cargo.Allowed(0x80ed,0x80f9,0x80f8,0x80d6,0x80da,0x80db,0x80dc,0x80de,0x668e,0x668f);
                bool sort=Cargo.Allowed(0x8663,0x8667,0x8657,0x8658,0x8651);
                long bytes=0;
                var slots=(IntPtr*)plan->Outlets;
                for(int i=0;i<Owner.Length;i++)
                {
                    if(State->Rows[i].Type!=0 || slots[i]!=IntPtr.Zero) continue;
                    var target=Owner[i];
                    bool zipper=zip && target.GetType()==typeof(Zipper);
                    if(!zipper && (!sort || target.GetType()!=typeof(Sorter))) continue;
                    Ring fifo;
                    IElectricityConsumer power;
                    ISimLoopEvents events;
                    var p=Block<IntPtr>(Queues.Width);
                    bytes+=Queues.Width*8;
                    Pin(target);
                    if(zipper)
                    {
                        var z=(Zipper)target;
                        fifo=Queues.FIFO(z); power=Queues.PowerZ(z); events=NetworkDoors.ClockZ(z);
                        Queues.Zip(z,p); p[12]=(IntPtr)1;
                        p[43]=(IntPtr)Queues.Duration;
                    }
                    else
                    {
                        var s=(Sorter)target;
                        fifo=NetworkDoors.Queue(s); power=Queues.PowerS(s); events=NetworkDoors.ClockS(s);
                        Queues.Sort(s,p); p[12]=(IntPtr)2;
                    }
                    if(!(events is SimLoopEvents clock) || fifo==null ||
                       !(power is ElectricityConsumer draw) || power.GetType()!=typeof(ElectricityConsumer)) continue;
                    var data=Elevators.Items(fifo);
                    if(data==null || data.Length<1 || data.Length>256) continue;
                    Pin(fifo); Pin(data); Pin(clock); Pin(draw);
                    NetworkDoors.Frame(clock,p); Queues.Queue(fifo,p);
                    p[9]=*(IntPtr*)p[8]; p[11]=*(IntPtr*)p[10]; p[17]=*(IntPtr*)p[16];
                    p[19]=(IntPtr)data.Length;
                    var cells=Block<IntPtr>(3*data.Length);
                    bytes+=24*data.Length;
                    Elevators.First(data,cells);
                    if(data.Length>1)
                    {
                        int stride=checked((int)((long)ArrayAt<ZipBuffProduct>.At(data,1)-(long)ArrayAt<ZipBuffProduct>.At(data,0)));
                        if(stride<16 || stride>96) continue;
                        for(int j=1;j<data.Length;j++)
                            for(int k=0;k<3;++k) cells[j*3+k]=cells[k]+j*stride;
                    }
                    p[20]=(IntPtr)cells;
                    var q=p+44;
                    q[1]=p[15]; q[2]=*(IntPtr*)p[15]; q[10]=p[2];
                    Payment.Meter(draw,q);
                    var allowed=Block<byte>(Lane.db.Length);
                    for(int k=0;k<Lane.db.Length;k++)
                        if(Board->Proto[k].Ok!=0 && ProductOK(Lane.db[k])) allowed[k]=1;
                    p[32]=(IntPtr)Block<IntPtr>(Queues.Stride*8);
                    bytes+=Lane.db.Length+Queues.Stride*8*8;
                    if(zipper?QueueOutputs((Zipper)target,p,allowed):QueueOutputs((Sorter)target,p,allowed))
                        p[37]=(IntPtr)allowed;
                    slots[i]=(IntPtr)p;
                    ++BoundQueues;
                }
                return bytes;
            }
        }
    }
}
