using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Animations;
using Mafi.Core.Entities.Static;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Notifications;
using Mafi.Core.Ports;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Mafi.Core.Simulation;
using Ports=Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.Core.Ports.Io.IoPortData>;
using Animations=Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.Core.Entities.Animations.IAnimationStateImpl>;
using Queue=Mafi.Collections.Queueue<Mafi.Core.Factory.Zippers.ZipBuffProduct>;
using Sources=Mafi.Collections.Set<Mafi.Core.Entities.Static.IEntityAssignedAsInput>;
using Sinks=Mafi.Collections.Set<Mafi.Core.Entities.Static.IEntityAssignedAsOutput>;

namespace CoISimProfiler;

// These replacements run synchronously at each device's original roster
// position. A static delegate points at code, never at a world object.
internal static class FluxDocks
{
    internal const int Lifts=1,Stores=2;
    private static int available,selected;
    private static long elevators,waiting,full,admit,pairs,units,plain,mixed,retry,idle,unusual,consumed;
    private static long warehouses,empty,chain,storeFull,ship,rare,charge;
    private static bool knownBelt,knownHub,knownLift,knownStore;
    private static readonly Dictionary<Delegate,FieldInfo> fields=new Dictionary<Delegate,FieldInfo>();
    private static AccessTools.FieldRef<T,V> F<T,V>(string name) where T:class
    {
        var read=AccessTools.FieldRefAccess<T,V>(name);
        fields.Add(read,AccessTools.Field(typeof(T),name));
        return read;
    }
    private static readonly AccessTools.FieldRef<Lift,Queue> Buffer=F<Lift,Queue>("m_outputBuffer");
    private static readonly AccessTools.FieldRef<Lift,MixedPile> Pending=F<Lift,MixedPile>("m_pendingInput");
    private static readonly AccessTools.FieldRef<Lift,Duration> Hold=F<Lift,Duration>("m_consumePowerFor");
    private static readonly AccessTools.FieldRef<Lift,Duration> Delay=F<Lift,Duration>("m_delay");
    private static readonly AccessTools.FieldRef<Lift,Percent> Speed=F<Lift,Percent>("m_animationSpeed");
    private static readonly AccessTools.FieldRef<Lift,Quantity> Amount=F<Lift,Quantity>("<QuantityInOutputBuffer>k__BackingField");
    private static readonly AccessTools.FieldRef<Lift,ISimLoopEvents> Time=F<Lift,ISimLoopEvents>("m_simLoopEvents");
    private static readonly AccessTools.FieldRef<MiniZipper,ISimLoopEvents> HubTime=F<MiniZipper,ISimLoopEvents>("m_simLoopEvents");
    private static readonly AccessTools.FieldRef<Lift,IoPortData?> Outlet=F<Lift,IoPortData?>("m_outputPort");
    private static readonly AccessTools.FieldRef<Lift,IElectricityConsumer> Power=F<Lift,IElectricityConsumer>("m_electricityConsumer");
    private static readonly AccessTools.FieldRef<Lift,bool> Missing=F<Lift,bool>("m_isMissingPower");
    private static readonly AccessTools.FieldRef<Lift,bool> Tolerate=F<Lift,bool>("m_canWorkOnLowPower");
    private static readonly AccessTools.FieldRef<AnimationStatesProvider,Animations> States=F<AnimationStatesProvider,Animations>("m_animationStatesImpl");
    private static readonly AccessTools.FieldRef<AnimationStatesProvider,bool> Paused=F<AnimationStatesProvider,bool>("m_isPaused");
    private static readonly AccessTools.FieldRef<AnimationStatesProvider,Percent?> Utilization=F<AnimationStatesProvider,Percent?>("m_utilization");
    private static readonly AccessTools.FieldRef<AnimationStatesProvider,Percent?> Progress=F<AnimationStatesProvider,Percent?>("m_progress");
    private static readonly AccessTools.FieldRef<Storage,Duration> Draw=F<Storage,Duration>("m_consumePowerFor");
    private static readonly AccessTools.FieldRef<Storage,Quantity> Received=F<Storage,Quantity>("m_receivedFromPortsLastUpdate");
    private static readonly AccessTools.FieldRef<Storage,Option<IElectricityConsumer>> Grid=F<Storage,Option<IElectricityConsumer>>("m_electricityConsumer");
    private static readonly AccessTools.FieldRef<Storage,bool> Failed=F<Storage,bool>("m_failedToConsumePower");
    private static readonly AccessTools.FieldRef<Storage,bool> Low=F<Storage,bool>("m_canWorkOnLowPower");
    private static readonly AccessTools.FieldRef<Storage,Option<Storage>> Behind=F<Storage,Option<Storage>>("m_storageBehindPorts");
    private static readonly AccessTools.FieldRef<Storage,Ports> Connections=F<Storage,Ports>("ConnectedOutputPorts");
    private static readonly AccessTools.FieldRef<Storage,int> Cursor=F<Storage,int>("m_lastUsedPortIndex");
    private static readonly AccessTools.FieldRef<Storage,EntityNotificatorWithProtoParam> Below=F<Storage,EntityNotificatorWithProtoParam>("m_supplyToLowNotif");
    private static readonly AccessTools.FieldRef<Storage,EntityNotificatorWithProtoParam> Above=F<Storage,EntityNotificatorWithProtoParam>("m_supplyToHighNotif");
    private static readonly AccessTools.FieldRef<Storage,EntityNotificator> Imports=F<Storage,EntityNotificator>("m_invalidImportRouteNotif");
    private static readonly AccessTools.FieldRef<Storage,EntityNotificator> Exports=F<Storage,EntityNotificator>("m_invalidExportRouteNotif");
    private static readonly AccessTools.FieldRef<Storage,Sources> Inputs=F<Storage,Sources>("m_assignedInputEntities");
    private static readonly AccessTools.FieldRef<Storage,Sinks> Outputs=F<Storage,Sinks>("m_assignedOutputEntities");
    private static readonly Duration LiftTime=(Duration)AccessTools.Field(typeof(Lift),"CONSUME_POWER_FOR").GetValue(null)!;
    private static readonly Duration StorageTime=(Duration)AccessTools.Field(typeof(Storage),"CONSUME_POWER_FOR").GetValue(null)!;
    private static readonly Func<Storage,Quantity> Send=(Func<Storage,Quantity>)AccessTools.DeclaredMethod(typeof(Storage),"SendOutputs")
        .CreateDelegate(typeof(Func<Storage,Quantity>));
    private static readonly Action<StorageBase> Clear=(Action<StorageBase>)AccessTools.DeclaredMethod(typeof(StorageBase),"ClearAssignedProduct")
        .CreateDelegate(typeof(Action<StorageBase>));
    private static readonly Func<Lift,bool> Release=(Func<Lift,bool>)AccessTools.DeclaredMethod(typeof(Lift),"tryReleaseFirstProduct")
        .CreateDelegate(typeof(Func<Lift,bool>));
    private static readonly MethodInfo Main=AccessTools.DeclaredMethod(typeof(Storage),"SimUpdateInternal");

