using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Entities.Static;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.Sorters;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Mafi.Core.Simulation;

namespace CoISimProfiler;

// b640 only. Keep the entity in its original position. Its own output
// threshold, forced balancing, requeue, input and power timer remain authoritative.
// There is no per-entity or per-port state to invalidate on load/reconnect.
internal static class DeviceSchedule
{
    private static readonly Module Core=typeof(Zipper).Module;
    private static Type? pump,dump;
    private static int cap,mode;
    private static bool notify,redirected;
    private static long taken,paired,offered,direct,blocked,units,ocean,groups,paid;
    internal static void BeginWindow()=>taken=paired=offered=direct=blocked=units=ocean=groups=paid=0;
    internal static void Reset()
    {
        cap=mode=0;
        notify=redirected=false;
        pump=dump=null;
        BeginWindow();
    }
    internal static string Report()=>
        $"dev_cap={cap} dev_mode={mode} dev_pop={taken} dev_pair={paired} dev_send={offered} dev_direct={direct} dev_blocked={blocked} dev_units={units} dev_groups={groups} dev_paid={paid} dev_ocean={ocean}";

    private static MethodInfo Method(int token)=>(MethodInfo)Core.ResolveMethod(0x06000000|token)!;
    private static bool Clean(MethodBase method)=>!(Harmony.GetPatchInfo(method)?.Owners.Count>0);

