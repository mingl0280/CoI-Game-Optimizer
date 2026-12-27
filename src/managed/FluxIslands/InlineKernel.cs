using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core.Factory;
using Mafi.Core.Factory.Transports;
using Meter=Mafi.Core.Factory.ElectricPower.ElectricityConsumer;

namespace CoISimProfiler;

internal sealed partial class FluxInline
{
    // Compile the immediate-commit kernel once. The persistent data is a
    // column of meter references, never an inventory or counter snapshot.
    // The optional lookahead issues loads only, never a virtual call.
    internal static class Kernel
    {
        internal const int Fused=1,Front=2,Current=4;
        internal static int Mode;
        internal static long runs,rows,active,paid,gliding,empty,lookups,months;
        internal static void Select(int flags)
        {
            if(flags!=0 && ((flags&Fused)==0 || flags>1023))
                throw new ArgumentOutOfRangeException(nameof(flags));
            Mode=flags;
            runs=rows=active=paid=gliding=empty=lookups=months=0;
        }
        internal static string Report()=>
            $"ik_mode={Mode} ik_runs={runs} ik_rows={rows} ik_active={active} ik_empty={empty} ik_paid={paid} ik_glide={gliding} ik_probe={lookups} ik_month={months}";

        internal static void Install(Harmony h)
        {
            // Dispatch already has Inline's typed-field transpiler.
            var target=AccessTools.DeclaredMethod(typeof(FluxInline),nameof(Dispatch));
            var prior=Harmony.GetPatchInfo(target);
            if(prior==null || prior.Owners.Count!=1 || !prior.Owners.Contains(h.Id))
                throw new NotSupportedException("Install the inline lane before its kernel");
            foreach(string name in new[]{"ReportCategoryA","ReportCategoryB","saveMonthlyData"})
                Clean(AccessTools.DeclaredMethod(typeof(ProductivityCounter),name));
            foreach(string name in new[]{"CanConsume","TryConsume","updateNotification","get_NotEnoughPower",
                "get_PowerCharged","set_PowerCharged","get_PowerRequired","set_DidConsumeLastTick"})
                Clean(AccessTools.DeclaredMethod(typeof(Meter),name));
            foreach(string name in new[]{"ProductsIndexBase","MovedStepsTotal","IsMoving"})
            {
                Clean(AccessTools.PropertyGetter(typeof(Transport),name));
                Clean(AccessTools.PropertySetter(typeof(Transport),name));
            }
            h.Patch(Clean(AccessTools.DeclaredMethod(typeof(FluxInline),nameof(KernelRun))),
                transpiler:new HarmonyMethod(typeof(Kernel),nameof(Lower)));
            h.Patch(target,transpiler:new HarmonyMethod(typeof(Kernel),nameof(Entry)){priority=Priority.Last});
            Select(0);
        }
        private static MethodInfo Clean(MethodInfo method)
        {
            if(method==null || Harmony.GetPatchInfo(method)?.Owners.Count>0)
                throw new NotSupportedException("Kernel precondition "+method);
            return method;
        }
        private static IEnumerable<CodeInstruction> Entry(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
        {
            var stock=generator.DefineLabel();
            yield return new CodeInstruction(OpCodes.Ldsfld,AccessTools.Field(typeof(Kernel),nameof(Mode)));
            yield return new CodeInstruction(OpCodes.Brfalse,stock);
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Ldarg_1);
            yield return new CodeInstruction(OpCodes.Ldarg_2);
            yield return new CodeInstruction(OpCodes.Call,AccessTools.DeclaredMethod(typeof(FluxInline),nameof(KernelRun)));
            yield return new CodeInstruction(OpCodes.Ret);
            bool first=true;
            foreach(var ins in instructions)
            {
                if(first) { ins.labels.Add(stock); first=false; }
                yield return ins;
            }
            if(first) throw new NotSupportedException("Missing dispatch IL");
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Hint(ref int field)=>throw new InvalidOperationException("Missing kernel prefetch binding");
        private static IEnumerable<CodeInstruction> Lower(IEnumerable<CodeInstruction> instructions)
        {
            int n=0;
            var hint=AccessTools.DeclaredMethod(typeof(Kernel),nameof(Hint));
            foreach(var ins in GroupBind(instructions))
            {
                if(!ins.Calls(hint)) { yield return ins; continue; }
                if(ins.blocks.Count!=0) throw new NotSupportedException("Kernel protected prefetch");
                ins.opcode=OpCodes.Volatile;
                ins.operand=null;
                yield return ins;
                yield return new CodeInstruction(OpCodes.Ldind_I4);
                yield return new CodeInstruction(OpCodes.Pop);
                ++n;
            }
            if(n!=2) throw new NotSupportedException("Unexpected kernel prefetch count "+n);
        }
    }

    private Meter?[] KernelClients()
    {
        var table=new Meter?[nodes.Length];
        for(int i=0;i<nodes.Length;++i)
            if(nodes[i].Kind==2) table[i]=(Meter)Power(belts[i]!).Value;
        return table;
    }

