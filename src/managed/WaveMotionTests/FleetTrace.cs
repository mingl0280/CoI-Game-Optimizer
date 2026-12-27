using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Vehicles.Trucks;

// Explore a single compiled trace across admission, tuning, status and
// commit. Clone only our own call-free argument layouts or our generated
// status/writer fragments. Gameplay methods remain explicit calls except
// for exact unmodified field getters. A by-ref packet stays a typed CLI
// local; no address, game object or previous answer is retained by a trace.
internal sealed partial class FleetBridge
{
    private sealed class CompiledTrace
    {
        internal int Enabled,Joined,Getters,Values,Length,Before;
    }
    private CompiledTrace? trace;
    internal static string TraceReport()
    {
        var t=timeline?.trace;
        return t==null?"ft_mode=0":$"ft_mode={t.Enabled} ft_join={t.Joined} ft_fields={t.Getters} ft_values={t.Values} "+
            $"ft_size={t.Length} ft_prior={t.Before}";
    }
    internal static void InstallTrace(Harmony h,int flags=3)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline first");
        if(b.through==null || b.runner!=0 || b.trace!=null || flags<1 || flags>3)
            throw new NotSupportedException("Trace requires Through");
        foreach(var name in new[]{nameof(ThroughStep),nameof(ThroughGate),nameof(ThroughStatus),nameof(ApplyFinal),
            nameof(Ordinary),nameof(VerifyModel),nameof(VerifyTuning)})
        {
            var m=RouteMethod(RouteB,name);
            var p=Harmony.GetPatchInfo(m);
            if(p!=null && (p.Prefixes.Count!=0 || p.Postfixes.Count!=0 || p.Finalizers.Count!=0 ||
               p.Transpilers.Any(a=>a.PatchMethod.DeclaringType!=RouteB && a.PatchMethod.DeclaringType!=typeof(CoISimProfiler.FleetDispatch))))
                throw new NotSupportedException("Unexpected fleet fragment "+name);
            if(!m.IsStatic || m.GetParameters().Length==0)throw new NotSupportedException(name);
        }
        b.trace=new CompiledTrace{Enabled=flags};
        h.Patch(RouteMethod(RouteB,nameof(ThroughStep)),
            transpiler:new HarmonyMethod(RouteB,nameof(CompileTrace)){priority=Priority.Last-50});
    }
    private static FieldInfo? TrivialRead(CodeInstruction c)
    {
        if((c.opcode!=OpCodes.Call && c.opcode!=OpCodes.Callvirt) || !(c.operand is MethodInfo m) ||
           m.IsStatic || !m.IsSpecialName || m.DeclaringType==null || m.DeclaringType.IsGenericType ||
           m.Name.Length<=4 || !m.Name.StartsWith("get_",StringComparison.Ordinal) ||
           (m.IsVirtual && !m.IsFinal && c.opcode==OpCodes.Callvirt) ||
           (m.Module!=typeof(Truck).Module && m.Module!=typeof(Fix32).Module) ||
           (m.MethodImplementationFlags&MethodImplAttributes.Synchronized)!=0 ||
           m.GetParameters().Length!=0 || Harmony.GetPatchInfo(m)?.Owners.Count>0)return null;
        var raw=m.GetMethodBody()?.GetILAsByteArray();
        // ldarg.0; ldfld <token>; ret
        if(raw==null || raw.Length!=7 || raw[0]!=2 || raw[1]!=0x7b || raw[6]!=0x2a)return null;
        var field=m.Module.ResolveField(BitConverter.ToInt32(raw,2));
        if(field==null || field.IsStatic || field.FieldType!=m.ReturnType ||
            field.DeclaringType!=m.DeclaringType)return null;
        return field;
    }
    private static int TraceArgument(CodeInstruction op)
    {
        if(op.opcode==OpCodes.Ldarg_0)return 0;
        if(op.opcode==OpCodes.Ldarg_1)return 1;
        if(op.opcode==OpCodes.Ldarg_2)return 2;
        if(op.opcode==OpCodes.Ldarg_3)return 3;
        if(op.opcode==OpCodes.Ldarg_S || op.opcode==OpCodes.Ldarg ||
           op.opcode==OpCodes.Ldarga || op.opcode==OpCodes.Ldarga_S)return Convert.ToInt32(op.operand);
        return -1;
    }
    private static IEnumerable<CodeInstruction> CompileTrace(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var main=instructions.ToList();
        var t=timeline?.trace;
        // Partial unpatch can remove the direct-field transpiler first.
        if(t==null || !main.Any(c=>c.opcode==OpCodes.Ldflda && (c.operand as FieldInfo)?.Name=="m_speedDriver"))
            return main;
        t.Joined=t.Getters=t.Values=0;t.Before=main.Count;
        var body=new List<CodeInstruction>();
        bool MayInline(MethodInfo m)
        {
            if(m.DeclaringType!=RouteB || !m.IsStatic)return false;
            if((t.Enabled&1)!=0 && (m.Name==nameof(ThroughStatus) || m.Name==nameof(ApplyFinal) ||
               m.Name==nameof(ThroughGate)))return true;
            return (t.Enabled&2)!=0 && (m.Name==nameof(Ordinary) || m.Name==nameof(VerifyModel) ||
                m.Name==nameof(VerifyTuning)) && m.GetMethodBody()?.LocalVariables.Count==0;
        }
        void Append(CodeInstruction c,int nesting)
        {
            if(nesting<3 && c.opcode==OpCodes.Call && c.operand is MethodInfo m && MayInline(m))
            {
                if(c.blocks.Count!=0)throw new NotSupportedException("Fleet exception boundaries");
                var input=m.GetParameters().Select(p=>generator.DeclareLocal(p.ParameterType)).ToArray();
                var exit=generator.DefineLabel();
                for(int j=input.Length-1;j>=0;--j)
                {
                    var store=new CodeInstruction(OpCodes.Stloc,input[j]);
                    if(j==input.Length-1)store.MoveLabelsFrom(c);
                    body.Add(store);
                }
                var src=m.Name switch {
                    nameof(ThroughGate)=>BuildThroughGate(Array.Empty<CodeInstruction>(),generator),
                    nameof(ThroughStatus)=>BuildThroughStatus(Array.Empty<CodeInstruction>(),generator),
                    nameof(ApplyFinal)=>CompileFinal(Array.Empty<CodeInstruction>(),generator),
                    _=>PatchProcessor.GetCurrentInstructions(m,int.MaxValue,generator)
                };
                ++t.Joined;
                foreach(var op in src)
                {
                    if(op.blocks.Count!=0)throw new NotSupportedException("Fleet fragment block");
                    int a=TraceArgument(op);
                    if(a>=0)
                    {
                        bool ptr=op.opcode==OpCodes.Ldarga || op.opcode==OpCodes.Ldarga_S;
                        body.Add(new CodeInstruction(ptr?OpCodes.Ldloca:OpCodes.Ldloc,input[a]).MoveLabelsFrom(op));
                    }
                    else if(op.opcode==OpCodes.Ret)
                        body.Add(new CodeInstruction(OpCodes.Br,exit).MoveLabelsFrom(op));
                    else if(op.opcode==OpCodes.Starg || op.opcode==OpCodes.Starg_S ||
                        op.opcode.Name!.StartsWith("stloc",StringComparison.Ordinal) ||
                        op.opcode.Name!.StartsWith("ldloc",StringComparison.Ordinal))
                        throw new NotSupportedException("Unexpected local in "+m.Name);
                    else Append(op,nesting+1);
                }
                body.Add(new CodeInstruction(OpCodes.Nop).WithLabels(exit));
                return;
            }
            var f=TrivialRead(c);
            if(f!=null)
            {
                ++t.Getters;
                c.opcode=OpCodes.Ldfld;c.operand=f;
            }
            body.Add(c);
        }
        foreach(var op in main)Append(op,0);
        // Convert immediate by-value copies of managed field references
        // to a single load. Keep addresses feeding stores or helper calls.
        for(int i=body.Count-2;i>=0;--i)
        {
            var a=body[i];var next=body[i+1];
            if(a.opcode!=OpCodes.Ldflda || !(a.operand is FieldInfo f) ||
               next.blocks.Count!=0 || next.labels.Count!=0)continue;
            if((next.opcode==OpCodes.Ldind_Ref && !f.FieldType.IsValueType) ||
               (next.opcode==OpCodes.Ldobj && Equals(next.operand,f.FieldType)) ||
               (next.opcode==OpCodes.Ldind_U1 && f.FieldType==typeof(bool)))
            {
                a.opcode=OpCodes.Ldfld;body.RemoveAt(i+1);++t.Values;
            }
        }
        t.Length=body.Count;
        return body;
    }
}