    internal static void Install(Harmony h)
    {
        Reset();
        if(Core.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Queueue<ZipBuffProduct>).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        var basic=AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a=>a.GetName().Name=="Mafi.Base");
        if(basic?.ManifestModule.ModuleVersionId==new Guid("937064c5-cd18-4a6c-a614-ea9432417bbb"))
        {
            pump=basic.GetType("Mafi.Base.Prototypes.Machines.OceanWaterPump");
            dump=basic.GetType("Mafi.Base.Prototypes.Machines.OceanLiquidDump");
            if(OceanType(pump) && OceanType(dump) && Clean(Method(0x93fa))) cap|=4;
        }
        var z=Method(0x80f9);
        var s=Method(0x8667);
        if(!Clean(z) || !Clean(s) || z.GetMethodBody()?.GetILAsByteArray()?.Length!=1293 ||
           s.GetMethodBody()?.GetILAsByteArray()?.Length!=474) return;
        if(Clean(Method(0x2afb)) && Clean(Method(0x8215)) &&
            new[]{"Dequeue","Peek","get_IsNotEmpty","moveNext","incVersion"}.All(n=>
                Clean(AccessTools.DeclaredMethod(typeof(Queueue<ZipBuffProduct>),n)))) cap|=1;
        if(PlainCallsIntact()) cap|=2;
        if(Clean(Method(0x80da)) && Clean(Method(0x80db))) cap|=8;
        if((cap&11)==0) return;
        var patch=new HarmonyMethod(typeof(DeviceSchedule),nameof(Rewrite));
        h.Patch(z,transpiler:patch);
        h.Patch(s,transpiler:patch);
        if(Clean(Method(0x80ed)) && Clean(Method(0x8663)) && PowerIntact())
        {
            var power=new HarmonyMethod(typeof(DeviceSchedule),nameof(BindPower));
            h.Patch(Method(0x80ed),transpiler:power);
            h.Patch(Method(0x8663),transpiler:power);
            cap|=16;
        }
    }

    private static bool OceanType(Type? t)=>t!=null && t.BaseType==typeof(Machine) &&
        typeof(IStaticEntityWithReservedOceanV2).IsAssignableFrom(t) &&
        Clean(AccessTools.DeclaredMethod(t,"TryGetNewWork")) && Clean(AccessTools.PropertyGetter(t,"ReservedOceanAreaStateV2"));

    private static bool PlainCallsIntact()=>
        new[]{0x8221,0x820f,0x8214,0x8215,0x668f,0x668e,0x83b6,0x83b7,0x6498,0x1d65}.All(t=>Clean(Method(t)));

    private static bool PowerIntact()=>Clean(Method(0x8acf)) && Clean(Method(0x8ad0)) && Clean(Method(0x8ad2));

    // ResidentPorts is installed on switching arm, after the shared hooks.
    // Never bypass an unknown receiver patch or a disabled resident lane.
    private static bool Receiver(int token,out bool observer,out bool signals)
    {
        observer=signals=false;
        var p=Harmony.GetPatchInfo(Method(token));
        if(p==null || p.Postfixes.Count!=0 || p.Finalizers.Count!=0) return false;
        // Signal replaces the eager Notify prefix with a write-site
        // transpiler. Never extend this exemption to another owner.
        if(p.Transpilers.Count==1)
        {
            var rewrite=p.Transpilers[0].PatchMethod;
            if(rewrite.DeclaringType!=typeof(FluxInline.Signal) || rewrite.Name!=(token==0x80af?"Junction":"Line")) return false;
            signals=true;
            if(p.Prefixes.Count==0) { observer=true; return true; }
        }
        else
        if(p.Transpilers.Count!=0) return false;
        if(p.Prefixes.Count!=1) return false;
        var hook=p.Prefixes[0].PatchMethod;
        if(hook.DeclaringType!=typeof(ResidentPorts)) return false;
        observer=hook.Name=="Notify";
        return observer || hook.Name=="Receive";
    }
    internal static void Select(int flags)
    {
        if((uint)flags>31) throw new ArgumentOutOfRangeException(nameof(flags));
        mode=flags&cap;
        if((mode&2)!=0 && (!PlainCallsIntact() || !Receiver(0x80af,out notify,out redirected) ||
            !Receiver(0x83b5,out bool b,out bool signal) || b!=notify || signal!=redirected))
            mode&=~2;
        if((mode&4)!=0 && (!OceanType(pump) || !OceanType(dump) || !Clean(Method(0x93fa)))) mode&=~4;
        if((mode&8)!=0 && (!Clean(Method(0x80da)) || !Clean(Method(0x80db)))) mode&=~8;
        if((mode&16)!=0 && !PowerIntact()) mode&=~16;
        BeginWindow();
    }

    // The only additional work-selection branch on either ocean class
    // returns a blocked state for an absent/blocked area. In that case keep
    // the original virtual call, even on a cached wait. A recipe transition
    // still follows the regular WaveFactory slow path.
    internal static bool Admit(Machine m)
    {
        if((mode&4)==0 || (m.GetType()!=pump && m.GetType()!=dump)) return false;
        var area=((IStaticEntityWithReservedOceanV2)m).ReservedOceanAreaStateV2.ValueOrNull;
        if(area==null || area.IsCompletelyBlocked()) return false;
        ++ocean;
        return true;
    }

    // Same one- or two-item dequeue in both machines. The original code has
    // already checked the first delay and constructed its port caches. Write
    // head/count and clear vacated cells before any possible reentrant send.
    // Queueue.incVersion is empty in this exact Mafi build.
    private static ZipBuffProduct Take(ZipBuffProduct[] items,ref int head,ref int count,
                                       ISimLoopEvents clock,Duration delay)
    {
        ++taken;
        var first=items[head];
        items[head]=default;
        if(++head==items.Length) head=0;
        if(--count>0 && !first.Pile.HasMembers)
        {
            ref var second=ref items[head];
            if(clock.CurrentStep-second.EnqueuedAtStep>=delay &&
               second.Pile.Product==first.Pile.Product && !second.Pile.HasMembers)
            {
                var quantity=first.Pile.Quantity+second.Pile.Quantity;
                second=default;
                if(++head==items.Length) head=0;
                --count;
                ++paired;
                first=new ZipBuffProduct(MixedPile.FromPlain(first.Pile.Product,quantity),first.EnqueuedAtStep);
            }
        }
        return first;
    }

    private static void Offer(IoPortData port,ref MixedPile pile,IProductsManager products)
    {
        if((mode&2)!=0)
        {
            ++offered;
            if(FluxInline.DeviceOffer(port,ref pile,notify,redirected,out int moved))
            {
                ++direct;
                if(moved==0) ++blocked;
                units+=moved;
                return;
            }
        }
        MixedPile.SendAsMuchAs(port,ref pile,products);
    }

    // The priority band reads current ports for each offer. The ordinary
    // band reads the snapshot captured by the game's caller before entering
    // priority processing. A reentrant callback observes the advanced cursor
    // and the already-reserved FIFO, but the pre-offer output quantity.
    private static bool Band(Zipper z,ref LystStruct<IoPortData> ports,int[] indices,
                             ref int cursor,ref MixedPile rest,ref Quantity quantity)
    {
        int n=indices.Length;
        if(n==0) return false;
        ++groups;
        for(int k=0;k<n;++k)
        {
            int next=unchecked(cursor+1);
            cursor=next==n?0:(uint)next<(uint)n?next:next%n;
            var port=ports[indices[cursor]];
            var before=rest.Quantity;
            Offer(port,ref rest,z.Context.ProductsManager);
            quantity-=before-rest.Quantity;
            if(rest.IsEmpty) return true;
        }
        return false;
    }

    private static void BindBand(List<CodeInstruction> src,ILGenerator generator,bool priority)
    {
        int start=priority?163:354, end=priority?222:409;
        var slow=generator.DefineLabel();
        var done=generator.DefineLabel();
        var list=new List<CodeInstruction>();
        void I(OpCode op,object? operand=null)=>list.Add(new CodeInstruction(op,operand));
        void Address(string name)
        {
            I(OpCodes.Ldarg_0);
            I(OpCodes.Ldflda,AccessTools.Field(typeof(Zipper),name));
        }
        I(OpCodes.Ldsfld,AccessTools.Field(typeof(DeviceSchedule),nameof(mode)));
        I(OpCodes.Ldc_I4_8); I(OpCodes.And); I(OpCodes.Brfalse,slow);
        I(OpCodes.Ldarg_0);
        if(priority) Address("m_allPorts");
        else I(OpCodes.Ldloca_S,src[378].operand);
        I(priority?OpCodes.Ldloc_1:OpCodes.Ldloc_2);
        Address(priority?"m_previousPriorityOutputPortIndexCache":"m_previousNonPriorityOutputPortIndexCache");
        I(OpCodes.Ldloca_S,src[187].operand);
        Address("<QuantityInOutputBuffer>k__BackingField");
        I(OpCodes.Call,AccessTools.DeclaredMethod(typeof(DeviceSchedule),nameof(Band)));
        I(OpCodes.Brfalse,done); I(OpCodes.Ldc_I4_1); I(OpCodes.Ret);
        list[0].MoveLabelsFrom(src[start]);
        src[start].labels.Add(slow);
        src[end].labels.Add(done);
        src.InsertRange(start,list);
    }

    // Consult the existing validated native charge schedule at the original
    // TryConsume site, including after a synchronous output callback. Missing
    // power, custom consumers and stale plans fall through to the real call.
    private static bool Charge(IElectricityConsumer client,bool silent)
    {
        if((mode&16)!=0 && FluxInline.Exchange.TryCharge(client,silent,out bool result))
        {
            ++paid;
            return result;
        }
        return client.TryConsume(silent);
    }

    private static IEnumerable<CodeInstruction> BindPower(IEnumerable<CodeInstruction> instructions,
                                                         MethodBase __originalMethod)
    {
        var src=instructions.ToList();
        bool zip=__originalMethod.DeclaringType==typeof(Zipper);
        int pos=zip?46:25;
        if(src.Count!=(zip?60:39) || src[pos].opcode!=OpCodes.Callvirt ||
           (src[pos].operand as MethodInfo)?.Name!="TryConsume" ||
           ((MethodInfo)src[pos].operand).DeclaringType!=typeof(IElectricityConsumer))
            throw new InvalidProgramException("Device power edge changed");
        src[pos].opcode=OpCodes.Call;
        src[pos].operand=AccessTools.DeclaredMethod(typeof(DeviceSchedule),nameof(Charge));
        return src;
    }

    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions,
                                                       MethodBase __originalMethod,ILGenerator generator)
    {
        var src=instructions.ToList();
        var device=__originalMethod.DeclaringType!;
        bool zip=device==typeof(Zipper);
        int start=zip?101:14, end=start+59;
        var sites=zip?new[]{198,319,385}:new[]{93,106};
        if(src.Count!=(zip?418:134) || (src[start+2].operand as MethodInfo)?.Name!="Dequeue" ||
           src[start+3].opcode!=(zip?OpCodes.Stloc_3:OpCodes.Stloc_0) ||
           src[end].opcode!=(zip?OpCodes.Ldloc_3:OpCodes.Ldloc_0) ||
           sites.Any(i=>!src[i].Calls(Method(0x8221)))) throw new InvalidProgramException("Device output changed");
        var offer=AccessTools.DeclaredMethod(typeof(DeviceSchedule),nameof(Offer));
        foreach(int i in sites) src[i].operand=offer;
        if(zip)
        {
            BindBand(src,generator,false);
            BindBand(src,generator,true);
        }
        var slow=generator.DefineLabel();
        var ready=generator.DefineLabel();
        var list=new List<CodeInstruction>();
        void I(OpCode op,object? operand=null)=>list.Add(new CodeInstruction(op,operand));
        void Field(string name)
        {
            I(OpCodes.Ldarg_0);
            I(OpCodes.Ldfld,AccessTools.Field(device,name));
        }
        I(OpCodes.Ldsfld,AccessTools.Field(typeof(DeviceSchedule),nameof(mode)));
        I(OpCodes.Ldc_I4_1); I(OpCodes.And); I(OpCodes.Brfalse,slow);
        Field("m_simLoopEvents");
        I(OpCodes.Isinst,typeof(SimLoopEvents)); I(OpCodes.Brfalse,slow);
        var q=typeof(Queueue<ZipBuffProduct>);
        Field("m_outputBuffer"); I(OpCodes.Ldfld,AccessTools.Field(q,"m_array"));
        Field("m_outputBuffer"); I(OpCodes.Ldflda,AccessTools.Field(q,"m_head"));
        Field("m_outputBuffer"); I(OpCodes.Ldflda,AccessTools.Field(q,"m_count"));
        Field("m_simLoopEvents"); Field("m_delay");
        I(OpCodes.Call,AccessTools.DeclaredMethod(typeof(DeviceSchedule),nameof(Take)));
        I(src[start+3].opcode); I(OpCodes.Br,ready);
        list[0].MoveLabelsFrom(src[start]);
        src[start].labels.Add(slow);
        src[end].labels.Add(ready);
        src.InsertRange(start,list);
        return src;
    }
}

