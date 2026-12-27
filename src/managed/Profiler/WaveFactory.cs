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
using Mafi.Core.Factory.Recipes;
using Mafi.Core.Maintenance;
using Mafi.Core.Notifications;
using Mafi.Core.Products;

namespace CoISimProfiler;

// Enter directly at the existing state commit when an ordinary machine is
// staying within a recipe or has a valid recipe-search cache. Never infer
// stability from a previous tick: every predicate uses the live world.
internal static class WaveFactory
{
    private static readonly Type T=typeof(Machine);
    private static readonly AccessTools.FieldRef<ElectricityConsumer,int> Without=
        AccessTools.FieldRefAccess<ElectricityConsumer,int>("m_ticksWithoutPower");
    private static readonly AccessTools.FieldRef<Machine,ProductivityCounter> Productivity=
        AccessTools.FieldRefAccess<Machine,ProductivityCounter>("m_productivityCounter");
    private static readonly AccessTools.StructFieldRef<ProductivityCounter,int> Left=
        AccessTools.StructFieldRefAccess<ProductivityCounter,int>("m_lastMonthCounter");
    private static readonly AccessTools.StructFieldRef<ProductivityCounterHistory.Data,ulong> Packed=
        AccessTools.StructFieldRefAccess<ProductivityCounterHistory.Data,ulong>("RawData");
    private static readonly AccessTools.FieldRef<Machine,bool> Cached=
        AccessTools.FieldRefAccess<Machine,bool>("m_hasNoNeedToSearchForRecipe");
    private static readonly AccessTools.FieldRef<Machine,bool> Empty=
        AccessTools.FieldRefAccess<Machine,bool>("m_allConnectedOutputsBuffersEmpty");
    private static readonly AccessTools.FieldRef<Machine,Option<ProductProto>> Haul=
        AccessTools.FieldRefAccess<Machine,Option<ProductProto>>("m_productInNeedOfTransport");
    private static long attempts, progress, waiting;
    internal static void Clear() => attempts=progress=waiting=0;
    internal static string Report() => $"factory_seen={attempts} factory_advance={progress} factory_wait={waiting}";
    internal static string Snapshot(LystMutableDuringIter<IEntityWithSimUpdate> entities)
    {
        ulong sig=14695981039346656037UL;
        void Add(long v)=>sig=unchecked((sig^(ulong)v)*1099511628211UL);
        for(int i=0;i<entities.Count;++i)
        {
            if(!(entities[i] is Machine m) || m.IsDestroyed) continue;
            Add(m.Id.Value); Add((int)m.CurrentState); Add(m.RecipeProductionTicks.Ticks);
            Add(m.IsBoosted?1:0); Add(Cached(m)?1:0); Add(Empty(m)?1:0);
            Add(Haul(m).ValueOrNull?.SlimId.Value??-1);
            ref var counter=ref Productivity(m);
            var month=counter.OngoingMonthlyData;
            Add((long)Packed(ref month)); Add(Left(ref counter));
        }
        return "factory_sig="+sig.ToString("x16");
    }

    // CanConsume(false) on this specific consumer would set a zero counter
    // to zero and leave the inactive notification alone. TryConsume remains
    // after animation in the game's original position.
    private static bool Stable(Machine m,IElectricityConsumer? client,Percent speed)
    {
        ++attempts;
        if((m.GetType()!=T && !DeviceSchedule.Admit(m)) || speed!=Percent.Hundred ||
           !(m.Maintenance is EntityMaintenanceProvider maintenance) ||
           maintenance.GetType()!=typeof(EntityMaintenanceProvider) || maintenance.Status.IsBroken)
            return false;
        if(client==null) return true;
        return client is ElectricityConsumer c && c.GetType()==typeof(ElectricityConsumer) &&
               c.PowerCharged.Value>=c.PowerRequired.Value && !c.NotEnoughPower &&
               !c.IsSurplusConsumer && Without(c)==0;
    }

