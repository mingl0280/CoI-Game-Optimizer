using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Entities;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Roster=Mafi.Collections.LystMutableDuringIter<Mafi.Core.Entities.IEntityWithSimUpdate>;

namespace CoISimProfiler;

// One object per world. Device outputs see the actual queues immediately,
// including earlier devices' writes in the same native range. Only accepted
// shipments enter the journal. No per-device boundary crossings are needed.
internal sealed partial class FluxDevices : IResidentLane,IDisposable
{
    private const int Head=8,Width=5,Limit=8192;
    private static class Native
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int Bind(IntPtr ctx,IntPtr box,int words);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int Drain(IntPtr ctx);
        internal static readonly Bind fr_devices=ResidentLibrary.Bind<Bind>(nameof(fr_devices));
        internal static readonly Drain fr_sync=ResidentLibrary.Bind<Drain>(nameof(fr_sync));
    }

    private static readonly AccessTools.FieldRef<MiniZipper,MixedPile[]> Slots=
        AccessTools.FieldRefAccess<MiniZipper,MixedPile[]>("m_inputBuffer");
    private static readonly AccessTools.FieldRef<MiniZipper,SimStep[]> Stamps=
        AccessTools.FieldRefAccess<MiniZipper,SimStep[]>("m_inputBufferSteps");
    private static readonly AccessTools.FieldRef<MiniZipper,int> Spare=
        AccessTools.FieldRefAccess<MiniZipper,int>("m_reservePortIndex");
    private static readonly AccessTools.FieldRef<MiniZipper,SimStep> Stamp=
        AccessTools.FieldRefAccess<MiniZipper,SimStep>("m_reserveStep");
    private static readonly AccessTools.FieldRef<MiniZipper,MixedPile> Reserve=
        AccessTools.FieldRefAccess<MiniZipper,MixedPile>("m_reservePile");
    private static readonly AccessTools.StructFieldRef<IoPortToken,byte> Index=
        AccessTools.StructFieldRefAccess<IoPortToken,byte>("PortIndex");

    private readonly FluxResident lane;
    private readonly ProductProto[] products;
    private readonly IEntityWithSimUpdate[] rows;
    private readonly int[] ids;
    private readonly IntPtr ctx;
    private readonly int[] box;
    private readonly bool enabled;
    private GCHandle pin;
    private int now,capturing=-1;
    private long gates,attempts,skipped,accepted,qty,flushes,shared;

    internal FluxDevices(Roster list,ProductProto[] products,
        Func<int,int,int,int,int,IoPortData,bool,int> send,bool batchPower=false,bool agenda=false,bool devices=true,
        bool lifts=false,bool liftGates=false)
    {
        lane=new FluxResident(list,products,send,batchPower,agenda);
        this.products=products;
        enabled=devices;
        try
        {
            T Get<T>(string name)=>(T)AccessTools.Field(typeof(FluxResident),name).GetValue(lane)!;
            rows=Get<IEntityWithSimUpdate[]>("rows");
            ids=Get<int[]>("ids");
            ctx=Get<IntPtr>("handle");
            box=new int[Head+(enabled?Limit*Width:0)];
            if(enabled)
            {
                pin=GCHandle.Alloc(box,GCHandleType.Pinned);
                if(Native.fr_devices(ctx,pin.AddrOfPinnedObject(),box.Length)!=Limit)
                    throw new NotSupportedException("Incompatible device journal");
            }
            ConfigureLifts(list,lifts,liftGates,Get<IoPortData[][]>("ports"));
        }
        catch { Dispose(); throw; }
    }
    internal int[] Refusals(Action<int[],IoPortData,int> register)=>lane.Refusals(register);
    public void Dispose()
    {
        lane.Dispose();
        ReleaseLifts();
        if(pin.IsAllocated) pin.Free();
    }
    public bool Owns(int id)=>id!=capturing && lane.Owns(id);
    internal void Begin(int step)
    {
        // A direct adapter can remain active between ticks. Such receipts
        // use the preceding clock, so materialize them before fr_begin.
        if(box[0]!=0) Flush();
        lane.Begin(step);
        now=step;
        BeginLifts();
    }
    internal void Advance(int order)
    {
        PublishLastLift();
        lane.Advance(order);
    }
    private void Flush()
    {
        ++flushes;
        if(Native.fr_sync(ctx)!=1) throw new InvalidOperationException("Device mirror mismatch");
    }
    internal void Finish()
    {
        PublishLastLift();
        lane.Finish();
        EndLifts();
        // An input can be newer than every owned row in this roster.
        if(box[0]!=0) Flush();
        if(unchecked((int)accepted)!=box[3] || unchecked((int)qty)!=box[4])
            throw new InvalidOperationException("Dropped device receipt");
    }
    internal string Report()=>lane.Report()+
        $" fd_enabled={(enabled?1:0)} fd_gates={gates} fd_offers={attempts} fd_closed={skipped} fd_writes={accepted} fd_units={qty} fd_batches={box[2]} fd_high={box[5]} fd_tail={flushes} fd_nested={shared}"+LiftReport();

    private bool Open(int row,int port)
    {
        if(rows[row] is Transport t)
        {
            var queue=t.TransportedProducts;
            if(queue.Count==0) return true;
            var tail=queue[queue.Count-1];
            return tail.TrajectoryIndexRelative+t.ProductsIndexBase>=t.Prototype.ProductSpacingWaypoints ||
                   tail.Quantity.Value<t.Prototype.MaxQuantityPerTransportedProduct.Value;
        }
        var z=(MiniZipper)rows[row];
        ref var slot=ref Slots(z)[port];
        if(slot.IsEmpty) return true;
        if(Stamps(z)[port].Value==now) return slot.CanStackMore;
        ref var other=ref Reserve(z);
        return other.IsEmpty || (Spare(z)==port && Stamp(z).Value==now && other.CanStackMore);
    }
    public bool CouldReceive(int receiverId,int port)
    {
        if(!enabled || box[1]!=0) return lane.CouldReceive(receiverId,port);
        ++gates;
        return Open(ids[receiverId]-1,port);
    }
    public int Receive(int receiverId,int port,int productId,int offered,int limit,int category,int cap)
    {
        if(!enabled || box[1]!=0)
        {
            ++shared;
            return lane.Receive(receiverId,port,productId,offered,limit,category,cap);
        }
        int row=ids[receiverId]-1;
        ++attempts;
        var product=products[productId];
        // Prior interception has already checked the incoming type,
        // construction state, phantom products and concrete member ID.
        if(category<0 && !product.IsPhantom && !product.MixedCategory.HasValue && !Open(row,port))
        {
            ++skipped;
            return 0;
        }
        if(box[0]>=Limit) Flush();
        var token=default(IoPortToken);
        Index(ref token)=checked((byte)port);
        var receiver=(IEntityWithPorts)rows[row];
        int stored;
        int previous=capturing;
        capturing=receiverId;
        try
        {
            // Same physical receiver and same product. Bypass only our own
            // prefix on this entity, leaving every external actor enabled.
            stored=offered-receiver.ReceiveAsMuchAsFromPort(product.WithQuantity(new Quantity(offered)),token).Value;
        }
        finally { capturing=previous; }
        if(stored==0) return 0;
        if((uint)stored>(uint)offered) throw new InvalidOperationException("Invalid receipt");
        int at=Head+box[0]*Width;
        box[at]=row; box[at+1]=port; box[at+2]=productId; box[at+3]=offered; box[at+4]=stored;
        ++box[0]; ++accepted; qty+=stored;
        return stored;
    }
}