internal sealed partial class FluxInline
{
    private static readonly AccessTools.FieldRef<MiniZipper,ISimLoopEvents> DeviceClock=
        AccessTools.FieldRefAccess<MiniZipper,ISimLoopEvents>("m_simLoopEvents");

    internal static bool DeviceOffer(IoPortData port,ref MixedPile pile,bool notify,bool redirected,out int moved)
    {
        moved=0;
        var lane=Exchange.current;
        if(lane==null || !lane.active || lane.disposed || lane.cancelled || !lane.direct ||
           !port.IsConnected || pile.HasMembers || !pile.Quantity.IsPositive) return false;
        var prod=pile.Product;
        var target=port.ConnectedTo.ValueOrNull;
        if(target is null || !(target is MiniZipper) && target.GetType()!=typeof(Transport)) return false;
        if(prod is null || !Plain(prod) || !prod.Type.Matches(port.AllowedProductType) || target.IsDestroyed ||
           (uint)prod.SlimId.Value>=(uint)lane.db.Length || !ReferenceEquals(lane.db[prod.SlimId.Value],prod) ||
           target.Id.Value==lane.capturing) return false;
        int i=lane.Find(target.Id.Value);
        if(i<0) return false;
        int portIndex=port.ConnectedPortToken.PortIndex;
        if(target is Transport b)
        {
            if(!ReferenceEquals(lane.belts[i],b) || !b.CanReceiveProducts ||
               !b.Prototype.PortsShape.AllowedProductType.Matches(prod.Type)) return false;
        }
        else
        {
            var z=(MiniZipper)target;
            if(!ReferenceEquals(lane.hubs[i],z) || !z.IsEnabled || !z.IsConstructed ||
               DeviceClock(z)?.GetType()!=typeof(SimLoopEvents) || DeviceClock(z).CurrentStep.Value!=lane.now.Value ||
               (uint)portIndex>=(uint)Slots(z).Length) return false;
        }
        int amount=pile.Quantity.Value;
        moved=lane.ReceivePlain(i,portIndex,prod,Math.Min(amount,Transfer));
        if(notify)
        {
            // ReceivePlain already emitted the same admission as the
            // write-site observer. Empty acknowledgements emit no event.
            if(redirected)
            {
                ++Signal.requests;
                if(Signal.Mode!=0)
                {
                    if(moved==0) return true;
                    ++Signal.commits;
                }
            }
            if(moved==0) lane.Wake(i);
        }
        else
        {
            ++lane.incoming;
            ++lane.directIn;
            ResidentPorts.InAccepted+=moved;
        }
        ++ResidentPorts.InOffers;
        pile=MixedPile.FromPlain(prod,new Quantity(amount-moved));
        return true;
    }
}