    private static readonly bool B640=T.Module.ModuleVersionId==new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b");
    internal static void Install(Harmony h)
    {
        var method=AccessTools.DeclaredMethod(T,"SimUpdateInternal");
        if(!B640 && T.Module.ModuleVersionId!=new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") ||
           typeof(Percent).Module.ModuleVersionId!=new Guid(B640?"a4be5082-9eed-4128-bbc6-9c972a78470b":"2c132948-f4e2-4192-b4d6-d42c4bb52b19") ||
           method.GetMethodBody()?.GetILAsByteArray()?.Length!=(B640?970:958) || Harmony.GetPatchInfo(method)?.Owners.Count>0)
            throw new NotSupportedException("Unexpected machine update");
        foreach(int token in B640?
            new[]{0x88da,0x88dc,0x88df,0x8908,0x8916,0x8917,0x8f57,0x8acf,0x8ad2,0x7753,0x700f,0x7010,0x7027,0x7029}:
            new[]{0x7ebc,0x7ebe,0x7ec1,0x7ee7,0x7ef5,0x7ef6,0x851f,0x80a9,0x80ac,0x6dde,0x66ca,0x66cb,0x66e2,0x66e4})
        {
            var m=T.Module.ResolveMethod(0x06000000|token)!;
            if(Harmony.GetPatchInfo(m)?.Owners.Count>0)
                throw new NotSupportedException("Modified factory helper "+m);
            // Only inspect bypassed dependencies. Recipe selection, actual
            // sends, statistics, animation and consumption still run stock.
            if(token==(B640?0x88df:0x7ec1)) continue;
            foreach(var ins in PatchProcessor.GetOriginalInstructions(m))
                // Log.Error in a bad speed or uninitialized-notification
                // branch is unreachable after Stable and the inactive checks.
                if(ins.operand is MethodInfo child && child.DeclaringType!=typeof(Log) &&
                   Harmony.GetPatchInfo(child)?.Owners.Count>0)
                    throw new NotSupportedException("Modified machine dependency "+child);
        }
        Clear();
        h.Patch(method,transpiler:new HarmonyMethod(typeof(WaveFactory),nameof(Rewrite)));
    }

    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var original=instructions.ToList();
        int resume=original.FindIndex(c=>c.Calls(AccessTools.DeclaredMethod(T,"updateWorkOnRecipes")))+2;
        if(resume!=(B640?169:165) || original.Count!=(B640?291:287) || original[resume].opcode!=OpCodes.Ldloc_1 ||
           original[resume-1].opcode!=OpCodes.Stloc_1 || original[resume-3].opcode!=OpCodes.Ldloca_S ||
           !(original[resume-3].operand is LocalBuilder b) || b.LocalIndex!=2 || b.LocalType!=typeof(bool))
            throw new InvalidProgramException("Recipe continuation changed");
        var slow=generator.DefineLabel();
        var idle=generator.DefineLabel();
        var ready=generator.DefineLabel();
        var commit=generator.DefineLabel();
        var result=AccessTools.Field(T,"m_recipeResult");
        var tick=AccessTools.Field(typeof(Duration),"Ticks");
        var code=new List<CodeInstruction>();
        void I(OpCode op,object? value=null)=>code.Add(new CodeInstruction(op,value));
        void Mark(Label label)=>code.Add(new CodeInstruction(OpCodes.Nop).WithLabels(label));
        void Field(string name,bool addr=false)
        {
            I(OpCodes.Ldarg_0);
            I(addr?OpCodes.Ldflda:OpCodes.Ldfld,AccessTools.Field(T,name));
        }
        void Option(string name)
        {
            Field(name,true);
            I(OpCodes.Ldfld,AccessTools.Field(AccessTools.Field(T,name).FieldType,"Value"));
        }
        void RejectIf(string name) { Field(name); I(OpCodes.Brtrue,slow); }
        void DurationField(string name,bool addr=false)
        {
            I(OpCodes.Ldarg_0);
            I(OpCodes.Ldflda,result);
            I(OpCodes.Ldflda,AccessTools.Field(result.FieldType,name));
            if(!addr) I(OpCodes.Ldfld,tick);
        }
        void Increment(string name)
        {
            var counter=AccessTools.Field(typeof(WaveFactory),name);
            I(OpCodes.Ldsfld,counter); I(OpCodes.Ldc_I4_1); I(OpCodes.Conv_I8); I(OpCodes.Add); I(OpCodes.Stsfld,counter);
        }
        // There are no state writes on any edge into the original method.
        var usual=generator.DefineLabel();
        var waited=generator.DefineLabel();
        I(OpCodes.Ldarg_0); I(OpCodes.Call,AccessTools.DeclaredMethod(typeof(FluxInline.Mill),nameof(FluxInline.Mill.Tick)));
        I(OpCodes.Dup); I(OpCodes.Brfalse,usual);
        // Preserve the live send and original per-category statistics IL.
        // A callback may mutate the owner's state or invalidate the lease.
        var sends=original.Select((op,i)=>(op,i)).Where(p=>p.op.Calls(AccessTools.DeclaredMethod(T,"sendOutputs")))
            .Select(p=>p.i-1).ToArray();
        if(sends.Length!=2 || sends.Any(i=>i<1 || original[i].opcode!=OpCodes.Ldarg_0))
            throw new InvalidProgramException("Machine send continuations changed");
        for(int k=0;k<3;k++)
        {
            var nextKind=generator.DefineLabel();
            I(OpCodes.Dup); I(OpCodes.Ldc_I4,k+3); I(OpCodes.Bne_Un,nextKind);
            I(OpCodes.Pop);
            I(OpCodes.Call,AccessTools.DeclaredMethod(typeof(FactoryDrive),k==1?nameof(FactoryDrive.CountWait):nameof(FactoryDrive.CountWork)));
            if(k==0) I(OpCodes.Ret);
            else
            {
                if(k==1) { Field("<CurrentState>k__BackingField"); I(OpCodes.Stloc_1); }
                var send=generator.DefineLabel();
                original[sends[k-1]].labels.Add(send);
                I(OpCodes.Br,send);
            }
            Mark(nextKind);
        }
        I(OpCodes.Ldc_I4_1); I(OpCodes.Beq,waited);
        I(OpCodes.Ldc_I4_S,(sbyte)10); I(OpCodes.Stloc_1); I(OpCodes.Br,ready);
        Mark(waited);
        I(OpCodes.Call,AccessTools.DeclaredMethod(typeof(FactoryDrive),nameof(FactoryDrive.CountWait)));
        I(OpCodes.Ret);
        Mark(usual); I(OpCodes.Pop);
        I(OpCodes.Ldarg_0); I(OpCodes.Call,AccessTools.PropertyGetter(typeof(Entity),"IsEnabled")); I(OpCodes.Brfalse,slow);
        Field("<Mafi.Core.Population.IEntityWithWorkers.HasWorkersCached>k__BackingField"); I(OpCodes.Brfalse,slow);
        RejectIf("<IsBoostRequested>k__BackingField"); RejectIf("<IsBoosted>k__BackingField");
        Field("m_assignedRecipesCount"); I(OpCodes.Brfalse,slow);
        Option("m_computingConsumer"); I(OpCodes.Brtrue,slow);
        Option("m_productInNeedOfTransport"); I(OpCodes.Brtrue,slow);
        Field("m_noRecipeSelectedNotif",true); I(OpCodes.Call,AccessTools.PropertyGetter(typeof(EntityNotificator),"IsActive")); I(OpCodes.Brtrue,slow);
        Field("m_needsTransportNotif",true); I(OpCodes.Call,AccessTools.PropertyGetter(typeof(EntityNotificatorWithProtoParam),"IsActive")); I(OpCodes.Brtrue,slow);
        I(OpCodes.Ldarg_0); Option("m_electricityConsumer"); Field("m_speedFactorSecondary");
        I(OpCodes.Call,AccessTools.DeclaredMethod(typeof(WaveFactory),nameof(Stable))); I(OpCodes.Brfalse,slow);
        Field("m_recipeResult",true);
        I(OpCodes.Ldflda,AccessTools.Field(result.FieldType,"<Recipe>k__BackingField"));
        I(OpCodes.Ldfld,AccessTools.Field(typeof(Option<RecipeProto>),"Value")); I(OpCodes.Brfalse,idle);
        // Only advance strictly inside this recipe. The last tick has real
        // output, recycling, power-change and notification side effects.
        var next=generator.DeclareLocal(typeof(int));
        DurationField("DurationDone"); I(OpCodes.Ldc_I4_1); I(OpCodes.Add); I(OpCodes.Stloc,next);
        I(OpCodes.Ldloc,next); I(OpCodes.Ldc_I4_1); I(OpCodes.Blt,slow);
        I(OpCodes.Ldloc,next); DurationField("Duration"); I(OpCodes.Bge,slow);
        DurationField("DurationDone",true); I(OpCodes.Ldloc,next);
        I(OpCodes.Newobj,AccessTools.Constructor(typeof(Duration),new[]{typeof(int)})); I(OpCodes.Stobj,typeof(Duration));
        Increment(nameof(progress));
        I(OpCodes.Ldc_I4_S,(sbyte)10); I(OpCodes.Stloc_1); I(OpCodes.Br,ready);
        Mark(idle);
        Field("m_hasNoNeedToSearchForRecipe"); I(OpCodes.Brfalse,slow);
        Field("m_recipesFast",true);
        I(OpCodes.Ldfld,AccessTools.Field(AccessTools.Field(T,"m_recipesFast").FieldType,"<Count>k__BackingField"));
        I(OpCodes.Ldc_I4_0); I(OpCodes.Ble,slow);
        Field("m_statusWhenNoNeedForRecipe"); I(OpCodes.Stloc_1); Increment(nameof(waiting));
        Mark(ready);
        FactoryDrive.Emit(code,original,generator);
        I(OpCodes.Ldc_I4_0); I(OpCodes.Stloc_2); I(OpCodes.Br,commit);
        original[0].labels.Add(slow); original[resume].labels.Add(commit);
        code.AddRange(original);
        return code;
    }
}
