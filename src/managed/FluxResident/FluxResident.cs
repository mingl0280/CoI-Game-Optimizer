using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Entities;
using Mafi.Core.Factory;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Ports=Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.Core.Ports.Io.IoPortData>;
using Ring=Mafi.Collections.Queueue<Mafi.Core.Factory.Transports.TransportedProductMutable>;

namespace CoISimProfiler;

// A resident numerical graph, integrated at actual entity positions. All
// callbacks execute on the driver thread. Retained until structural edit.
internal sealed partial class FluxResident : IResidentLane, IDisposable
{
    private const string Library="FluxLive";
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Dispatch(int pending,int sender,int port,int product,int amount,int checkGate);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Error();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Create(
        [In] int[] words,int n,IntPtr tape,int capacity,Dispatch dispatch);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Release(IntPtr p);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Step(IntPtr p,int step);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Gate(IntPtr p,int i,int port);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Receipt(IntPtr p,int i,int port,
        int product,int quantity,int limit,int category,int cap,out int given);
    private static readonly Error fr_error=ResidentLibrary.Bind<Error>(nameof(fr_error));
    private static readonly Create fr_create=ResidentLibrary.Bind<Create>(nameof(fr_create));
    private static readonly Release fr_free=ResidentLibrary.Bind<Release>(nameof(fr_free));
    private static readonly Step fr_begin=ResidentLibrary.Bind<Step>(nameof(fr_begin));
    private static readonly Step fr_advance=ResidentLibrary.Bind<Step>(nameof(fr_advance));
    private static readonly Gate fr_gate=ResidentLibrary.Bind<Gate>(nameof(fr_gate));
    private static readonly Receipt fr_receive=ResidentLibrary.Bind<Receipt>(nameof(fr_receive));
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Refuse(IntPtr p,IntPtr values,int stride);
    private static readonly Refuse fr_refusals=ResidentLibrary.Bind<Refuse>(nameof(fr_refusals));

    private static AccessTools.FieldRef<T,V> F<T,V>(string name) where T:class => AccessTools.FieldRefAccess<T,V>(name);
    private static readonly AccessTools.FieldRef<Transport,IoPortData> Exit=F<Transport,IoPortData>("m_endOutputPortFast");
    private static readonly AccessTools.FieldRef<Transport,int> Stop=F<Transport,int>("m_endStopIndex");
    private static readonly AccessTools.FieldRef<Transport,int> Gap=F<Transport,int>("m_firstMovableProduct");
    private static readonly AccessTools.FieldRef<Transport,int> Origin=F<Transport,int>("<ProductsIndexBase>k__BackingField");
    private static readonly AccessTools.FieldRef<Transport,int> Version=F<Transport,int>("<ProductsStateVersion>k__BackingField");
    private static readonly AccessTools.FieldRef<Transport,int> Moved=F<Transport,int>("<MovedStepsTotal>k__BackingField");
    private static readonly AccessTools.FieldRef<Transport,bool> Moving=F<Transport,bool>("<IsMoving>k__BackingField");
    private static readonly AccessTools.FieldRef<Transport,bool> Packed=F<Transport,bool>("m_allProductsAreImmediatelyBehindFirstProduct");
    private static readonly AccessTools.FieldRef<Transport,bool> Pending=F<Transport,bool>("m_pendingEndsRefresh");
    private static readonly AccessTools.FieldRef<Transport,bool> Low=F<Transport,bool>("m_powerLow");
    private static readonly AccessTools.FieldRef<Transport,bool> Tolerate=F<Transport,bool>("m_canWorkOnLowPower");
    private static readonly AccessTools.FieldRef<Transport,Option<IElectricityConsumer>> Power=F<Transport,Option<IElectricityConsumer>>("m_electricityConsumer");
    private static readonly AccessTools.FieldRef<Transport,ExitedTransportProduct?> Recent=F<Transport,ExitedTransportProduct?>("m_recentlyExitedProduct");
    private static readonly AccessTools.FieldRef<Transport,ProductivityCounter> Count=F<Transport,ProductivityCounter>("m_productivityCounter");
    private static readonly AccessTools.FieldRef<MixedMemberProductProto,byte> Member=F<MixedMemberProductProto,byte>("MemberIndex");

