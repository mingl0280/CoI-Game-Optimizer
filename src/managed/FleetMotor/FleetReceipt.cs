using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Vehicles;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.Trucks;
using Jobs=Mafi.Collections.Queueue<Mafi.Core.Vehicles.Jobs.VehicleJob>;
using Line=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Vehicles.Trucks.Truck>;
using Dock=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Entities.Dynamic.Vehicle>;

// A foreground queue receipt, emitted directly at Truck.doJob. Fuel use and
// all callbacks it can trigger precede a second live queue read. The first
// guard is pure. No path can repeat a fuel, provider or job invocation.
internal sealed partial class FleetBridge
{
    private sealed class ReceiptCounts
    {
        internal int Mode,Burn,Queue,Changed,Stock;
    }
    private ReceiptCounts? receipt;
    private static volatile bool receiptMode;

    internal static string ReceiptReport()
    {
        var r=timeline?.receipt;
        return r==null?"receipt_mode=0":$"receipt_mode={r.Mode} receipt_burn={r.Burn} receipt_queue={r.Queue} "+
            $"receipt_change={r.Changed} receipt_other={r.Stock}";
    }
    internal static void SelectReceipt(int mode)
    {
        var b=timeline;var r=b?.receipt;
        if(b==null||r==null||Volatile.Read(ref b.runner)!=0||(uint)mode>1)
            throw new InvalidOperationException("Select Receipt between vehicle passes");
        r.Mode=mode;r.Burn=r.Queue=r.Changed=r.Stock=0;receiptMode=mode==1;
    }

