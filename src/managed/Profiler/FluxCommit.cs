using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi.Core.Factory.Transports;

namespace CoISimProfiler;

internal sealed partial class FluxResident
{
    // A stationary command carries the actual gate decision. Read the exit
    // by reference so the ordinary empty case does not copy a packet. Keep
    // month rollover and real power callbacks at their exact cursor.
    private void CommitRest(Transport b,int mode)
    {
        ref var exit=ref Recent(b);
        if(exit.HasValue && now.Value>=exit.Value.ExitStep.Value+b.Trajectory.ExitAnimationStepsCount)
            exit=null;
        Moving(b)=false;
        if(mode==2)
        {
            ++batches;
            Low(b)=!Power(b).Value.CanConsume(true);
        }
        else if(mode==3)
        {
            ++blocked;
            Low(b)=!Power(b).Value.CanConsume(false);
            if(Low(b)) { Count(b).ReportCategoryD(); return; }
        }
        else if(mode!=1) throw new InvalidOperationException("Bad stationary command");
        Count(b).ReportCategoryB();
    }
}

internal static class FluxCommit
{
    internal static long IncludingCallbacks,CommitTicks,NestedCommit,SendTicks;
    private static int direct;
    internal static bool Enabled;
    internal static void Reset()
    {
        Enabled=false;
        IncludingCallbacks=CommitTicks=NestedCommit=SendTicks=direct=0;
    }
    internal static string Report()
    {
        double ms=1000d/Stopwatch.Frequency;
        return FormattableString.Invariant($"cut_fields={direct} cut_native_ms={Math.Max(0,IncludingCallbacks-NestedCommit-SendTicks)*ms:F5} cut_commit_ms={(CommitTicks+NestedCommit)*ms:F5} cut_send_ms={SendTicks*ms:F5}");
    }

    private static readonly Dictionary<string,string> names=new Dictionary<string,string>
    {
        ["Recent"]="m_recentlyExitedProduct",["Moving"]="<IsMoving>k__BackingField",
        ["Moved"]="<MovedStepsTotal>k__BackingField",["Gap"]="m_firstMovableProduct",
        ["Low"]="m_powerLow",["Power"]="m_electricityConsumer",["Count"]="m_productivityCounter",
        ["Version"]="<ProductsStateVersion>k__BackingField",["Packed"]="m_allProductsAreImmediatelyBehindFirstProduct",
        ["Origin"]="<ProductsIndexBase>k__BackingField",["Exit"]="m_endOutputPortFast",
        ["InIndex"]="m_lastUsedInputPortIndex",["OutIndex"]="m_lastUsedOutputPortIndex",
        ["Total"]="m_quantityInInputBuffer",["Times"]="m_inputBufferSteps",
        ["ReserveTime"]="m_reserveStep",["Spare"]="m_reservePortIndex",["Reserve"]="m_reservePile",
        ["Slots"]="m_inputBuffer",["PortIndex"]="PortIndex",["Member"]="MemberIndex"
    };

    // Turn pairs of field-delegate loads and Invoke into typed references
    // in one JIT body. The GC owns every reference. No object is pinned or
    // laid out by offset and the native library only sees its scalar tape.
    private static IEnumerable<CodeInstruction> Bind(IEnumerable<CodeInstruction> instructions)
    {
        var list=instructions.ToList();
        var pending=new Stack<FieldInfo>();
        int done=0;
        foreach(var op in list)
        {
            if(op.opcode==OpCodes.Ldsfld && op.operand is FieldInfo field && field.DeclaringType==typeof(FluxResident)
               && names.ContainsKey(field.Name))
            {
                pending.Push(field);
                op.opcode=OpCodes.Nop; op.operand=null;
                continue;
            }
            if(op.opcode!=OpCodes.Callvirt || !(op.operand is MethodInfo call) || call.Name!="Invoke" ||
               !call.ReturnType.IsByRef) continue;
            var handle=pending.Pop();
            var type=call.GetParameters().Single().ParameterType;
            if(type.IsByRef) type=type.GetElementType()!;
            var f=AccessTools.Field(type,names[handle.Name]);
            if(call.DeclaringType!=handle.FieldType || f==null || f.IsStatic ||
               f.FieldType.MakeByRefType()!=call.ReturnType) throw new NotSupportedException("Field contract "+handle.Name);
            op.opcode=OpCodes.Ldflda;
            op.operand=f;
            ++done;
        }
        if(pending.Count!=0 || done==0) throw new NotSupportedException("Incomplete commit binding");
        direct+=done;
        return list;
    }
    internal static void Install(Harmony h)
    {
        foreach(string name in new[]{"CommitRest","Prepare","ReadPile","Apply"})
        {
            var m=AccessTools.DeclaredMethod(typeof(FluxResident),name);
            if(m==null || Harmony.GetPatchInfo(m)?.Owners.Count>0) throw new NotSupportedException("Modified commit "+name);
            h.Patch(m,transpiler:new HarmonyMethod(typeof(FluxCommit),nameof(Bind)));
        }
        Enabled=true;
    }
}