    private static readonly AccessTools.FieldRef<MiniZipper,Ports> Inputs=F<MiniZipper,Ports>("m_connectedInputPortsCache");
    private static readonly AccessTools.FieldRef<MiniZipper,Ports> Outputs=F<MiniZipper,Ports>("m_connectedOutputPortsCache");
    private static readonly AccessTools.FieldRef<MiniZipper,int> InIndex=F<MiniZipper,int>("m_lastUsedInputPortIndex");
    private static readonly AccessTools.FieldRef<MiniZipper,int> OutIndex=F<MiniZipper,int>("m_lastUsedOutputPortIndex");
    private static readonly AccessTools.FieldRef<MiniZipper,int> Spare=F<MiniZipper,int>("m_reservePortIndex");
    private static readonly AccessTools.FieldRef<MiniZipper,SimStep> ReserveTime=F<MiniZipper,SimStep>("m_reserveStep");
    private static readonly AccessTools.FieldRef<MiniZipper,MixedPile> Reserve=F<MiniZipper,MixedPile>("m_reservePile");
    private static readonly AccessTools.FieldRef<MiniZipper,MixedPile[]> Slots=F<MiniZipper,MixedPile[]>("m_inputBuffer");
    private static readonly AccessTools.FieldRef<MiniZipper,SimStep[]> Times=F<MiniZipper,SimStep[]>("m_inputBufferSteps");
    private static readonly AccessTools.FieldRef<MiniZipper,Quantity> Total=F<MiniZipper,Quantity>("m_quantityInInputBuffer");
    private static readonly AccessTools.StructFieldRef<SimStep,int> StepValue=AccessTools.StructFieldRefAccess<SimStep,int>("Value");
    private static readonly Action<Transport> Shift=(Action<Transport>)AccessTools.DeclaredMethod(typeof(Transport),"moveAllProducts")
        .CreateDelegate(typeof(Action<Transport>));
    private static readonly Func<ProductProto,uint,int,MixedPile> FromSlots=(Func<ProductProto,uint,int,MixedPile>)
        AccessTools.DeclaredMethod(typeof(MixedPile),"FromSlots").CreateDelegate(typeof(Func<ProductProto,uint,int,MixedPile>));

    private readonly Func<int,int,int,int,int,IoPortData,bool,int> send;
    private readonly Dispatch dispatch;
    private readonly ProductProto[] products;
    private readonly IEntityWithSimUpdate[] rows;
    private readonly IoPortData[][] ports;
    private readonly int[] tape,ids,before;
    private GCHandle pin;
    private GCHandle refusalPin;
    private IntPtr handle;
    private SimStep now;
    private Exception? failure;
    private bool active,applying;
    private int cursor,sent;
    private long steps,sends,queries,stores,offers,shifts,exits,rewrites,hubs,previews,batches,blocked,quiet;
    internal string Report() => $"fr_steps={steps} fr_sends={sends} fr_power={queries} fr_batch={batches} fr_blocked={blocked} fr_stored={stores} fr_inputs={offers} fr_shifts={shifts} fr_pop={exits} fr_patch={rewrites} fr_hub={hubs} fr_ranges={previews} fr_quiet={quiet} fr_error={(failure==null?0:1)}";

    private static void Require(bool ok,string issue)
    {
        if(!ok) throw new NotSupportedException("Resident "+issue);
    }

    private static bool Eligible(IEntityWithSimUpdate e)
    {
        if(e is Transport b)
            return b.GetType()==typeof(Transport) && !b.IsDestroyed && b.IsEnabled && b.IsConstructed &&
                !Pending(b) && !b.IsProductsRemovalInProgress && !b.IsTooLongTransportNotificationOn &&
                (!Exit(b).ConnectedTo.HasValue || !Exit(b).ConnectedTo.Value.IsDestroyed);
        if(!(e is MiniZipper z) || z.IsDestroyed || !z.IsEnabled || !z.IsConstructed ||
            Slots(z)==null || Times(z)==null || Times(z).Length!=Slots(z).Length) return false;
        var output=Outputs(z);
        if(!output.IsEmpty)
            for(int k=0;k<output.Length;++k)
                if(output[k].ConnectedTo.ValueOrNull?.IsDestroyed!=false) return false;
        return true;
    }

