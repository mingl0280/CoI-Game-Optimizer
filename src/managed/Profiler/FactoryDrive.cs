using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Entities;
using Mafi.Core.Factory;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Products;
using Output=Mafi.Core.Factory.Machines.Machine.MachineOutputBuffer;

namespace CoISimProfiler;

internal static class FactoryDrive
{
    private static readonly Type T=typeof(Machine);
    private static bool enabled=false;
    private static int idle,advance,visits,offers,transfers,slots;
    internal static int Advance=>advance;
    internal static int Idle=>idle;
    internal static void CountWait()=>++idle;
    internal static void CountWork()=>++advance;
    internal static void Select(bool on)
    {
        enabled=on;
        idle=advance=visits=offers=transfers=slots=0;
    }
    internal static string Report()=>$"work_on={(enabled?1:0)} work_idle={idle} work_step={advance} work_visits={visits} work_slots={slots} work_offers={offers} work_sends={transfers}";

    internal static void Install(Harmony h)
    {
        if(T.Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b"))
            throw new NotSupportedException("FactoryDrive requires b640");
        foreach(int id in new[]{0x88ed,0x88a1,0x88a2,0x88b6,0x88c1,0x88c2,0x88c4,0x88c6,0x9070,
                                  0x8938,0x893a,0x893b,0x934a,0x8941})
        {
            var method=T.Module.ResolveMethod(0x06000000|id)!;
            if(Harmony.GetPatchInfo(method)?.Owners.Count>0)
                throw new NotSupportedException("Changed machine dependency "+method);
        }
        var send=AccessTools.DeclaredMethod(T,"sendOutputs");
        if(send.MetadataToken!=0x060088ed || send.GetMethodBody()?.GetILAsByteArray()?.Length!=164)
            throw new NotSupportedException("Machine output loop changed");
        h.Patch(send,transpiler:new HarmonyMethod(typeof(FactoryDrive),nameof(BindOutputs)));
    }

    // Only called after WaveFactory has proved there is no boost or recipe
    // transition. Commit a stable wait in place. On the active path the
    // animation callback is preserved and IL resumes before charging, so a
    // callback may still replace either consumer or edit the output list.
    internal static void Emit(List<CodeInstruction> c,List<CodeInstruction> src,ILGenerator gen)
    {
        int charge=src.FindIndex(x=>x.operand is MethodInfo m && m.DeclaringType==typeof(ElectricityConsumerExtensions)
            && m.Name=="TryConsume")-3;
        if(src.Count!=291 || charge<210 || src[charge].opcode!=OpCodes.Ldarg_0 ||
            (src[charge+1].operand as FieldInfo)?.Name!="m_electricityConsumer" ||
            (src[charge-1].operand as MethodInfo)?.Name!="Step") throw new NotSupportedException("Machine power edge");
        var consume=(MethodInfo)src[charge+3].operand;
        var compiled=AccessTools.DeclaredMethod(typeof(Plant),nameof(Plant.Consume));
        if(!consume.GetParameters().Select(x=>x.ParameterType).SequenceEqual(compiled.GetParameters().Select(x=>x.ParameterType)))
            throw new NotSupportedException("Machine power signature");
        src[charge+3].operand=compiled;
        Label usual=gen.DefineLabel(),power=gen.DefineLabel(),run=gen.DefineLabel(),stats=gen.DefineLabel();
        src[charge].labels.Add(power);
        void I(OpCode op,object? value=null)=>c.Add(new CodeInstruction(op,value));
        void Mark(Label label)=>c.Add(new CodeInstruction(OpCodes.Nop).WithLabels(label));
        I(OpCodes.Ldsfld,AccessTools.Field(typeof(FactoryDrive),nameof(enabled))); I(OpCodes.Brfalse,usual);
        // The state setter is a single assignment. For a transition use
        // the full pause/start logic, including every potential observer.
        I(OpCodes.Ldarg_0); I(OpCodes.Ldfld,AccessTools.Field(T,"<CurrentState>k__BackingField"));
        I(OpCodes.Ldloc_1); I(OpCodes.Bne_Un,usual);
        I(OpCodes.Ldloc_1); I(OpCodes.Ldc_I4_S,(sbyte)10); I(OpCodes.Beq,run);
        I(OpCodes.Ldarg_0); I(OpCodes.Ldfld,AccessTools.Field(T,"m_allConnectedOutputsBuffersEmpty"));
        I(OpCodes.Brtrue,stats);
        I(OpCodes.Ldarg_0); I(OpCodes.Call,AccessTools.DeclaredMethod(T,"sendOutputs"));
        Mark(stats);
        I(OpCodes.Ldarg_0); I(OpCodes.Ldflda,AccessTools.Field(T,"m_productivityCounter"));
        I(OpCodes.Ldloc_1); I(OpCodes.Call,AccessTools.DeclaredMethod(typeof(FactoryDrive),nameof(ReportWait)));
        I(OpCodes.Ret);
        Mark(run); I(OpCodes.Ldarg_0); I(OpCodes.Call,AccessTools.DeclaredMethod(typeof(FactoryDrive),nameof(Animate)));
        I(OpCodes.Br,power);
        Mark(usual);
    }
    private static void Animate(Machine m)
    {
        ++advance;
        if(Plant.Animate(m)) return;
        var speed=m.Utilization.ScaleBy(m.SpeedFactor);
        var anim=m.AnimationStatesProvider;
        var progress=m.ProgressPerc;
        anim.Step(speed,progress.IsNearHundred?Percent.Zero:progress);
    }
    private static void ReportWait(ref ProductivityCounter counter,Machine.State state)
    {
        ++idle;
        if((int)state==6) counter.ReportCategoryB();
        else if((int)state==8) counter.ReportCategoryC();
        else counter.ReportCategoryD();
    }
    private static IEnumerable<CodeInstruction> BindOutputs(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var src=instructions.ToList();
        int start=src.FindIndex(c=>c.opcode==OpCodes.Ret)+1;
        if(start<2 || src[start].opcode!=OpCodes.Ldc_I4_1 || src[start].labels.Count==0)
            throw new NotSupportedException("Machine output hot entry");
        var old=generator.DefineLabel();
        var normal=generator.DefineLabel();
        var head=new CodeInstruction(OpCodes.Ldsfld,AccessTools.Field(typeof(FactoryDrive),nameof(enabled))).MoveLabelsFrom(src[start]);
        src[start].labels.Add(old);
        src.InsertRange(start,new[]{
            head,new CodeInstruction(OpCodes.Brfalse,old),
            new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.Call(typeof(FluxInline.Mill),nameof(FluxInline.Mill.Flush)),
            new CodeInstruction(OpCodes.Brfalse,normal),new CodeInstruction(OpCodes.Ret),
            new CodeInstruction(OpCodes.Nop).WithLabels(normal),
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(T,"m_outputBuffers")),
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldflda,AccessTools.Field(T,"m_allConnectedOutputsBuffersEmpty")),
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldflda,AccessTools.Field(T,"m_productInNeedOfTransport")),
            CodeInstruction.Call(typeof(FactoryDrive),nameof(Flush)),new CodeInstruction(OpCodes.Ret)
        });
        return src;
    }

    // LystStruct's enumerator retains a value copy and indexes its backing
    // array. Capture both once. A real Send can re-enter logistics and mutate
    // quantities at later slots. Never cache occupancy across a send.
    internal static void Flush(LystStruct<Output> list,ref bool empty,ref Option<ProductProto> transport)
    {
        ++visits;
        long stamp=PulseSurvey.Active?System.Diagnostics.Stopwatch.GetTimestamp():0;
        bool drained=true;
        var haul=Option<ProductProto>.None;
        var items=list.GetBackingArray();
        int n=list.Count;
        slots+=n;
        for(int j=0;j<n;++j)
        {
            var output=items[j];
            int before=output.Quantity.Value;
            if(before<=0) continue;
            if(!output.IsAnyPortConnected)
            {
                if(!output.IsRegisteredToLogistics && !output.IsNotUsedByCurrentRecipes) haul=output.Product;
                continue;
            }
            ++offers;
            if(FluxInline.DeviceGates.MachineSend(output))
            {
                int quantity=output.Quantity.Value;
                if(quantity!=before) ++transfers;
                drained&=quantity<=0;
                continue;
            }
            if(Flux.Hot.Held(output)) { drained=false; continue; }
            if(!FluxInline.Exchange.MachineSend(output,before))
                output.Send();
            int left=output.Quantity.Value;
            if(left!=before) ++transfers;
            drained&=left<=0;
        }
        empty=drained;
        transport=haul;
        if(stamp!=0) PulseSurvey.Output(stamp);
    }
}