    // No deferred real writes. Inlining of game getters, callbacks and
    // packet order therefore require no special interception at all.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void KernelRun(int start,int end)
    {
        var clients=meters??=KernelClients();
        var lines=belts;
        var states=modes;
        int flags=Kernel.Mode;
        int ahead=flags>>3;
        int done=0,skip=0,power=0,flight=0,front=0,resting=0,saved=0;
        int lookups=0;
        for(int i=start;i<end;++i)
        {
            if(cancelled) break;
            running=i;
            // Read only private primitive fields of retained objects. In
            // particular charge, notifications, product entry and monthly
            // history are never predicted across a callback.
            int peek=i+ahead;
            if(ahead!=0 && peek<lines.Length && lines[peek] is Transport future)
            {
                Kernel.Hint(ref Left(ref Count(future)));
                if(clients[peek] is Meter futureClient)
                    Kernel.Hint(ref Watts(ref Stored(futureClient)));
                ++lookups;
            }
            int mode=states[i];
            if(mode==4) { ++skip; continue; }
            var b=lines[i]!;
            if(mode>=7)
            {
                int key=mode>>3;
                if((mode&4)!=0)
                {
                    if(Still(i,key)) { ++skip; continue; }
                    states[i]=0;
                    Hub(i,hubs[i]!);
                    continue;
                }
                if(proof[i]!=key || doors!=null && !StillFull(nodes[i].Start,key))
                {
                    states[i]=0;
                    Belt(i,b,false);
                    continue;
                }
                mode&=3;
            }
            else if(mode>=5)
            {
                ref var edge=ref exits[nodes[i].Start];
                ++liveDoors;
                if(edge.Gate!.CouldReceiveFromPortEarlyExit(edge.Data.ConnectedPortToken))
                {
                    states[i]=0;
                    Belt(i,b,true);
                    continue;
                }
                ++early;
                mode&=3;
            }
            bool move=mode<0;
            if(mode==0)
            {
                if(b==null) { Hub(i,hubs[i]!); continue; }
                ref var node=ref nodes[i];
                if((flags&Kernel.Front)==0 || node.Kind==0 || Recent(b).HasValue)
                {
                    Belt(i,b,false);
                    continue;
                }
                var q=queues[i]!;
                int count=Size(q);
                if(count==0)
                {
                    ++resting;
                    Moving(b)=false;
                    if(rest) { states[i]=1; ++sleepT; }
                    mode=1;
                }
                else
                {
                    int head=Head(q);
                    var slots=Cells(q);
                    int origin=Origin(b);
                    int distance=node.Stop-origin-slots[head].TrajectoryIndexRelative;
                    // Contact may send, compact, renormalize or update a
                    // previous exit. Leave its complete call chain intact.
                    if(distance<=0 || origin>=32766)
                    {
                        Belt(i,b,false);
                        continue;
                    }
                    ++front;
                    int next=origin+1;
                    int horizon=Math.Min(32766-next,distance-1);
                    if(first[i]!=0)
                    {
                        int tail=head+count-1;
                        if(tail>=slots.Length) tail-=slots.Length;
                        int room=node.Spacing-next-slots[tail].TrajectoryIndexRelative;
                        if(room>=0 && (slots[tail].QuantityAndData&3)>=node.Limit)
                        {
                            if(room==0) Wake(i);
                            else horizon=Math.Min(horizon,room-1);
                        }
                    }
                    if(motion && horizon>0) states[i]=-((horizon<<3)|node.Kind);
                    move=true;
                    mode=node.Kind;
                }
            }
            else if(move)
            {
                ++flight;
                states[i]=mode> -16?0:mode+8;
                mode=(-mode)&7;
            }
            Meter? meter=null;
            if(mode==2)
            {
                ++power;
                meter=clients[i]!;
                Low(b)=Stored(meter).Value<Required(meter).Value;
            }
            ref var c=ref Count(b);
            ref var left=ref Left(ref c);
            ref var month=ref Month(ref c);
            if(move)
            {
                ++Origin(b);
                ++Moved(b);
                Moving(b)=true;
                if(meter!=null && !Low(b))
                {
                    if((flags&Kernel.Current)!=0 && Unpaid(meter)==0 && !meter.NotEnoughPower)
                    {
                        int need=Required(meter).Value;
                        ref int balance=ref Watts(ref Stored(meter));
                        balance=unchecked(balance-need);
                        Paid(meter)=true;
                        Ledger(meter)=unchecked(Ledger(meter)+need);
                        ++saved;
                    }
                    else meter.TryConsume(false);
                }
                if(left==1) { ++Kernel.months; c.ReportCategoryA(); continue; }
                ++month.CategoryA;
            }
            else
            {
                ++done;
                if(left==1) { ++Kernel.months; c.ReportCategoryB(); continue; }
                ++month.CategoryB;
            }
            --left;
        }
        quiet+=done-resting;
        idle+=skip;
        charge+=power;
        glides+=flight;
        shifts+=flight+front;
        activeT+=front+resting;
        ++Kernel.runs;
        Kernel.rows+=end-start;
        Kernel.lookups+=lookups;
        Kernel.gliding+=flight;
        Kernel.paid+=saved;
        Kernel.active+=front;
        Kernel.empty+=resting;
    }
}