    internal FluxResident(LystMutableDuringIter<IEntityWithSimUpdate> entries,ProductProto[] products,
        Func<int,int,int,int,int,IoPortData,bool,int> send,bool batchPower=false,bool agenda=false)
    {
        var core=typeof(Transport).Module.ModuleVersionId;
        var common=typeof(Ring).Module.ModuleVersionId;
        Require(core==new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") && common==new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")
             || core==new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") && common==new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19"),"version");
        this.send=send; this.products=products;
        dispatch=Callback;
        var take=new bool[entries.Count];
        int count=0,max=0;
        for(int i=0;i<entries.Count;++i)
        {
            var e=entries[i];
            if(!Eligible(e)) continue;
            take[i]=true;
            Require(!e.IsDestroyed && (uint)e.Id.Value<2097152,"invalid entity");
            max=Math.Max(max,e.Id.Value);
            ++count;
        }
        rows=new IEntityWithSimUpdate[count];
        ports=new IoPortData[count][];
        ids=new int[max+1];
        before=new int[entries.Count+1];
        int next=0;
        for(int i=0;i<entries.Count;++i)
        {
            before[i]=next;
            var e=entries[i];
            if(!take[i]) continue;
            Require(ids[e.Id.Value]==0,"duplicate ID");
            rows[next]=e; ids[e.Id.Value]=++next;
        }
        before[entries.Count]=next;
        var v=new List<int>(count*22);
        bool stock=batchPower && !(Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(ElectricityConsumer),"CanConsume"))?.Owners.Count>0);
        void Put(int n)=>v.Add(n);
        Put(201); Put(((Quantity)AccessTools.Field(typeof(IoPort),"MAX_TRANSFER_PER_TICK").GetValue(null)!).Value);
        Put(products.Length);
        for(int i=0;i<products.Length;++i)
        {
            var p=products[i];
            int category=p is MixedMemberProductProto m?m.Category.PlaceholderProduct.SlimId.Value:-1;
            Require(category<products.Length,"bad placeholder");
            Put(category);
            Put(p?.MaxQuantityPerTransportedProduct.Value??0);
        }
        void Pile(MixedPile p,int pos,bool tight=false)
        {
            int id=p.IsEmpty?0:p.Product.SlimId.Value;
            Require(p.IsEmpty || (uint)id<(uint)products.Length && ReferenceEquals(products[id],p.Product) &&
                !p.Product.IsPhantom,"unsafe product");
            Put(id); Put(p.Quantity.Value); Put(p.IsEmpty?0:p.Product.MaxQuantityPerTransportedProduct.Value);
            Put(pos); Put(tight?1:0);
            for(int j=0;j<3;++j)
            {
                if(!p.HasMembers || j>=p.Quantity.Value) { Put(-1); continue; }
                var cat=p.Product.MixedCategory.Value;
                if(!cat.TryGetMixedMemberByIndex(p.GetSlot(j),out var part) || part==null)
                    throw new NotSupportedException("Missing mixed member");
                Put(part.SlimId.Value);
            }
        }
        void Output(int row,IoPortData[] values)
        {
            ports[row]=values;
            Put(values.Length);
            foreach(var port in values)
            {
                var peer=port.ConnectedTo.ValueOrNull;
                Require(peer!=null && !peer.IsDestroyed,"disconnected route");
                int to=Lookup(peer!.Id.Value);
                Require(to<0 || ReferenceEquals(rows[to],peer),"identity");
                Put(to); Put(port.ConnectedPortToken.PortIndex);
            }
        }
        Put(count);
        int k=0;
        for(int i=0;i<entries.Count;++i)
        {
            var e=entries[i];
            if(!take[i]) continue;
            Put(e.Id.Value); Put(i); Put(e is MiniZipper?1:0); Put(e.IsEnabled?1:0);
            if(e is Transport b)
            {
                Require(b.GetType()==typeof(Transport) && !Pending(b),"unsupported belt or pending geometry");
                bool known=stock && Power(b).ValueOrNull?.GetType()==typeof(ElectricityConsumer);
                Put((b.CanReceiveProducts?1:0)|(Power(b).HasValue?2:0)|(b.IsProductsRemovalInProgress?4:0)|
                    (b.IsTooLongTransportNotificationOn?8:0)|(known?16:0)|(known && Tolerate(b)?32:0)|(agenda?64:0));
                var port=Exit(b);
                Output(k,port.ConnectedTo.HasValue?new[]{port}:Array.Empty<IoPortData>());
                var proto=b.Prototype;
                Put(proto.ProductSpacingWaypoints); Put(Stop(b)); Put(proto.MaxQuantityPerTransportedProduct.Value);
                Put(proto.AllowMixedProducts?1:0); Put(Gap(b)); Put(Packed(b)?1:0);
                var q=b.TransportedProducts;
                Put(b.ProductsIndexBase); Put(q.Count);
                for(int j=0;j<q.Count;++j)
                {
                    var p=q[j];
                    Pile(p.GetMixedPile(products[p.SlimId.Value]),p.TrajectoryIndexRelative,p.IsImmediatelyBehindNextProduct);
                }
            }
            else
            {
                var z=(MiniZipper)e;
                Put((z.IsEnabled?1:0)|(agenda?64:0));
                var output=Outputs(z);
                var targets=new IoPortData[output.Length];
                for(int j=0;j<output.Length;++j) targets[j]=output[j];
                Output(k,targets);
                var input=Inputs(z);
                Put(input.Length);
                for(int j=0;j<input.Length;++j) Put(input[j].PortIndex);
                Put(InIndex(z)); Put(OutIndex(z)); Put(Spare(z));
                Pile(Reserve(z),ReserveTime(z).Value);
                var piles=Slots(z);
                var times=Times(z);
                Require(times.Length==piles.Length,"slot length");
                Put(piles.Length);
                for(int j=0;j<piles.Length;++j) Pile(piles[j],times[j].Value);
            }
            ++k;
        }
        tape=new int[Math.Max(65536,checked(v.Count*2))];
        pin=GCHandle.Alloc(tape,GCHandleType.Pinned);
        try
        {
            handle=fr_create(v.ToArray(),v.Count,pin.AddrOfPinnedObject(),tape.Length,dispatch);
            if(handle==IntPtr.Zero) throw new NotSupportedException("Resident initialization "+Marshal.PtrToStringAnsi(fr_error()));
        }
        catch { Dispose(); throw; }
    }
    // register receives source port and a stable token in this graph. A
    // token contains a proved rejection for one SlimId+1, or zero. Only
    // the driver thread may publish proofs or invalidate them.
    internal int[] Refusals(Action<int[],IoPortData,int> register)
    {
        Require(handle!=IntPtr.Zero && !active && steps==0 && !refusalPin.IsAllocated,"refusal lifecycle");
        int stride=1;
        foreach(var output in ports) stride=Math.Max(stride,output.Length);
        var values=new int[checked(Math.Max(1,ports.Length*stride))];
        for(int row=0;row<ports.Length;++row)
        {
            var output=ports[row];
            for(int j=0;j<output.Length;++j)
                if(Lookup(output[j].ConnectedTo.Value.Id.Value)<0)
                    register(values,output[j],row*stride+j);
        }
        refusalPin=GCHandle.Alloc(values,GCHandleType.Pinned);
        if(fr_refusals(handle,refusalPin.AddrOfPinnedObject(),stride)!=1)
        {
            refusalPin.Free();
            throw new NotSupportedException("Resident refusal map");
        }
        return values;
    }
    public void Dispose()
    {
        if(handle!=IntPtr.Zero) { fr_free(handle); handle=IntPtr.Zero; }
        if(refusalPin.IsAllocated) refusalPin.Free();
        if(pin.IsAllocated) pin.Free();
        active=false;
        GC.KeepAlive(dispatch);
    }
    private int Lookup(int id)=>(uint)id<(uint)ids.Length?ids[id]-1:-1;
    public bool Owns(int entityId)=>handle!=IntPtr.Zero && !applying && Lookup(entityId)>=0;
    public bool CouldReceive(int receiverId,int port)
    {
        Require(Owns(receiverId),"unowned gate");
        int n=fr_gate(handle,Lookup(receiverId),port);
        Require(n>=0,"invalid gate");
        return n!=0;
    }
    public int Receive(int receiverId,int port,int productId,int offered,int productLimit,int placeholderId=-1,int placeholderLimit=0)
    {
        Require(Owns(receiverId),"unowned receipt");
        ++offers;
        int n=fr_receive(handle,Lookup(receiverId),port,productId,offered,productLimit,placeholderId,placeholderLimit,out int accepted);
        Apply(n);
        return accepted;
    }
    internal void Begin(int step)
    {
        Require(!active && failure==null && fr_begin(handle,step)==1,"begin");
        StepValue(ref now)=step;
        ++steps;
        active=true;
        cursor=-1;
        sent=0;
    }
    internal void Advance(int exclusiveRosterOrder)
    {
        Require(active && exclusiveRosterOrder>=cursor,"cursor");
        if(cursor==exclusiveRosterOrder) return;
        cursor=exclusiveRosterOrder;
        int target=exclusiveRosterOrder>=before.Length?rows.Length:before[exclusiveRosterOrder];
        if(target==sent) return;
        sent=target;
        ++previews;
        bool sample=PulseSurvey.Active;
        long start=sample?System.Diagnostics.Stopwatch.GetTimestamp():0;
        int count=fr_advance(handle,exclusiveRosterOrder);
        if(sample)
        {
            long end=System.Diagnostics.Stopwatch.GetTimestamp();
            FluxCommit.IncludingCallbacks+=end-start;
            start=end;
        }
        if(failure!=null) throw new InvalidOperationException("Resident callback",failure);
        if(count<0) throw new InvalidOperationException("Resident dispatch "+Marshal.PtrToStringAnsi(fr_error()));
        Apply(count);
        if(sample) FluxCommit.CommitTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-start;
    }
    internal void Finish()
    {
        Advance(int.MaxValue);
        active=false;
    }
    private int Callback(int words,int sender,int port,int product,int amount,int checkGate)
    {
        try
        {
            bool sample=PulseSurvey.Active;
            long start=sample?System.Diagnostics.Stopwatch.GetTimestamp():0;
            Apply(words);
            long post=sample?System.Diagnostics.Stopwatch.GetTimestamp():0;
            if(sample) FluxCommit.NestedCommit+=post-start;
            if(port<0)
            {
                ++queries;
                var b=(Transport)rows[sender];
                Low(b)=!Power(b).Value.CanConsume(Tolerate(b));
                return !Low(b) || Tolerate(b)?1:0;
            }
            ++sends;
            var source=ports[sender][port];
            int accepted=send(rows[sender].Id.Value,source.ConnectedTo.Value.Id.Value,
                source.ConnectedPortToken.PortIndex,product,amount,source,checkGate!=0);
            if(sample) FluxCommit.SendTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-post;
            Require((uint)accepted<=(uint)amount,"bad receiver response");
            return accepted;
        }
        catch(Exception e) { failure=e; return -1; }
    }
    private MixedPile ReadPile(ref int k)
    {
        int amount=tape[k++],product=tape[k++];
        int index=k;
        k+=3;
        if(amount==0) return MixedPile.None;
        var proto=products[product];
        if(tape[index]<0) return MixedPile.FromPlain(proto,new Quantity(amount));
        uint members=0;
        for(int j=0;j<amount;++j)
            members|=(uint)Member((MixedMemberProductProto)products[tape[index+j]])<<(8*j);
        return FromSlots(proto,members,amount);
    }
    private void Prepare(Transport b)
    {
        if(b.RecentlyExitedProduct.HasValue &&
            now.Value>=b.RecentlyExitedProduct.Value.ExitStep.Value+b.Trajectory.ExitAnimationStepsCount)
            Recent(b)=null;
        Moving(b)=false;
    }
    private void Stationary(int code)
    {
        var b=(Transport)rows[code>>3];
        if(FluxCommit.Enabled)
        {
            CommitRest(b,code&7);
            ++quiet;
            return;
        }
        Prepare(b);
        ++quiet;
        switch(code&7)
        {
            case 1: break; // empty or no power consumer
            case 2:
                ++batches;
                Low(b)=!Power(b).Value.CanConsume(true);
                break;
            case 3:
                ++blocked;
                Low(b)=!Power(b).Value.CanConsume(false);
                if(Low(b)) { Count(b).ReportCategoryD(); return; }
                break;
            default: throw new InvalidOperationException("Resident unknown stationary command");
        }
        Count(b).ReportCategoryB();
    }
    private void Apply(int words)
    {
        if(words==0) return;
        Require((uint)words<=(uint)tape.Length,"invalid tape");
        int k=0;
        while(k<words)
        {
            int op=tape[k++];
            if(op<0) { Stationary(-op); continue; }
            int i=tape[k++];
            if(op==1)
            {
                var receiver=(IEntityWithPorts)rows[i];
                var port=tape[k++]; var product=products[tape[k++]];
                int amount=tape[k++],expected=tape[k++];
                int sender=tape[k++],slot=tape[k++];
                applying=true;
                try
                {
                    var token=default(IoPortToken);
                    PortIndex(ref token)=checked((byte)port);
                    var pq=product.WithQuantity(new Quantity(amount));
                    int result=sender>=0?ports[sender][slot].SendAsMuchAs(pq).Value:
                        receiver.ReceiveAsMuchAsFromPort(pq,token).Value;
                    if(amount-result!=expected) throw new InvalidOperationException($"Resident receipt {rows[i].Id.Value} got {amount-result} expected {expected}");
                }
                finally { applying=false; }
                ++stores;
                continue;
            }
            if(op==10)
            {
                var z=(MiniZipper)rows[i];
                InIndex(z)=tape[k++]; OutIndex(z)=tape[k++];
                Total(z)=new Quantity(tape[k++]);
                int retry=tape[k++];
                if(retry>=0)
                {
                    Times(z)[retry]=ReserveTime(z);
                    Spare(z)=-1;
                    Reserve(z)=MixedPile.None;
                }
                var slots=Slots(z);
                for(int j=0;j<slots.Length;++j) slots[j]=ReadPile(ref k);
                ++hubs;
                continue;
            }
            var b=(Transport)rows[i];
            switch(op)
            {
                case 2: rows[i].SimUpdate(); break; // version-specific paused bookkeeping
                case 3: Prepare(b); break;
                case 4: Count(b).ReportCategoryD(); break;
                case 5: Count(b).ReportCategoryB(); break;
                case 6:
                {
                    var old=((Ring)b.TransportedProducts).Dequeue();
                    if(b.Trajectory.ExitAnimationStepsCount>0 && !(Exit(b).ConnectedTo.ValueOrNull is Transport))
                        Recent(b)=new ExitedTransportProduct(old,now);
                    ++Version(b); --Gap(b);
                    ++exits;
                    break;
                }
                case 7:
                {
                    Origin(b)=tape[k++]; Gap(b)=tape[k++]; Packed(b)=tape[k++]!=0;
                    int n=tape[k++];
                    var q=(Ring)b.TransportedProducts;
                    Require(q.Count==n,"queue length");
                    for(int j=0;j<n;++j)
                    {
                        ref var p=ref q.GetRefAt(j);
                        p.TrajectoryIndexRelative=checked((short)tape[k++]);
                        p.IsImmediatelyBehindNextProduct=tape[k++]!=0;
                        var pile=ReadPile(ref k);
                        if(pile.HasMembers) p.SetFromPile(pile);
                        else p.Quantity=pile.Quantity;
                    }
                    ++rewrites;
                    break;
                }
                case 8: Shift(b); ++shifts; break;
                case 9:
                    ++Moved(b); Moving(b)=true;
                    if(!Low(b)) Power(b).ValueOrNull?.TryConsume(false);
                    Count(b).ReportCategoryA();
                    break;
                case 11:
                    ++batches;
                    Low(b)=!Power(b).Value.CanConsume(true);
                    break;
                case 12:
                    ++blocked;
                    Low(b)=!Power(b).Value.CanConsume(false);
                    if(Low(b)) Count(b).ReportCategoryD();
                    else Count(b).ReportCategoryB();
                    break;
                default: throw new InvalidOperationException("Resident unknown command");
            }
        }
        Require(k==words,"tape length");
    }
    private static readonly AccessTools.StructFieldRef<IoPortToken,byte> PortIndex=
        AccessTools.StructFieldRefAccess<IoPortToken,byte>("PortIndex");
}
