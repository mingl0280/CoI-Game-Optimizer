using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities;
using Mafi.Core.Factory;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Ports=Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.Core.Ports.Io.IoPortData>;
using Roster=Mafi.Collections.LystMutableDuringIter<Mafi.Core.Entities.IEntityWithSimUpdate>;
using Ring=Mafi.Collections.Queueue<Mafi.Core.Factory.Transports.TransportedProductMutable>;

namespace CoISimProfiler;

// Only ownership, waiting proofs and graph links are mirrored. Each
// queue or pile has exactly one owner, the live game object itself.
// A callback, charge notification or UI read sees all prior writes.
internal sealed partial class FluxInline : IResidentLane,IDisposable
{
    private static AccessTools.FieldRef<T,V> Field<T,V>(string n) where T:class=>AccessTools.FieldRefAccess<T,V>(n);
    private static readonly AccessTools.FieldRef<Transport,IoPortData> Exit=Field<Transport,IoPortData>("m_endOutputPortFast");
    private static readonly AccessTools.FieldRef<Transport,int> Stop=Field<Transport,int>("m_endStopIndex");
    private static readonly AccessTools.FieldRef<Transport,int> Gap=Field<Transport,int>("m_firstMovableProduct");
    private static readonly AccessTools.FieldRef<Transport,int> Origin=Field<Transport,int>("<ProductsIndexBase>k__BackingField");
    private static readonly AccessTools.FieldRef<Transport,int> Moved=Field<Transport,int>("<MovedStepsTotal>k__BackingField");
    private static readonly AccessTools.FieldRef<Transport,int> Version=Field<Transport,int>("<ProductsStateVersion>k__BackingField");
    private static readonly AccessTools.FieldRef<Transport,bool> Moving=Field<Transport,bool>("<IsMoving>k__BackingField");
    private static readonly AccessTools.FieldRef<Transport,bool> Packed=Field<Transport,bool>("m_allProductsAreImmediatelyBehindFirstProduct");
    private static readonly AccessTools.FieldRef<Transport,bool> Pending=Field<Transport,bool>("m_pendingEndsRefresh");
    private static readonly AccessTools.FieldRef<Transport,bool> Low=Field<Transport,bool>("m_powerLow");
    private static readonly AccessTools.FieldRef<Transport,bool> Tolerate=Field<Transport,bool>("m_canWorkOnLowPower");
    private static readonly AccessTools.FieldRef<Transport,Option<IElectricityConsumer>> Power=Field<Transport,Option<IElectricityConsumer>>("m_electricityConsumer");
    private static readonly AccessTools.FieldRef<Transport,ExitedTransportProduct?> Recent=Field<Transport,ExitedTransportProduct?>("m_recentlyExitedProduct");
    private static readonly AccessTools.FieldRef<Transport,ProductivityCounter> Count=Field<Transport,ProductivityCounter>("m_productivityCounter");
    private static readonly AccessTools.FieldRef<MiniZipper,Ports> Inputs=Field<MiniZipper,Ports>("m_connectedInputPortsCache");
    private static readonly AccessTools.FieldRef<MiniZipper,Ports> Outputs=Field<MiniZipper,Ports>("m_connectedOutputPortsCache");
    private static readonly AccessTools.FieldRef<MiniZipper,int> LastIn=Field<MiniZipper,int>("m_lastUsedInputPortIndex");
    private static readonly AccessTools.FieldRef<MiniZipper,int> LastOut=Field<MiniZipper,int>("m_lastUsedOutputPortIndex");
    private static readonly AccessTools.FieldRef<MiniZipper,int> Spare=Field<MiniZipper,int>("m_reservePortIndex");
    private static readonly AccessTools.FieldRef<MiniZipper,SimStep> ReserveTime=Field<MiniZipper,SimStep>("m_reserveStep");
    private static readonly AccessTools.FieldRef<MiniZipper,MixedPile> Reserve=Field<MiniZipper,MixedPile>("m_reservePile");
    private static readonly AccessTools.FieldRef<MiniZipper,MixedPile[]> Slots=Field<MiniZipper,MixedPile[]>("m_inputBuffer");
    private static readonly AccessTools.FieldRef<MiniZipper,SimStep[]> Times=Field<MiniZipper,SimStep[]>("m_inputBufferSteps");
    private static readonly AccessTools.FieldRef<MiniZipper,Quantity> Total=Field<MiniZipper,Quantity>("m_quantityInInputBuffer");
    private static readonly AccessTools.StructFieldRef<SimStep,int> StepValue=AccessTools.StructFieldRefAccess<SimStep,int>("Value");
    private static readonly AccessTools.StructFieldRef<IoPortToken,byte> Index=AccessTools.StructFieldRefAccess<IoPortToken,byte>("PortIndex");
    private static readonly Action<Transport> Shift=(Action<Transport>)AccessTools.DeclaredMethod(typeof(Transport),"moveAllProducts")
        .CreateDelegate(typeof(Action<Transport>));
    private static readonly Func<Transport,bool> StockMove=(Func<Transport,bool>)AccessTools.DeclaredMethod(typeof(Transport),"tryMoveProducts")
        .CreateDelegate(typeof(Func<Transport,bool>));
    private static readonly Func<Transport,ProductProto,Quantity,byte,Quantity> StoreBelt=
        (Func<Transport,ProductProto,Quantity,byte,Quantity>)AccessTools.DeclaredMethod(typeof(Transport),"receiveFromPort")
            .CreateDelegate(typeof(Func<Transport,ProductProto,Quantity,byte,Quantity>));
    // FGWYStorageMOD can replace the limit after mod initialization and
    // again from its inspector. Read the same field as IoPortData on send.
    private static int Transfer=>IoPort.MAX_TRANSFER_PER_TICK.Value;
    private static readonly Dictionary<string,string> fields=new Dictionary<string,string>
    {
        [nameof(Origin)]="<ProductsIndexBase>k__BackingField",[nameof(Moved)]="<MovedStepsTotal>k__BackingField",
        [nameof(Moving)]="<IsMoving>k__BackingField",[nameof(Power)]="m_electricityConsumer",[nameof(Low)]="m_powerLow",
        [nameof(Tolerate)]="m_canWorkOnLowPower",[nameof(Recent)]="m_recentlyExitedProduct",[nameof(Count)]="m_productivityCounter",
        [nameof(Version)]="<ProductsStateVersion>k__BackingField",[nameof(Gap)]="m_firstMovableProduct",
        [nameof(Packed)]="m_allProductsAreImmediatelyBehindFirstProduct",[nameof(Total)]="m_quantityInInputBuffer",
        [nameof(LastIn)]="m_lastUsedInputPortIndex",[nameof(LastOut)]="m_lastUsedOutputPortIndex",
        [nameof(Spare)]="m_reservePortIndex",[nameof(Reserve)]="m_reservePile",[nameof(ReserveTime)]="m_reserveStep",
        [nameof(Slots)]="m_inputBuffer",[nameof(Times)]="m_inputBufferSteps"
    };
    internal static void Install(Harmony h)
    {
        foreach(string name in new[]{nameof(Dispatch),nameof(Belt),nameof(Contact),nameof(CloseGaps),
            nameof(AdvanceFront),nameof(Hub),nameof(Drain),nameof(Open),nameof(Stable),nameof(ReceivePlain)})
        {
            var method=AccessTools.DeclaredMethod(typeof(FluxInline),name);
            if(method==null || Harmony.GetPatchInfo(method)?.Owners.Count>0)
                throw new NotSupportedException("Inline patch "+name);
            h.Patch(method,transpiler:new HarmonyMethod(typeof(FluxInline),nameof(Bind)));
        }
    }
    private static IEnumerable<CodeInstruction> Bind(IEnumerable<CodeInstruction> instructions)
    {
        var stack=new Stack<FieldInfo>();
        int n=0;
        foreach(var op in instructions)
        {
            if(op.opcode==OpCodes.Ldsfld && op.operand is FieldInfo f && f.DeclaringType==typeof(FluxInline) &&
               fields.ContainsKey(f.Name))
            {
                stack.Push(f);
                op.opcode=OpCodes.Nop; op.operand=null;
            }
            else if(op.opcode==OpCodes.Callvirt && op.operand is MethodInfo m && m.Name=="Invoke" && m.ReturnType.IsByRef)
            {
                var owner=stack.Pop();
                var data=AccessTools.Field(m.GetParameters()[0].ParameterType,fields[owner.Name]);
                if(owner.FieldType!=m.DeclaringType || data==null || data.IsStatic || data.FieldType.MakeByRefType()!=m.ReturnType)
                    throw new NotSupportedException("Inline field "+owner.Name);
                op.opcode=OpCodes.Ldflda; op.operand=data;
                ++n;
            }
            yield return op;
        }
        if(n==0 || stack.Count!=0) throw new NotSupportedException("Inline binding");
    }