    internal static void InstallReceipt(Harmony h)
    {
        var b=timeline??throw new InvalidOperationException("Install timeline first");
        if(b.hold==null||b.runner!=0||b.receipt!=null)
            throw new NotSupportedException("Receipt requires Hold");
        CheckHold(RouteT,"doJob");
        CheckHold(CV,"DoJob","ConsumeFuelPerUpdate","get_IsEngineOn","get_IsOnWayToDepotForScrap","get_IsOnWayToDepotForReplacement");
        CheckHold(CS,"DoJob","get_CurrentFuelConsumption");
        CheckHold(typeof(VehicleJob),"get_IsDestroyed","get_IsBeingCancelled","get_IsCancelled");
        CheckHold(typeof(Line),"get_CurrentFuelConsumption");
        CheckHold(typeof(Dock),"get_CurrentFuelConsumption");
        if(AccessTools.Method(RouteT,"get_IsEngineOn").DeclaringType!=CV)
            throw new NotSupportedException("Unknown engine");
        var job=Harmony.GetPatchInfo(RouteMethod(typeof(VehicleJob),"DoJob"));
        if(job==null||job.Prefixes.Count!=0||job.Postfixes.Count!=0||job.Finalizers.Count!=0||
           job.Transpilers.Count!=1||job.Transpilers[0].PatchMethod!=RouteMethod(RouteB,nameof(HoldCall)))
            throw new NotSupportedException("Unexpected job observer");
        b.receipt=new ReceiptCounts();
        receiptMode=false;
        h.Patch(RouteMethod(RouteB,nameof(ReceiptActive)),transpiler:new HarmonyMethod(RouteB,nameof(ReceiptQueue)));
        h.Patch(RouteMethod(RouteB,nameof(ReceiptWork)),transpiler:new HarmonyMethod(RouteB,nameof(ReceiptFuel)));
        h.Patch(RouteMethod(RouteT,"doJob"),transpiler:new HarmonyMethod(RouteB,nameof(ReceiptHook)));
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ReceiptActive(VehicleJob job)=>throw new NotSupportedException("Missing receipt queue");
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ReceiptWork(Truck truck)=>throw new NotSupportedException("Missing receipt work");
    private static IEnumerable<CodeInstruction> ReceiptHook(IEnumerable<CodeInstruction> instructions,ILGenerator g)
    {
        var c=instructions.ToList();
        if(c.Count!=9||!c[1].Calls(RouteMethod(CV,"DoJob"))||c[5].opcode!=OpCodes.Ret)
            throw new NotSupportedException("Unexpected truck job");
        var resume=g.DefineLabel();var done=g.DefineLabel();
        c[0].labels.Add(resume);c[5].labels.Add(done);
        c.InsertRange(0,new[]{new CodeInstruction(OpCodes.Volatile),new CodeInstruction(OpCodes.Ldsfld,RouteField(RouteB,nameof(receiptMode))),
            new CodeInstruction(OpCodes.Brfalse,resume),new CodeInstruction(OpCodes.Ldarg_0),
            CodeInstruction.Call(RouteB,nameof(ReceiptWork)),new CodeInstruction(OpCodes.Brtrue,done)});
        return c;
    }

    // Reuse the admission program for two queue specializations. A failure
    // returns false here. Only the real sequence owns exceptional branches.
    private static IEnumerable<CodeInstruction> ReceiptQueue(IEnumerable<CodeInstruction> instructions,ILGenerator g)
    {
        var seed=new[]{new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.Call(typeof(VehicleJob),"DoJobInternal"),
            new CodeInstruction(OpCodes.Stloc_0)};
        var c=HoldCall(seed,g).ToList();
        if(c.Count<10||c[c.Count-3]!=seed[0]||c[c.Count-1]!=seed[2])throw new NotSupportedException("Queue gate shape");
        c[c.Count-3].opcode=OpCodes.Ldc_I4_0;
        c[c.Count-2].opcode=OpCodes.Ret;c[c.Count-2].operand=null;
        c[c.Count-1].opcode=OpCodes.Ret;
        return c;
    }

    private static VehicleJob? ReceiptHead(Truck truck,Jobs jobs)
    {
        if(active?.receipt==null||(holdMode&2)==0||truck.GetType()!=RouteT||jobs.IsEmpty||!truck.IsEnabled)return null;
        var head=jobs.First;var t=head.GetType();
        if((t!=typeof(Line)&&t!=typeof(Dock))||!head.IsTrueJob||head.IsBeingCancelled||head.IsDestroyed||head.IsCancelled)
            return null;
        return head;
    }
    private static bool ReceiptContinue(VehicleJob before,Jobs current)
    {
        var r=active!.receipt!;
        ++r.Burn;
        if(current.IsEmpty||!ReferenceEquals(current.First,before)||before.IsBeingCancelled||before.IsCancelled||before.IsDestroyed)
        {++r.Changed;return false;}
        if(!ReceiptActive(before)){++r.Stock;return false;}
        ++r.Queue;return true;
    }

    // Preserve all tank, pollution, reserve, refueling and speed-factor calls
    // with the original arguments. Only the redundant nullable override and
    // repeated engine scan have been eliminated for an enabled true job.
    private static IEnumerable<CodeInstruction> ReceiptFuel(IEnumerable<CodeInstruction> instructions,ILGenerator g)
    {
        var original=RouteMethod(CV,"ConsumeFuelPerUpdate");
        var body=original.GetMethodBody()??throw new MissingMethodException(original.Name);
        if(body.LocalVariables.Count!=5||body.GetILAsByteArray()?.Length!=206)
            throw new NotSupportedException("Changed consumption body");
        var slots=body.LocalVariables.Select(x=>g.DeclareLocal(x.LocalType)).ToArray();
        if(slots[0].LocalIndex!=0)throw new NotSupportedException("Fuel stub locals");
        var source=PatchProcessor.GetOriginalInstructions(original,g);
        if(source.Count!=67||source.Any(x=>x.blocks.Count!=0)||source[0].opcode!=OpCodes.Ldarg_0||
            source[3].opcode!=OpCodes.Brtrue||source[8].opcode!=OpCodes.Ldarg_0||source[15].opcode!=OpCodes.Ldloc_0||
            source[27].opcode!=OpCodes.Callvirt||source[66].opcode!=OpCodes.Ret||
            !source[23].Calls(RouteMethod(CS,"get_CurrentFuelConsumption")))
            throw new NotSupportedException("Changed consumption order");
        var c=new List<CodeInstruction>();
        var job=g.DeclareLocal(typeof(VehicleJob));var read=g.DefineLabel();
        var proceed=g.DefineLabel();var done=g.DefineLabel();
        void Op(OpCode code,object? arg=null)=>c.Add(new CodeInstruction(code,arg));
        void Fetch()
        {
            Op(OpCodes.Ldarg_0);Op(OpCodes.Ldfld,RouteField(RouteP,"<Jobs>k__BackingField"));
            Op(OpCodes.Ldfld,RouteField(CS,"m_jobs"));
        }
        Op(OpCodes.Ldarg_0);Fetch();Op(OpCodes.Call,RouteMethod(RouteB,nameof(ReceiptHead)));
        Op(OpCodes.Dup);Op(OpCodes.Stloc,job);Op(OpCodes.Brtrue,read);
        Op(OpCodes.Ldc_I4_0);Op(OpCodes.Ret);
        source[0].labels.Add(read);
        c.AddRange(source.Take(3));
        Op(OpCodes.Brtrue,proceed);
        c.AddRange(source.Skip(8).Take(8));
        Op(OpCodes.Ldloc,job);Op(OpCodes.Callvirt,AccessTools.Method(typeof(VehicleJob),"get_CurrentFuelConsumption"));
        c.AddRange(source.Skip(27).Take(39));
        Op(OpCodes.Ldloc,job);c[c.Count-1].labels.AddRange(source[66].labels);c[c.Count-1].labels.Add(proceed);
        Fetch();Op(OpCodes.Call,RouteMethod(RouteB,nameof(ReceiptContinue)));Op(OpCodes.Brtrue,done);
        Op(OpCodes.Ldarg_0);Op(OpCodes.Call,RouteMethod(RouteP,"get_Jobs"));Op(OpCodes.Callvirt,RouteMethod(CS,"DoJob"));
        Op(OpCodes.Brtrue,done);
        Op(OpCodes.Ldarg_0);Op(OpCodes.Call,RouteMethod(RouteT,"tryGetJob"));
        Op(OpCodes.Ldc_I4_1);c[c.Count-1].labels.Add(done);Op(OpCodes.Ret);
        return c;
    }
}
