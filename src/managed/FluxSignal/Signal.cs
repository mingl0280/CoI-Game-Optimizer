using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Entities;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Products;

namespace CoISimProfiler;
internal sealed partial class FluxInline
{
    internal static class Signal
    {
        internal const int Writes=1,Directed=2;
        internal static int Mode;
        private static bool installed;
        internal static long requests,commits,admitted,avoided;
        private static readonly MethodInfo inside=AccessTools.DeclaredMethod(typeof(Transport),"receiveFromPort");
        private static readonly MethodInfo notify=AccessTools.DeclaredMethod(typeof(ResidentPorts),"Notify");
        private static readonly MethodInfo receive=AccessTools.DeclaredMethod(typeof(ResidentPorts),"Receive");
        private static readonly MethodInfo clone=AccessTools.DeclaredMethod(typeof(Signal),nameof(Admit));
        private static readonly FieldInfo enabled=AccessTools.Field(typeof(Signal),nameof(Mode));
        private static readonly FieldInfo session=AccessTools.Field(typeof(ResidentPorts),"active");

        internal static void Reset()
        {
            installed=false;
            Select(0);
        }
        // Switch only between complete steps. A failed installation leaves
        // both of the original 4075 prefixes in force for every arm.
        internal static bool Select(int flags)
        {
            if(flags!=0 && flags!=Writes && flags!=(Writes|Directed)) throw new ArgumentOutOfRangeException(nameof(flags));
            Mode=installed?flags:0;
            requests=commits=admitted=avoided=0;
            return Mode==flags;
        }
        internal static string Report()=>$"sg_mode={Mode} sg_attempt={requests} sg_write={commits} sg_target={admitted} sg_kept={avoided}";
        internal static bool Install(Harmony owner,int flags)
        {
            Reset();
            if(flags==0) return true;
            var module=typeof(Transport).Module;
            if((flags&1)==0 || (uint)flags>3 || module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
                session==null || !session.IsStatic || session.FieldType!=typeof(IResidentLane) ||
                inside?.GetMethodBody()?.GetILAsByteArray()?.Length!=0x230 ||
                Harmony.GetPatchInfo(inside)?.Owners.Count>0 ||
                Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(MixedPile),"Stack"))?.Owners.Count>0)
                return false;
            var t=(MethodInfo)module.ResolveMethod(0x060083b5)!;
            var z=(MethodInfo)module.ResolveMethod(0x060080af)!;
            if(t.DeclaringType==typeof(MiniZipper)) (t,z)=(z,t);
            bool? bind(MethodInfo m,Type expected,int size)
            {
                var info=Harmony.GetPatchInfo(m);
                if(m.DeclaringType!=expected || m.GetMethodBody()?.GetILAsByteArray()?.Length!=size ||
                   info==null || info.Prefixes.Count!=1 || info.Transpilers.Count+info.Postfixes.Count+info.Finalizers.Count!=0 ||
                   info.Prefixes[0].owner!=owner.Id || info.Prefixes[0].PatchMethod!=notify && info.Prefixes[0].PatchMethod!=receive)
                    return null;
                return info.Prefixes[0].PatchMethod==notify;
            }
            bool? belt=bind(t,typeof(Transport),0x74),hub=bind(z,typeof(MiniZipper),0x166);
            if(belt==null || belt!=hub) return false;
            var sources=new[]{nameof(ObserveInput),nameof(ReceivePlain),nameof(Receive),nameof(Offer)}
                .Select(name=>AccessTools.DeclaredMethod(typeof(FluxInline),name)).ToArray();
            if(sources.Any(m=>m==null || Harmony.GetPatchInfo(m)?.Owners.Any(x=>x!=owner.Id)==true)) return false;
            // Construct every replacement while the conservative barrier is
            // still installed. A failed preflight cannot lose a notification.
            owner.Patch(clone,transpiler:new HarmonyMethod(typeof(Signal),nameof(Copy)));
            owner.Patch(t,transpiler:new HarmonyMethod(typeof(Signal),nameof(Line)));
            owner.Patch(z,transpiler:new HarmonyMethod(typeof(Signal),nameof(Junction)));
            foreach(var m in sources)
                owner.Patch(m,transpiler:new HarmonyMethod(typeof(Signal),nameof(Redirect)){priority=Priority.Last});
            installed=true;
            Select(flags);
            if(belt.Value)
            {
                owner.Unpatch(t,notify);
                owner.Unpatch(z,notify);
            }
            return true;
        }

        // A static clone of the installed method has identical argument
        // positions including 'this'. The standalone private method remains
        // untouched, so internal plain admissions keep their original ABI.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Quantity Admit(Transport self,ProductProto product,Quantity quantity,byte member)
            =>throw new NotSupportedException("Unbound delivery writer");
        private static IEnumerable<CodeInstruction> Copy(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
        {
            // A non-void Harmony wrapper reserves an extra return local.
            // Clone short-form ldloc.0..3 and stloc.0..3 into an explicit
            // local map, keeping address loads consistent. In this assembly
            // the first stloc.s is IL_003e, writing original local V_5.
            var locals=inside.GetMethodBody()!.LocalVariables.Select(x=>generator.DeclareLocal(x.LocalType,x.IsPinned)).ToArray();
            var body=PatchProcessor.GetOriginalInstructions(inside,generator);
            int start=((LocalVariableInfo)body.First(x=>x.opcode==OpCodes.Stloc_S).operand).LocalIndex-5;
            var merge=AccessTools.DeclaredMethod(typeof(TransportedProductMutable),"GetMixedPile");
            var tight=AccessTools.PropertySetter(typeof(TransportedProductMutable),"IsImmediatelyBehindNextProduct");
            int first=body.FindIndex(x=>x.Calls(merge))-4;
            int last=body.FindIndex(x=>x.Calls(tight))-4;
            if(first<0 || last<=first || body[first].opcode!=OpCodes.Ldarg_3 ||
               body[first+1].opcode!=OpCodes.Brfalse && body[first+1].opcode!=OpCodes.Brfalse_S ||
               body[last].opcode!=OpCodes.Ldloc_2 ||
               body[last+1].opcode!=OpCodes.Brtrue && body[last+1].opcode!=OpCodes.Brtrue_S ||
               inside.GetMethodBody()!.ExceptionHandlingClauses.Count!=0)
                throw new NotSupportedException("Transport queue write sites");
            for(int i=0;i<body.Count;++i)
            {
                var op=body[i];
                int load=op.opcode.Value-OpCodes.Ldloc_0.Value;
                int store=op.opcode.Value-OpCodes.Stloc_0.Value;
                if((uint)load<4) { op.opcode=OpCodes.Ldloc; op.operand=locals[load]; }
                else if((uint)store<4) { op.opcode=OpCodes.Stloc; op.operand=locals[store]; }
                else if(op.operand is LocalVariableInfo local)
                {
                    var target=locals[local.LocalIndex-start];
                    if(target.LocalType!=local.LocalType) throw new NotSupportedException("Changed delivery local");
                    op.operand=target;
                }
                if(i==first || i==last)
                    foreach(var added in Before(op,generator)) yield return added;
                yield return op;
            }
        }
        private static IEnumerable<CodeInstruction> Before(CodeInstruction next,ILGenerator generator)
        {
            var join=generator.DefineLabel();
            yield return new CodeInstruction(OpCodes.Ldsfld,enabled).MoveLabelsFrom(next);
            yield return new CodeInstruction(OpCodes.Brfalse,join);
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Call,notify);
            yield return CodeInstruction.Call(typeof(Signal),nameof(Write));
            next.labels.Add(join);
        }
        private static void Write()=>++commits;
        private static void Probe()=>++requests;
        private static IEnumerable<CodeInstruction> Start(ILGenerator generator)
        {
            yield return CodeInstruction.Call(typeof(Signal),nameof(Probe));
            var go=generator.DefineLabel();
            var early=generator.DefineLabel();
            yield return new CodeInstruction(OpCodes.Ldsfld,enabled);
            yield return new CodeInstruction(OpCodes.Brfalse,early);
            // Outside the active cursor keep the original unconditional
            // lane barrier, including modifiers and calls between ticks.
            yield return new CodeInstruction(OpCodes.Ldsfld,session);
            yield return new CodeInstruction(OpCodes.Brtrue,go);
            yield return new CodeInstruction(OpCodes.Ldarg_0).WithLabels(early);
            yield return new CodeInstruction(OpCodes.Call,notify);
            yield return new CodeInstruction(OpCodes.Nop).WithLabels(go);
        }
        private static IEnumerable<CodeInstruction> Line(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
        {
            foreach(var op in Start(generator)) yield return op;
            int n=0;
            foreach(var op in instructions)
            {
                if(op.Calls(inside)) { op.opcode=OpCodes.Call; op.operand=clone; ++n; }
                yield return op;
            }
            if(n!=2) throw new NotSupportedException("Missing transport entry");
        }
        private static IEnumerable<CodeInstruction> Junction(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
        {
            foreach(var op in Start(generator)) yield return op;
            int stack=0,slot=0,reserve=0;
            var combine=AccessTools.DeclaredMethod(typeof(MixedPile),"Stack");
            var spare=AccessTools.Field(typeof(MiniZipper),"m_reservePile");
            foreach(var op in instructions)
            {
                if(op.opcode==OpCodes.Stobj && op.operand is Type type && type==typeof(MixedPile) || op.StoresField(spare))
                {
                    if(op.opcode==OpCodes.Stobj) ++slot;
                    else ++reserve;
                    foreach(var added in Before(op,generator)) yield return added;
                }
                yield return op;
                if(!op.Calls(combine)) continue;
                ++stack;
                // A zero Stack writes neither pile. On a committed merge
                // there is no callback before returning to this exact IL site.
                var skip=generator.DefineLabel();
                yield return new CodeInstruction(OpCodes.Dup);
                yield return CodeInstruction.LoadField(typeof(Quantity),"Value");
                yield return new CodeInstruction(OpCodes.Brfalse,skip);
                var finish=new CodeInstruction(OpCodes.Nop);
                foreach(var added in Before(finish,generator)) yield return added;
                finish.labels.Add(skip);
                yield return finish;
            }
            if(stack!=2 || slot!=1 || reserve!=1) throw new NotSupportedException($"Zipper writes {stack}/{slot}/{reserve}");
        }
        private static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> instructions)
        {
            var old=AccessTools.DeclaredMethod(typeof(FluxInline),nameof(Wake));
            var next=AccessTools.DeclaredMethod(typeof(FluxInline),nameof(Admitted));
            int count=0;
            foreach(var op in instructions)
            {
                if(op.Calls(old)) { op.operand=next; ++count; }
                yield return op;
            }
            if(count==0) throw new NotSupportedException("Missing admission event");
        }
    }

    // Adding product never makes a closed inlet open. A full tail remains
    // full, and a merger can only occupy another slot or consume room in a
    // pile. A pop, shift, gap closure or rotation still uses Wake to release
    // predecessors. This event only invalidates the receiving owner.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Admitted(int i)
    {
        if((Signal.Mode&Signal.Directed)==0 || pendingGroups) { Wake(i); return; }
        if(latched!=null) latched[i]=0;
        modes[i]=0;
        ++invalidations; ++Signal.admitted;
        if(first[i]!=0) ++Signal.avoided;
    }
}