    internal static void Select(int flags)
    {
        selected=available&flags;
        elevators=waiting=full=admit=pairs=units=plain=mixed=retry=idle=unusual=consumed=0;
        warehouses=empty=chain=storeFull=ship=rare=charge=0;
    }
    internal static void Reset() { Select(0); available=0; }
    internal static bool Step(IEntityWithSimUpdate item)=>item is Lift lift?TryLift(lift):item is Storage store && TryStorage(store);
    internal static string Report()=>
        $"dk_mask={selected} dk_lifts={elevators} dk_wait={waiting} dk_full={full} dk_admit={admit} dk_pair={pairs} dk_units={units} dk_plain={plain} dk_mixed={mixed} dk_retry={retry} dk_idle={idle} dk_other={unusual} dk_lift_power={consumed} "+
        $"dk_stores={warehouses} dk_empty={empty} dk_chain={chain} dk_closed={storeFull} dk_ship={ship} dk_tail={rare} dk_store_power={charge}";

    private static bool Known(Type t)
    {
        var gate=AccessTools.DeclaredMethod(t,"Mafi.Core.Ports.IEntityWithPortsEarlyExit.CouldReceiveFromPortEarlyExit");
        if(gate==null) return false;
        var info=Harmony.GetPatchInfo(gate);
        if(info==null || info.Owners.Count==0) return true;
        // ResidentPorts substitutes only the current T/Z gate. Another
        // mod's observer may inspect the source queue and must not run early.
        return info.Postfixes.Count==0 && info.Transpilers.Count==0 && info.Finalizers.Count==0 &&
            info.Prefixes.All(p=>p.PatchMethod.DeclaringType?.FullName=="CoISimProfiler.ResidentPorts" &&
              p.PatchMethod.Name=="Gate");
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Lift).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Queue).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))
            throw new NotSupportedException("Unknown dock implementation");
        bool Check(Type t,string name,int bytes)
        {
            var m=AccessTools.DeclaredMethod(t,name);
            return m?.GetMethodBody()?.GetILAsByteArray()?.Length==bytes && !(Harmony.GetPatchInfo(m)?.Owners.Count>0);
        }
        void Patch(string name,string binding=nameof(Bind))
        {
            var m=AccessTools.DeclaredMethod(typeof(FluxDocks),name);
            if(m==null || Harmony.GetPatchInfo(m)?.Owners.Count>0) throw new NotSupportedException("Unexpected dock hook "+name);
            try { h.Patch(m,transpiler:new HarmonyMethod(typeof(FluxDocks),binding)); }
            catch(Exception ex) { throw new NotSupportedException("Dock hook "+name+" via "+binding,ex); }
        }
        const string update="Mafi.Core.Entities.IEntityWithSimUpdate.SimUpdate";
        knownBelt=Known(typeof(Transport));
        knownHub=Known(typeof(MiniZipper));
        knownLift=Known(typeof(Lift));
        knownStore=Known(typeof(StorageBase));
        if(knownHub || knownLift) Patch(nameof(ReadOnly));
        if(Check(typeof(Lift),update,328) && Check(typeof(Lift),"tryReleaseFirstProduct",483) &&
           Check(typeof(Queue),"incVersion",1) && Check(typeof(AnimationStatesProvider),"Pause",51) &&
           Check(typeof(AnimationStatesProvider),"Step",77))
        {
            Patch(nameof(TryLift));
            Patch(nameof(Forward));
            Patch(nameof(Animate));
            available|=Lifts;
        }
        if(Check(typeof(Storage),update,7) && Check(typeof(Storage),"SimUpdateInternal",616) &&
           Check(typeof(Storage),"SendOutputs",58) && Check(typeof(Storage),"SendAllOutputsIfCan",54) &&
           Check(typeof(StorageBase),"SendAllOutputsIfCan",172) && Check(typeof(Storage),"updateRoutesNotifications",154))
        {
            Patch(nameof(Tail),nameof(StockTail));
            Patch(nameof(TryStorage));
            Patch(nameof(Deliver));
            available|=Stores;
        }
    }
    private static IEnumerable<CodeInstruction> Bind(IEnumerable<CodeInstruction> instructions)
    {
        var refs=new Stack<(FieldInfo target,Type call)>();
        int count=0;
        foreach(var op in instructions)
        {
            if(op.opcode==OpCodes.Ldsfld && op.operand is FieldInfo f && f.DeclaringType==typeof(FluxDocks) &&
               f.GetValue(null) is Delegate d && fields.TryGetValue(d,out var target))
            {
                refs.Push((target,f.FieldType));
                op.opcode=OpCodes.Nop; op.operand=null;
            }
            else if(op.opcode==OpCodes.Callvirt && op.operand is MethodInfo m && m.Name=="Invoke" && m.ReturnType.IsByRef)
            {
                var info=refs.Pop();
                if(m.DeclaringType!=info.call || info.target.FieldType.MakeByRefType()!=m.ReturnType || info.target.IsStatic)
                    throw new NotSupportedException("Dock field "+info.target.Name);
                op.opcode=OpCodes.Ldflda;
                op.operand=info.target;
                ++count;
            }
            yield return op;
        }
        if(count==0 || refs.Count!=0) throw new NotSupportedException("Incomplete dock binding");
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ReadOnly(IEntityWithPorts target)
    {
        var type=target.GetType();
        return knownBelt && type==typeof(Transport) ||
               knownHub && type==typeof(MiniZipper) && HubTime((MiniZipper)target)?.GetType()==typeof(SimLoopEvents) ||
               knownLift && type==typeof(Lift) && Time((Lift)target)?.GetType()==typeof(SimLoopEvents) ||
               knownStore && type==typeof(Storage);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Animate(AnimationStatesProvider a,bool play,Percent rate)
    {
        var states=States(a);
        if(play)
        {
            for(int i=0;i<states.Length;++i) states[i].Step(rate,Percent.Zero);
            Paused(a)=false;
            Utilization(a)=rate;
            Progress(a)=Percent.Zero;
        }
        else
        {
            // Each state still receives the original pause. A modded state
            // may observe even repeated calls while paused.
            for(int i=0;i<states.Length;++i) states[i].Pause();
            Paused(a)=true;
        }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool TryLift(Lift lift)
    {
        if((selected&Lifts)==0 || lift.GetType()!=typeof(Lift) || !lift.IsConstructed || lift.IsDestroyed) return false;
        ++elevators;
        bool enabled=lift.IsEnabled;
        ref var n=ref Amount(lift);
        ref var power=ref Hold(lift);
        Animate(lift.AnimationStatesProvider,enabled && n.IsPositive && power.IsPositive,Speed(lift));
        if(!enabled) return true;
        ref var pending=ref Pending(lift);
        if(!n.IsPositive && !power.IsPositive && pending.IsEmpty) { ++idle; return true; }
        var clock=Time(lift);
        if(clock.GetType()!=typeof(SimLoopEvents))
        {
            while(n.IsPositive && Release(lift)) power=LiftTime;
        }
        else
        {
            while(n.IsPositive && Forward(lift,clock.CurrentStep)) power=LiftTime;
        }
        if(!pending.IsEmpty && n<lift.MaxBufferSize)
        {
            Buffer(lift).Enqueue(new ZipBuffProduct(pending,clock.CurrentStep));
            n+=pending.Quantity;
            pending=MixedPile.None;
            ++admit;
        }
        if(power.IsPositive)
        {
            bool failure=!(FluxInline.Exchange.TryCharge(Power(lift),Tolerate(lift),out bool paid) ? paid : Power(lift).TryConsume(Tolerate(lift)));
            Missing(lift)=failure;
            if(!failure) power-=Duration.OneTick;
            ++consumed;
        }
        return true;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Forward(Lift l,SimStep now)
    {
        var queue=Buffer(l);
        ref var head=ref queue.GetRefFirst();
        var stamp=head.EnqueuedAtStep;
        var delay=Delay(l);
        if(now-stamp<delay) { ++waiting; return false; }
        var port=Outlet(l);
        var target=port.GetValueOrDefault().ConnectedTo.ValueOrNull;
        var gate=target as IEntityWithPortsEarlyExit;
        if(gate!=null && !ReadOnly(target!))
        {
            ++unusual;
            return Release(l);
        }
        var batch=head.Pile;
        bool merge=false;
        if(!batch.HasMembers && queue.Count>1)
        {
            ref var second=ref queue.GetRefAt(1);
            if(now-second.EnqueuedAtStep>=delay && second.Pile.Product==batch.Product && !second.Pile.HasMembers)
            {
                batch=MixedPile.FromPlain(batch.Product,batch.Quantity+second.Pile.Quantity);
                merge=true;
                ++pairs;
            }
        }
        var route=port.GetValueOrDefault();
        if(!port.HasValue || gate!=null && (FluxInline.DeviceGates.Dock(ref route) || !gate.CouldReceiveFromPortEarlyExit(route.ConnectedPortToken))
           || (Flux.Islands.Mode&Flux.Islands.LiftDoors)!=0 && Flux.Islands.Blocks(batch,port.Value)
        )
        {
            // The stock two pops plus push-front leave the second slot
            // holding the first timestamp even when the gate refuses.
            if(merge)
            {
                queue.Dequeue();
                queue.GetRefFirst()=new ZipBuffProduct(batch,stamp);
            }
            ++full;
            return false;
        }
        // A real endpoint callback must see the items already reserved.
        queue.Dequeue();
        if(merge) queue.Dequeue();
        var left=batch;
        if(!batch.HasMembers)
        {
            var rest=FluxInline.Exchange.Port(2,route,batch.Product,batch.Quantity.Value,out int taken)
                ? batch.Quantity-new Quantity(taken) : route.SendAsMuchAs(batch.Product.WithQuantity(batch.Quantity));
            left=MixedPile.FromPlain(batch.Product,rest);
            ++plain;
        }
        else
        {
            MixedPile.SendAsMuchAs(route,ref left,l.Context.ProductsManager);
            ++mixed;
        }
        var accepted=batch.Quantity-left.Quantity;
        Amount(l)-=accepted;
        units+=accepted.Value;
        if(left.IsEmpty) return true;
        Buffer(l).EnqueueFirst(new ZipBuffProduct(left,stamp));
        ++retry;
        return false;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool TryStorage(Storage s)
    {
        if((selected&Stores)==0 || s.GetType()!=typeof(Storage) || !s.IsConstructed || s.IsDestroyed) return false;
        ++warehouses;
        var sent=Deliver(s);
        ref var received=ref Received(s);
        ref var power=ref Draw(s);
        if(received.IsPositive || sent.IsPositive) power=StorageTime;
        received=Quantity.Zero;
        ref var source=ref Grid(s);
        if(source.HasValue && power.IsPositive && s.IsEnabled)
        {
            bool failure=!(FluxInline.Exchange.TryCharge(source.ValueOrNull,Low(s),out bool paid) ? paid : (source.ValueOrNull?.TryConsume(Low(s))??true));
            Failed(s)=failure;
            if(!failure) power-=Duration.OneTick;
            ++charge;
        }
        // This is a post-operation check. A previous delivery or power
        // callback may have changed assignments, alerts or cheat settings.
        if(s.AlertWhenAboveEnabled || s.AlertWhenBelowEnabled || s.CheatMode!=0 ||
           Above(s).IsActive || Below(s).IsActive || Inputs(s).Count!=0 || Outputs(s).Count!=0 ||
           Imports(s).IsActive || Exports(s).IsActive)
        {
            ++rare;
            Tail(s);
        }
        return true;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Quantity Deliver(Storage s)
    {
        var buffer=s.Buffer.ValueOrNull;
        if(!s.IsEnabled || buffer==null || !buffer.Quantity.IsPositive || (Failed(s) && !Low(s)))
        {
            ++empty;
            return Quantity.Zero;
        }
        var product=buffer.Product;
        if(Behind(s).HasValue || s.TransportFromPercent.IsPositive || buffer.CleaningMode ||
           product==null || product is MixedMemberProductProto || product.IsPhantom ||
           product.IsRadioactive || product.MixedCategory.HasValue)
        {
            ++chain;
            return Send(s);
        }
        var ports=Connections(s);
        int count=ports.Length;
        if(count==0) { ++empty; return Quantity.Zero; }
        ref var cursor=ref Cursor(s);
        var moved=Quantity.Zero;
        for(int k=0;k<count && buffer.Quantity.IsPositive;++k)
        {
            int next=unchecked(cursor+1);
            cursor=(uint)next<(uint)count?next:next%count;
            var port=ports[cursor];
            var peer=port.ConnectedTo.ValueOrNull;
            if(ReferenceEquals(product,buffer.Product) && FluxInline.Exchange.Port(4,port,product,buffer.Quantity.Value,out int take))
            {
                if(take>0) { buffer.RemoveExactly(new Quantity(take)); moved+=new Quantity(take); ++ship; }
                else ++storeFull;
                continue;
            }
            // StorageBase sends without an early query. Only plain T/Z
            // and lift receivers have a side-effect-free full rejection.
            // A full storage may reset its transfer budget on the call.
            if(peer is IEntityWithPortsEarlyExit gate && !(peer is Storage) && ReadOnly(peer) && ReferenceEquals(product,buffer.Product) &&
               !peer.IsDestroyed && peer.IsEnabled && product.Type.Matches(port.AllowedProductType) &&
               (!(peer is Transport belt) || belt.Prototype.PortsShape.AllowedProductType.Matches(product.Type)) &&
               (FluxInline.DeviceGates.Dock(ref port) || !gate.CouldReceiveFromPortEarlyExit(port.ConnectedPortToken)))
            {
                ++storeFull;
                continue;
            }
            moved+=buffer.SendAsMuchAsToPort(port);
            ++ship;
        }
        // Even a complete failed rotation affects the next mixed offer.
        buffer.AdvanceMixedMemberRotation();
        if(buffer.CleaningMode && buffer.Quantity.IsZero) Clear(s);
        return moved;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Tail(Storage s)=>throw new NotSupportedException("Unbound storage continuation");
    private static IEnumerable<CodeInstruction> StockTail(IEnumerable<CodeInstruction> original,ILGenerator generator)
    {
        // Use the installed game's alert, route and cheat implementation
        // after its power phase. No prior locals are live at this join.
        var body=PatchProcessor.GetOriginalInstructions(Main,generator);
        int join=body.FindIndex(op=>op.operand is MethodInfo method && method.Name=="get_Buffer");
        if(join<2 || body[join-1].opcode!=OpCodes.Ldarg_0 ||
           (body[join-2].operand as FieldInfo)?.Name!="m_consumePowerFor" ||
           body[join-1].labels.Count==0 || Main.GetMethodBody()!.ExceptionHandlingClauses.Count!=0)
            throw new NotSupportedException("Changed storage continuation");
        return body.Skip(join-1);
    }
}