    // modes: 0 dynamic, 1 plain rest, 2 charged rest, 4 idle hub,
    // 5/6 resting belts and 7 hubs with live storage/lift checks,
    // plus a product+1 in high bits for a machine-dependent proof.
    // Negative words encode revocable free translations.
    private struct Node
    {
        internal int Start,Past,Id,FirstIn,PastIn;
        internal int Stop,Spacing,Limit,Kind;
    }
    private struct Edge
    {
        internal int To,Peer,Port,Proof;
        internal IoPortData Data;
        internal IEntityWithPortsEarlyExit? Gate;
    }
    private readonly int[] before,ids,modes,first,prior,from,inputs,proof;
    private readonly Transport?[] belts;
    private readonly MiniZipper?[] hubs;
    private readonly Ring?[] queues;
    private readonly Node[] nodes;
    private readonly Edge[] exits;
    private readonly Func<int,int,int,int,int,IoPortData,bool,int> send;
    private readonly ProductProto[] db;
    private readonly bool rest,hubRest,motion,direct;
    private bool active,disposed,linked,cancelled;
    private int cursor,sent,capturing=-1;
    private int running=-1;
    private readonly Roster liveList;
    private int liveSize,liveLimit;
    // The mutable list can remove a row and append a replacement inside
    // one callback. Count then looks unchanged, but the active enumerator
    // loses one position for each removal and never includes additions.
    private static readonly Func<Roster,int> LimitOf=CompileLimit();
    private static Func<Roster,int> CompileLimit()
    {
        var field=AccessTools.Field(typeof(Roster),"m_activeEnumerator");
        var value=AccessTools.Field(field.FieldType,"Value");
        var end=AccessTools.Field(value.FieldType,"m_maxIndex");
        if(value.FieldType.IsValueType || end.FieldType!=typeof(int))
            throw new NotSupportedException("Unexpected transport iterator");
        var dm=new DynamicMethod("CSL_TransportLimit",typeof(int),new[]{typeof(Roster)},typeof(FluxInline),true);
        var il=dm.GetILGenerator();
        var present=il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda,field);
        il.Emit(OpCodes.Ldfld,value);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brtrue_S,present);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldc_I4_M1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(present);
        il.Emit(OpCodes.Ldfld,end);
        il.Emit(OpCodes.Ret);
        return (Func<Roster,int>)dm.CreateDelegate(typeof(Func<Roster,int>));
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CheckRoster()
    {
        if(liveSize!=liveList.Count || liveLimit!=LimitOf(liveList)) Flux.Resident.Barrier();
    }
    private bool InList(IEntityWithSimUpdate actor)
    {
        for(int k=0;k<liveList.Count;++k)
            if(ReferenceEquals(liveList[k],actor)) return true;
        return false;
    }
    private int faults=0;
    private SimStep now;
    private long passes,advances,quiet,idle,glides,charge,custom,lowPower,receipts,incoming,outgoing,machine,early,pop,
        compact,sleepT,sleepZ,rotations,shifts,invalidations,activeT,activeZ,directIn,directOut,liveDoors;
    private static bool Eligible(IEntityWithSimUpdate item)
    {
        if(item is Transport b)
            return b.GetType()==typeof(Transport) && !b.IsDestroyed && b.IsEnabled && b.IsConstructed &&
                // A nonstock CanConsume can replace the source endpoint
                // without invoking the normal topology edit methods.
                (!(Power(b).ValueOrNull is IElectricityConsumer client) || client.GetType()==typeof(ElectricityConsumer)) &&
                !Pending(b) && !b.IsProductsRemovalInProgress && !b.IsTooLongTransportNotificationOn &&
                (!Exit(b).ConnectedTo.HasValue || !Exit(b).ConnectedTo.Value.IsDestroyed);
        if(!(item is MiniZipper z) || z.GetType()!=typeof(MiniZipper) || z.IsDestroyed || !z.IsEnabled ||
           !z.IsConstructed || Slots(z)==null || Times(z)==null || Slots(z).Length!=Times(z).Length) return false;
        var ports=Outputs(z);
        for(int k=0;k<ports.Length;++k) if(ports[k].ConnectedTo.ValueOrNull?.IsDestroyed!=false) return false;
        return true;
    }
    private static bool PureGate(Type t)
    {
        var m=AccessTools.DeclaredMethod(t,"Mafi.Core.Ports.IEntityWithPortsEarlyExit.CouldReceiveFromPortEarlyExit");
        return m!=null && !(Harmony.GetPatchInfo(m)?.Owners.Count>0);
    }
    internal FluxInline(Roster entries,ProductProto[] products,Func<int,int,int,int,int,IoPortData,bool,int> send,
        bool batchPower=true,bool agenda=true,bool devices=true,bool lifts=false,bool liftGates=false,
        bool rest=true,bool hubRest=true,bool gates=true,bool motion=true)
    {
        if(typeof(Transport).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Ring).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))
            throw new NotSupportedException("Inline version");
        this.send=send;
        liveList=entries;
        this.rest=agenda && rest;
        this.hubRest=agenda && hubRest;
        this.motion=motion;
        direct=devices && Transfer>0 && !(Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(Transport),"receiveFromPort"))?.Owners.Count>0)
            && !(Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(IoPortData),"SendAsMuchAs",new[]{typeof(ProductQuantity)}))?.Owners.Count>0)
            ;
        db=products;
        int n=0,last=0,links=0,pins=0;
        before=new int[entries.Count+1];
        for(int i=0;i<entries.Count;++i)
        {
            var e=entries[i];
            if(Eligible(e))
            {
                int id=e.Id.Value;
                if((uint)id>=2097152) throw new NotSupportedException("Inline id");
                last=Math.Max(last,id);
                if(e is MiniZipper z) { links+=Outputs(z).Length; pins+=Inputs(z).Length; }
                else if(Exit((Transport)e).ConnectedTo.HasValue) ++links;
                ++n;
            }
            before[i+1]=n;
        }
        nodes=new Node[n];
        exits=new Edge[links];
        inputs=new int[pins];
        ids=new int[last+1];
        first=new int[n];
        modes=new int[n];
        prior=new int[links];
        from=new int[links];
        proof=new int[n+links];
        belts=new Transport?[n];
        hubs=new MiniZipper?[n];
        queues=new Ring?[n];
        bool stock=batchPower && !(Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(ElectricityConsumer),"CanConsume"))?.Owners.Count>0);
        int slot=0,p=0;
        for(int i=0;i<entries.Count;++i)
        {
            int k=before[i];
            if(k==before[i+1]) continue;
            var e=entries[i];
            int id=e.Id.Value;
            if(ids[id]!=0) throw new NotSupportedException("Inline duplicate");
            ids[id]=k+1;
            ref var row=ref nodes[k];
            row.Id=id;
            row.Start=slot;
            if(e is Transport b)
            {
                belts[k]=b;
                queues[k]=(Ring)b.TransportedProducts;
                row.Kind=!Power(b).HasValue?1:
                    stock && Tolerate(b) && Power(b).Value.GetType()==typeof(ElectricityConsumer)?2:0;
                row.Stop=Stop(b);
                row.Spacing=b.Prototype.ProductSpacingWaypoints;
                row.Limit=b.Prototype.MaxQuantityPerTransportedProduct.Value;
                if(row.Spacing<=0 || row.Stop>65536 || row.Stop < -65536) throw new NotSupportedException("Inline geometry");
                if(Exit(b).ConnectedTo.HasValue) exits[slot++].Data=Exit(b);
            }
            else
            {
                var z=hubs[k]=(MiniZipper)e;
                row.FirstIn=p;
                var source=Inputs(z);
                for(int j=0;j<source.Length;++j)
                {
                    int port=source[j].PortIndex;
                    if((uint)port>=(uint)Slots(z).Length) throw new NotSupportedException("Inline hub input");
                    inputs[p++]=port;
                }
                row.PastIn=p;
                var target=Outputs(z);
                for(int j=0;j<target.Length;++j) exits[slot++].Data=target[j];
            }
            row.Past=slot;
        }
        bool lift=gates && PureGate(typeof(Lift));
        bool store=gates && PureGate(typeof(StorageBase));
        for(int k=0;k<n;++k)
        for(int j=nodes[k].Start;j<nodes[k].Past;++j)
        {
            ref var edge=ref exits[j];
            var peer=edge.Data.ConnectedTo.Value;
            edge.Peer=peer.Id.Value;
            edge.Port=edge.Data.ConnectedPortToken.PortIndex;
            int dest=edge.To=Find(edge.Peer);
            if(dest<0)
            {
                edge.Proof=belts[k]!=null?k:n+j;
                if((lift && peer.GetType()==typeof(Lift)) || (store && peer.GetType()==typeof(Storage)))
                    edge.Gate=peer as IEntityWithPortsEarlyExit;
                continue;
            }
            if(dest==k || !ReferenceEquals(peer,(object?)belts[dest]??hubs[dest]) ||
               hubs[dest] is MiniZipper hub && edge.Port>=Slots(hub).Length)
                throw new NotSupportedException("Inline changed target");
            from[j]=k;
            prior[j]=first[dest];
            first[dest]=j+1;
        }
    }
    private int Find(int id)=>(uint)id<(uint)ids.Length?ids[id]-1:-1;
    internal int[] Refusals(Action<int[],IoPortData,int> register)
    {
        if(linked || disposed || passes!=0) throw new InvalidOperationException("Inline links");
        linked=true;
        for(int j=0;j<exits.Length;++j) if(exits[j].To<0) register(proof,exits[j].Data,exits[j].Proof);
        return proof;
    }
    public bool Owns(int id)=>!disposed && id!=capturing && Find(id)>=0;
    public bool CouldReceive(int id,int port)=>Open(Find(id),port);
    public int Receive(int id,int port,int productId,int offered,int limit,int category,int cap)
    {
        int i=Find(id);
        ++incoming;
        var product=db[productId];
        if(direct && category<0 && Plain(product))
        {
            // ResidentPorts has already run the transport admission checks
            // and invalid-product guards. The original sender still owns
            // its quantity clamp and radiation notifications.
            ++directIn;
            return ReceivePlain(i,port,product,offered);
        }
        var target=(IEntityWithPorts?)belts[i]??hubs[i]!;
        var token=default(IoPortToken);
        Index(ref token)=checked((byte)port);
        int prev=capturing;
        int stored;
        capturing=id;
        try { stored=offered-target.ReceiveAsMuchAsFromPort(db[productId].WithQuantity(new Quantity(offered)),token).Value; }
        finally { capturing=prev; }
        if(stored>0) Wake(i);
        return stored;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Plain(ProductProto product)=>!(product is MixedMemberProductProto) &&
        !product.IsPhantom && !product.MixedCategory.HasValue && !product.IsRadioactive;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ReceivePlain(int i,int port,ProductProto product,int amount)
    {
        var b=belts[i];
        if(b!=null)
        {
            int stored=amount-StoreBelt(b,product,new Quantity(amount),0).Value;
            if(stored>0) Wake(i);
            return stored;
        }
        var z=hubs[i]!;
        ref var entry=ref Slots(z)[port];
        bool empty=entry.IsEmpty;
        // A plain packet never stacks. A same-step reserve for the
        // current port takes priority even over an empty primary slot.
        if((!empty && Times(z)[port].Value==now.Value) ||
           (Spare(z)==port && ReserveTime(z).Value==now.Value) ||
           (!empty && !Reserve(z).IsEmpty)) return 0;
        var pile=MixedPile.FromPlain(product,new Quantity(amount));
        if(empty)
        {
            entry=pile;
            Times(z)[port]=now;
        }
        else
        {
            Reserve(z)=pile;
            ReserveTime(z)=now;
            Spare(z)=port;
        }
        Total(z)+=pile.Quantity;
        Wake(i);
        return pile.Quantity.Value;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Wake(int i)
    {
        if(latched!=null) latched[i]=0;
        modes[i]=0;
        if(pendingGroups) touched![i>>6]|=1UL<<i;
        for(int t=first[i];t!=0;t=prior[t-1])
        {
            int row=from[t-1];
            if(latched!=null) latched[row]=0;
            modes[row]=0;
            if(pendingGroups) touched![row>>6]|=1UL<<row;
        }
        ++invalidations;
    }
    private bool Open(int i,int port)
    {
        var q=queues[i];
        if(q!=null)
        {
            int n=q.Count;
            if(n==0) return true;
            ref var tail=ref q.GetRefAt(n-1);
            return tail.TrajectoryIndexRelative+Origin(belts[i]!)>=nodes[i].Spacing ||
                tail.Quantity.Value<nodes[i].Limit;
        }
        var z=hubs[i]!;
        ref var slot=ref Slots(z)[port];
        if(slot.IsEmpty) return true;
        if(Times(z)[port].Value==now.Value) return slot.CanStackMore;
        ref var spare=ref Reserve(z);
        return spare.IsEmpty || Spare(z)==port && ReserveTime(z).Value==now.Value && spare.CanStackMore;
    }
    // A hub without reserve can open at the tick boundary. Its gate
    // cannot be used as a multi-tick proof until reserve is occupied.
    private bool Stable(int target)=>belts[target]!=null || !Reserve(hubs[target]!).IsEmpty;

    internal void Begin(int step)
    {
        if(active || disposed || cancelled || passes!=0 && (long)step-now.Value!=1) throw new InvalidOperationException("Inline step");
        StepValue(ref now)=step;
        ++passes;
        cursor=-1;
        sent=0;
        active=true;
        liveSize=liveList.Count;
        liveLimit=LimitOf(liveList);
        if((Groups.Mode&Groups.Compact)!=0) BeginGroups();
    }
    internal void Advance(int order)
    {
        if(!active || order<cursor) throw new InvalidOperationException("Inline cursor");
        cursor=order;
        int end=order>=before.Length?nodes.Length:before[order];
        int start=sent;
        if(end==start) return;
        Turn.Vault.BeforeManaged(this);
        sent=end;
        ++advances;
        if(!cancelled)
        {
            try
            {
                if(groupsActive) GroupCore(start,end); else
                Dispatch(start,end);
            }
            catch(Exception error)
            {
                if(running<start || running>=end) throw;
                ++faults;
                cancelled=true;
                Flux.InlineFault((IEntityWithSimUpdate?)belts[running]??hubs[running]!,error);
            }
            if(!cancelled) return;
            start=running+1;
        }
        // The host has already moved its mutable cursor past this span.
        // Finish only the unvisited suffix, without replaying any effects.
        for(int i=start;i<end;++i)
        {
            var obj=(IEntityWithSimUpdate?)belts[i]??hubs[i]!;
            if(obj.IsDestroyed || !InList(obj)) continue;
            try { obj.SimUpdate(); }
            catch(Exception error) { ++faults; Flux.InlineFault(obj,error); }
        }
    }
    internal void Invalidate() { cancelled=true; EndGroups(); }
    internal void Finish()
    {
        try { Advance(int.MaxValue); active=false; }
        finally { EndGroups(); }
    }
    public void Dispose() { EndGroups(); active=false; disposed=true; }
    internal bool TryLift(Lift l)=>false;
    internal string Report()=>
        $"fr_steps={passes} fr_sends={outgoing} fr_power={custom} fr_batch={charge} fr_blocked={lowPower} fr_stored={receipts} fr_inputs={incoming} fr_shifts={shifts} fr_pop={pop} fr_patch={compact} fr_hub={rotations} fr_ranges={advances} fr_quiet={quiet} fr_error={faults} "+
        $"il_static={sleepT} il_still={sleepZ} il_moving={glides} il_idle={idle} il_wake={invalidations} il_belts={activeT} il_hubs={activeZ} il_gate={early} il_proof={machine} il_input={directIn} il_internal={directOut} il_recheck={liveDoors}";

    private bool Still(int i,int key)
    {
        ref var node=ref nodes[i];
        for(int j=node.Start;j<node.Past;++j)
        {
            ref var edge=ref exits[j];
            if(edge.To>=0) continue;
            if(edge.Gate!=null)
            {
                ++liveDoors;
                if(edge.Gate.CouldReceiveFromPortEarlyExit(edge.Data.ConnectedPortToken)) return false;
                ++early;
            }
            else if(key==0 || proof[edge.Proof]!=key
                || (doors!=null && !StillFull(j,key))
                ) return false;
        }
        return true;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Dispatch(int start,int end)
    {
        var states=modes;
        var lines=belts;
        int done=0,skipped=0,free=0,powered=0;
        for(int i=start;i<end;++i)
        {
            if(cancelled) break;
            running=i;
            int mode=states[i];
            if(mode==4) { ++skipped; continue; }
            if(mode==5 || mode==6)
            {
                ref var edge=ref exits[nodes[i].Start];
                ++liveDoors;
                if(edge.Gate!.CouldReceiveFromPortEarlyExit(edge.Data.ConnectedPortToken))
                {
                    states[i]=0;
                    Belt(i,lines[i]!,true);
                    continue;
                }
                ++early;
                mode&=3;
            }
            if(mode==1)
            {
                if(!PostMonth(i,false))
                Count(lines[i]!).ReportCategoryB();
                ++done;
                continue;
            }
            if(mode>=7)
            {
                int key=mode>>3;
                if((mode&7)==4 || (mode&7)==7)
                {
                    if(Still(i,key)) { ++skipped; continue; }
                }
                else if(proof[i]==key
                    && (doors==null || StillFull(nodes[i].Start,key))
                    )
                {
                    var b=lines[i]!;
                    if((mode&7)==2)
                    {
                        Low(b)=!Power(b).Value.CanConsume(true);
                        ++powered;
                    }
                    if(!PostMonth(i,false))
                    Count(b).ReportCategoryB();
                    ++done;
                    continue;
                }
                states[i]=mode=0;
            }
            if(mode==2)
            {
                var b=lines[i]!;
                Low(b)=!Power(b).Value.CanConsume(true);
                if(!PostMonth(i,false))
                Count(b).ReportCategoryB();
                ++done;
                ++powered;
                continue;
            }
            if(mode<0)
            {
                var b=lines[i]!;
                bool power=((-mode)&7)==2;
                states[i]=mode> -16?0:mode+8;
                if(power)
                {
                    Moving(b)=false;
                    Low(b)=!Power(b).Value.CanConsume(true);
                    ++powered;
                }
                ++Origin(b);
                ++Moved(b);
                Moving(b)=true;
                if(power && !Low(b)) Power(b).Value.TryConsume(false);
                if(!PostMonth(i,true))
                Count(b).ReportCategoryA();
                ++free;
                continue;
            }
            var line=lines[i];
            if(line==null) Hub(i,hubs[i]!);
            else Belt(i,line,false);
        }
        quiet+=done;
        idle+=skipped;
        charge+=powered;
        shifts+=free;
        glides+=free;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Belt(int i,Transport b,bool gatePassed)
    {
        ++activeT;
        ref var recent=ref Recent(b);
        if(recent.HasValue && now.Value>=recent.Value.ExitStep.Value+b.Trajectory.ExitAnimationStepsCount)
            recent=null;
        Moving(b)=false;
        var q=queues[i]!;
        if(q.Count==0)
        {
            if(rest && !recent.HasValue) { modes[i]=1; ++sleepT; }
            Count(b).ReportCategoryB();
            return;
        }
        ref var node=ref nodes[i];
        if(node.Kind!=1)
        {
            if(node.Kind==2) ++charge; else ++custom;
            bool tolerate=Tolerate(b);
            Low(b)=!Power(b).Value.CanConsume(tolerate);
            if(Low(b) && !tolerate)
            {
                ++lowPower;
                Count(b).ReportCategoryD();
                return;
            }
        }
        if(cancelled)
        {
            if(!StockMove(b)) { Count(b).ReportCategoryB(); return; }
        }
        else if(Origin(b)+q.GetRefFirst().TrajectoryIndexRelative<node.Stop)
            AdvanceFront(i,b,q,true);
        else if(!Contact(i,b,q,gatePassed))
        {
            Count(b).ReportCategoryB();
            return;
        }
        ++Moved(b);
        Moving(b)=true;
        if(!Low(b)) Power(b).ValueOrNull?.TryConsume(false);
        Count(b).ReportCategoryA();
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AdvanceFront(int i,Transport b,Ring q,bool glide)
    {
        if(latched!=null) latched[i]=0;
        ++shifts;
        if(Origin(b)>=32766) Shift(b);
        else ++Origin(b);
        // Any changed head, removal or gap closure already issued a
        // revocation. A pure translation can only unblock a subscriber
        // exactly as the last full packet clears its entry spacing.
        if(!glide) return;
        ref var node=ref nodes[i];
        int origin=Origin(b);
        int until=32766-origin;
        if(first[i]!=0)
        {
            ref var last=ref q.GetRefAt(q.Count-1);
            int room=node.Spacing-(last.TrajectoryIndexRelative+origin);
            if(room>=0 && last.Quantity.Value>=node.Limit)
            {
                if(room==0) Wake(i);
                else until=Math.Min(until,room-1);
            }
        }
        if(!motion || node.Kind==0 || Recent(b).HasValue) return;
        until=Math.Min(node.Stop-origin-q.GetRefFirst().TrajectoryIndexRelative,until);
        if(until>0) modes[i]=-((until<<3)|node.Kind);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool Contact(int i,Transport b,Ring q,bool gatePassed)
    {
        ref var line=ref nodes[i];
        ref var head=ref q.GetRefFirst();
        int stable=1;
        if(line.Start<line.Past)
        {
            int id=head.SlimId.Value;
            var p=(uint)id<(uint)db.Length?db[id]:null;
            if(p==null || p.IsPhantom)
            {
                Wake(i);
                return StockMove(b);
            }
            int n=head.Quantity.Value;
            int sent;
            if(head.HasMembers)
            {
                var pile=head.GetMixedPile(p);
                if(!Resolvable(pile))
                {
                    Wake(i);
                    return StockMove(b);
                }
                sent=Mixed(i,line.Start,ref pile,out stable);
                if(sent>0 && sent<n) head.SetFromPile(pile);
            }
            else
            {
                sent=Offer(i,line.Start,p,n,!gatePassed,out stable);
                if(sent>0 && sent<n) head.Quantity=new Quantity(n-sent);
            }
            if(sent>0)
            {
                Wake(i);
                if(sent==n)
                {
                    if(b.Trajectory.ExitAnimationStepsCount>0 && !(exits[line.Start].Data.ConnectedTo.Value is Transport))
                        Recent(b)=new ExitedTransportProduct(head,now);
                    q.Dequeue();
                    ++Version(b);
                    --Gap(b);
                    ++pop;
                    if(q.Count!=0 && Origin(b)+q.GetRefFirst().TrajectoryIndexRelative<line.Stop)
                        AdvanceFront(i,b,q,true);
                    return true;
                }
            }
        }
        if(!Packed(b) && CloseGaps(i,b,q)) return true;
        if(rest && stable!=0 && line.Kind!=0 && Packed(b) && !Recent(b).HasValue)
        {
            int key=stable<0?-stable:0;
            modes[i]=(key<<3)|line.Kind|(stable==2?4:0);
            ++sleepT;
        }
        return false;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool CloseGaps(int i,Transport b,Ring q)
    {
        int count=q.Count;
        int cursor=Gap(b);
        int k=cursor>=1 && cursor<count?cursor:1;
        bool tight=true;
        for(;k<count;++k)
        {
            ref var cell=ref q.GetRefAt(k);
            if(cell.IsImmediatelyBehindNextProduct) continue;
            int space=q.GetRefAt(k-1).TrajectoryIndexRelative-cell.TrajectoryIndexRelative-nodes[i].Spacing;
            if(space<=0)
            {
                if(space==0) cell.IsImmediatelyBehindNextProduct=true;
                tight=false;
                continue;
            }
            if(space==1)
            {
                ++cell.TrajectoryIndexRelative;
                cell.IsImmediatelyBehindNextProduct=true;
                ++k;
            }
            Gap(b)=k;
            Wake(i);
            if(k<count/2)
            {
                for(int j=k-1;j>=0;--j) --q.GetRefAt(j).TrajectoryIndexRelative;
                AdvanceFront(i,b,q,false);
            }
            else for(int j=k;j<count;++j) ++q.GetRefAt(j).TrajectoryIndexRelative;
            ++compact;
            return true;
        }
        Packed(b)=tight;
        return false;
    }

    // A positive proof is a closed internal gate; negative keys are
    // external proofs tied to one product. Zero must be reconsidered.
    private int Offer(int i,int j,ProductProto product,int amount,bool gate,out int stable)
    {
        stable=0;
        ref var edge=ref exits[j];
        if(cancelled)
        {
            if(gate && edge.Data.ConnectedTo.ValueOrNull is IEntityWithPortsEarlyExit live &&
               !live.CouldReceiveFromPortEarlyExit(edge.Data.ConnectedPortToken)) return 0;
            return amount-edge.Data.SendAsMuchAs(product.WithQuantity(new Quantity(amount))).Value;
        }
        if(edge.To>=0)
        {
            if(gate && !Open(edge.To,edge.Port))
            {
                if(Stable(edge.To)) stable=1;
                return 0;
            }
            if(direct && amount>0 && Plain(product) && product.Type.Matches(edge.Data.AllowedProductType) &&
               (belts[edge.To] is Transport b ? !b.IsDestroyed && b.CanReceiveProducts &&
                    b.Prototype.PortsShape.AllowedProductType.Matches(product.Type) :
                    !hubs[edge.To]!.IsDestroyed && hubs[edge.To]!.IsEnabled))
            {
                ++directOut;
                int accepted=ReceivePlain(edge.To,edge.Port,product,Math.Min(Transfer,amount));
                if(accepted>0) ++receipts;
                return accepted;
            }
            int prev=capturing;
            capturing=edge.Peer;
            int stored;
            try { stored=amount-edge.Data.SendAsMuchAs(product.WithQuantity(new Quantity(amount))).Value; }
            finally { capturing=prev; }
            CheckRoster();
            if(stored>0) { Wake(edge.To); ++receipts; }
            return stored;
        }
        int id=product.SlimId.Value;
        if(doors!=null)
        {
            if(amount>0 && inlets!=null && doors[j].Receiver==null &&
               DeviceDoors.Offer(this,j,product,amount,out int delivered,out stable)) return delivered;
            if(amount>0 && ClosedMachine(j,product))
            {
                ++machine;
                stable=-(id+1);
                return 0;
            }
        }
        else
        if(proof[edge.Proof]==id+1) { ++machine; stable=-(id+1); return 0; }
        if(gate && edge.Gate!=null)
        {
            if(!edge.Gate.CouldReceiveFromPortEarlyExit(edge.Data.ConnectedPortToken)) { ++early; stable=2; return 0; }
            gate=false;
        }
        ++outgoing;
        int result=send(nodes[i].Id,edge.Peer,edge.Port,id,amount,edge.Data,gate);
        // Topology hooks cover game edits. A foreign port can also
        // remove entries from the underlying mutable list directly.
        CheckRoster();
        if((uint)result>(uint)amount) throw new InvalidOperationException("Invalid inline reply");
        return result;
    }
    private static bool Resolvable(MixedPile pile)
    {
        if(!pile.HasMembers) return true;
        var category=pile.Product.MixedCategory.ValueOrNull;
        if(category==null) return false;
        for(int k=0;k<pile.Quantity.Value;++k)
            if(!category.TryGetMixedMemberByIndex(pile.GetSlot(k),out var p) || p==null) return false;
        return true;
    }
    private delegate MixedPile Drop(ref MixedPile value,int count);
    private static readonly Drop DropFirst=(Drop)AccessTools.DeclaredMethod(typeof(MixedPile),"DropFirst").CreateDelegate(typeof(Drop));
    private int Mixed(int i,int j,ref MixedPile pile,out int stable)
    {
        int total=0;
        var category=pile.Product.MixedCategory.Value;
        while(!pile.IsEmpty)
        {
            byte member=pile.GetSlot(0);
            int n=1;
            while(n<pile.Quantity.Value && pile.GetSlot(n)==member) ++n;
            if(!category.TryGetMixedMemberByIndex(member,out var product) || product==null)
                throw new InvalidOperationException("Changed mixed member");
            int accepted=Offer(i,j,product,n,total==0,out int _);
            if(accepted>0) { pile=DropFirst(ref pile,accepted); total+=accepted; }
            if(accepted<n) break;
        }
        stable=0;
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Hub(int i,MiniZipper z)
    {
        ++activeZ;
        ref var node=ref nodes[i];
        if(node.Start==node.Past || Total(z).Value<=0)
        {
            if(hubRest) { modes[i]=4; ++sleepZ; }
            return;
        }
        var piles=Slots(z);
        for(int t=0;t<piles.Length;++t)
            if(!piles[t].IsEmpty && !Resolvable(piles[t]))
            {
                Wake(i);
                ((IEntityWithSimUpdate)z).SimUpdate();
                return;
            }
        if(!Reserve(z).IsEmpty && !Resolvable(Reserve(z)))
        {
            Wake(i);
            ((IEntityWithSimUpdate)z).SimUpdate();
            return;
        }
        int length=node.PastIn-node.FirstIn;
        int next=LastIn(z),retry=-1;
        for(int k=0;k<length;++k)
        {
            if(++next>=length) next=0;
            int port=inputs[node.FirstIn+next];
            if(piles[port].IsEmpty) continue;
            if(!Drain(i,z,port)) return;
            if(Spare(z)==port)
            {
                piles[port]=Reserve(z);
                Times(z)[port]=ReserveTime(z);
                Reserve(z)=MixedPile.None;
                Spare(z)=-1;
                retry=port;
            }
            LastIn(z)=next;
        }
        if(retry>=0) Drain(i,z,retry);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool Drain(int i,MiniZipper z,int port)
    {
        ref var node=ref nodes[i];
        ref var slot=ref Slots(z)[port];
        var pile=slot;
        int count=node.Past-node.Start;
        int original=pile.Quantity.Value;
        int next=LastOut(z);
        // Complete failed rotations do not change the output cursor.
        // The initial -1 sentinel must first advance to its stock value.
        bool stable=hubRest && next>=0 && next<count;
        bool gated=false;
        int key=0;
        for(int j=0;j<count && !pile.IsEmpty;++j)
        {
            if(++next>=count) next=0;
            LastOut(z)=next;
            int edge=node.Start+next;
            int token;
            if(pile.HasMembers) Mixed(i,edge,ref pile,out token);
            else
            {
                int amount=pile.Quantity.Value;
                int accepted=Offer(i,edge,pile.Product,amount,true,out token);
                if(accepted>0) pile=accepted==amount?MixedPile.None:MixedPile.FromPlain(pile.Product,new Quantity(amount-accepted));
            }
            if(token==0) stable=false;
            if(token==2) gated=true;
            if(token<0) key=-token;
        }
        int delta=original-pile.Quantity.Value;
        if(delta==0)
        {
            if(stable) { modes[i]=(key<<3)|(gated?7:4); ++sleepZ; }
            return false;
        }
        Wake(i);
        ++rotations;
        Total(z)-=new Quantity(delta);
        slot=pile.IsEmpty?MixedPile.None:pile;
        return pile.IsEmpty;
    }
}
internal static partial class Flux
{
    internal static void InlineFault(IEntityWithSimUpdate item,Exception error)
    {
        ++errors;
        Resident.Barrier();
        ReportFailure(item,error);
    }
}
