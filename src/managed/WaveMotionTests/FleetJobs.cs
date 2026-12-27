using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Vehicles;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.Trucks;
using Line=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Vehicles.Trucks.Truck>;
using Jobs=Mafi.Collections.Queueue<Mafi.Core.Vehicles.Jobs.VehicleJob>;

namespace CoISimProfiler;

// b640. Keep queue target resolution live and preserve all original job
// completion, cancellation and removal logic, including the deadline tail.
// This only specializes the truck queue's navigation phase. Never patches
// generic native methods, which may be shared with other vehicle types.
internal static class FleetJobs
{
    private static int engines,productive,queued,active;
    private static readonly Type V=typeof(Vehicle),T=typeof(Truck),P=typeof(PathFindingEntity),
        S=typeof(VehicleJobsSequence),L=typeof(Line),B=typeof(VehicleJob),H=typeof(RobustNavHelper);
    private static MethodInfo Method(Type t,string n)=>AccessTools.DeclaredMethod(t,n)??throw new MissingMethodException(t.Name,n);
    private static FieldInfo Field(Type t,string n)=>AccessTools.Field(t,n)??throw new MissingFieldException(t.Name,n);
    private static void Require(Type t,params string[] methods)
    {
        foreach(string n in methods)
        {
            var method=Method(t,n);
            if(Harmony.GetPatchInfo(method)?.Owners.Count>0)throw new NotSupportedException("Patched "+t.Name+"."+n);
        }
    }
    internal static string Report()=>$"fj_engine={engines} fj_productivity={productive} fj_queue={queued} fj_active={active}";
    internal static void Reset()=>engines=productive=queued=active=0;
    internal static void Install(Harmony h,int mode=3)
    {
        engines=productive=queued=active=0;
        if(T.Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b") ||
           (mode&~3)!=0 || mode==0)throw new NotSupportedException("Unsupported FleetJobs build");
        if((mode&1)!=0)
        {
            Require(P,"get_IsEngineIdle","get_Jobs","get_HasTrueJob");
            Require(S,"get_ContainsTrueJob","ContainsJobOfType");
            Require(typeof(Jobs),"get_IsEmpty","get_Count","get_Item","GetEnumerator");
        }
        if((mode&2)!=0)
        {
            Require(B,"DoJob");
            Require(L,"DoJobInternal","handleNavigation");
            Require(H,"StepNavigation","handleNavigationState","get_IsNavigating","get_TaskToInject");
            Require(P,"get_IsNavigating","get_PfState");
        }
        if((mode&1)!=0)
        {
            h.Patch(Method(V,"SimUpdateInternal"),transpiler:new HarmonyMethod(typeof(FleetJobs),nameof(Engine)));
            h.Patch(Method(T,"SimUpdateInternal"),transpiler:new HarmonyMethod(typeof(FleetJobs),nameof(Productivity)));
        }
        if((mode&2)!=0)
            h.Patch(Method(B,"DoJob"),transpiler:new HarmonyMethod(typeof(FleetJobs),nameof(Navigation)));
    }
    private static bool HasRefuel(Jobs jobs)
    {
        ++productive;
        int n=jobs.Count;
        for(int i=0;i<n;++i)if(jobs[i] is RefuelSelfJob)return true;
        return false;
    }
    private static bool IsIdle(Vehicle vehicle,Jobs jobs)
    {
        ++engines;
        int n=jobs.Count;
        for(int i=0;i<n;++i)if(jobs[i].IsTrueJob)return false;
        return vehicle.Speed.IsZero;
    }
    private static IEnumerable<CodeInstruction> Engine(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        var index=c.FindIndex(x=>x.Calls(Method(P,"get_IsEngineIdle")));
        if(index<0 || c[index].labels.Count!=0)throw new NotSupportedException("Idle state site");
        c[index]=new CodeInstruction(OpCodes.Call,Method(typeof(FleetJobs),nameof(IsIdle)));
        c.InsertRange(index,new[]{
            new CodeInstruction(OpCodes.Dup),new CodeInstruction(OpCodes.Ldfld,Field(P,"<Jobs>k__BackingField")),
            new CodeInstruction(OpCodes.Ldfld,Field(S,"m_jobs"))});
        return c;
    }
    private static IEnumerable<CodeInstruction> Productivity(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        var index=c.FindIndex(x=>x.operand is MethodInfo method && method.DeclaringType==S &&
            method.Name=="ContainsJobOfType" && method.GetGenericArguments().Single()==typeof(RefuelSelfJob));
        if(index<0 || c[index].labels.Count!=0)throw new NotSupportedException("Truck productivity site");
        c[index]=new CodeInstruction(OpCodes.Call,Method(typeof(FleetJobs),nameof(HasRefuel)));
        c.Insert(index,new CodeInstruction(OpCodes.Ldfld,Field(S,"m_jobs")));
        return c;
    }
    private static IEnumerable<CodeInstruction> Navigation(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        var run=PatchProcessor.GetOriginalInstructions(Method(L,"handleNavigation"),generator);
        if(c.Count!=54 || !c[19].Calls(Method(B,"DoJobInternal")) || c[18].opcode!=OpCodes.Ldarg_0 ||
           c[19].labels.Count>0 || run.Count!=52 || !run[1].Calls(Method(L,"navigateToEntityFormLine")) ||
           !run[7].Calls(Method(H,"StepNavigation")) || run[22].labels.Count==0 ||
           run.Any(op=>op.blocks.Count>0))throw new NotSupportedException("Unexpected b640 queue dispatcher");
        var line=generator.DeclareLocal(L);
        var nav=generator.DeclareLocal(H);
        var owner=generator.DeclareLocal(typeof(Option<Vehicle>));
        var phase=generator.DeclareLocal(Field(L,"m_state").FieldType);
        var valid=generator.DeclareLocal(typeof(bool));
        var result=generator.DeclareLocal(Method(H,"StepNavigation").ReturnType);
        var normal=generator.DefineLabel();
        var commit=generator.DefineLabel();
        var call=generator.DefineLabel();
        var done=generator.DefineLabel();
        var block=new List<CodeInstruction>();
        void Op(OpCode op,object? arg=null)=>block.Add(new CodeInstruction(op,arg));
        void Count(string name)
        {
            var f=Field(typeof(FleetJobs),name);
            Op(OpCodes.Ldsfld,f);Op(OpCodes.Ldc_I4_1);Op(OpCodes.Add);Op(OpCodes.Stsfld,f);
        }
        Op(OpCodes.Ldarg_0);Op(OpCodes.Isinst,L);Op(OpCodes.Dup);Op(OpCodes.Stloc,line);Op(OpCodes.Brfalse,normal);
        Op(OpCodes.Ldloc,line);Op(OpCodes.Call,Method(typeof(object),"GetType"));Op(OpCodes.Ldtoken,L);
        Op(OpCodes.Call,Method(typeof(Type),"GetTypeFromHandle"));Op(OpCodes.Bne_Un,normal);
        Op(OpCodes.Ldloc,line);Op(OpCodes.Ldfld,Field(L,"m_state"));Op(OpCodes.Ldc_I4_1);Op(OpCodes.Bne_Un,normal);
        Count(nameof(queued));
        for(int i=0;i<run.Count;++i)
        {
            var instruction=run[i];
            var code=instruction.opcode;
            if(i==7)
            {
                // navigateToEntityFormLine already re-evaluated the queue's
                // live wait target and real navigation goal. A started,
                // still-running helper in its first phase and with no pending
                // injected task stays in phase zero and returns Running.
                Op(OpCodes.Stloc,nav);block[block.Count-1].MoveLabelsFrom(instruction);
                Op(OpCodes.Ldloc,nav);Op(OpCodes.Ldfld,Field(H,"m_state"));Op(OpCodes.Brtrue,call);
                Op(OpCodes.Ldloc,nav);Op(OpCodes.Ldfld,Field(H,"m_navStarted"));Op(OpCodes.Brfalse,call);
                var task=Field(H,"<TaskToInject>k__BackingField");
                Op(OpCodes.Ldloc,nav);Op(OpCodes.Ldflda,task);Op(OpCodes.Call,Method(task.FieldType,"get_HasValue"));
                Op(OpCodes.Brtrue,call);
                Op(OpCodes.Ldloc,nav);Op(OpCodes.Ldfld,Field(H,"m_vehicle"));Op(OpCodes.Stloc,owner);
                Op(OpCodes.Ldloca,owner);Op(OpCodes.Call,Method(typeof(Option<Vehicle>),"get_ValueOrNull"));
                Op(OpCodes.Brfalse,call);
                Op(OpCodes.Ldloca,owner);Op(OpCodes.Call,Method(typeof(Option<Vehicle>),"get_ValueOrNull"));
                Op(OpCodes.Call,Method(P,"get_IsNavigating"));Op(OpCodes.Brfalse,call);
                Count(nameof(active));Op(OpCodes.Ldc_I4_1);Op(OpCodes.Br,commit);
                Op(OpCodes.Ldloc,nav);block[block.Count-1].labels.Add(call);
            }
            if(code==OpCodes.Ldarg_0)instruction=new CodeInstruction(OpCodes.Ldloc,line).MoveLabelsFrom(instruction);
            else if(code==OpCodes.Stloc_0 || code==OpCodes.Ldloc_0 || code==OpCodes.Ldloc_1 || code==OpCodes.Stloc_1)
                instruction=new CodeInstruction(code==OpCodes.Ldloc_0 || code==OpCodes.Ldloc_1 ? OpCodes.Ldloc:OpCodes.Stloc,
                    code==OpCodes.Ldloc_0 || code==OpCodes.Stloc_0 ? valid:result).MoveLabelsFrom(instruction);
            else if(code==OpCodes.Ret)instruction=new CodeInstruction(OpCodes.Br,commit).MoveLabelsFrom(instruction);
            block.Add(instruction);
        }
        Op(OpCodes.Stloc,phase);block[block.Count-1].labels.Add(commit);
        Op(OpCodes.Ldloc,line);Op(OpCodes.Ldloc,phase);Op(OpCodes.Stfld,Field(L,"m_state"));
        // Failure resumes at DoJobInternal's common failed-state path. All
        // other phases return true and run the original cancellation tail.
        Op(OpCodes.Ldloc,phase);Op(OpCodes.Ldc_I4_4);Op(OpCodes.Beq,normal);
        Op(OpCodes.Ldc_I4_1);Op(OpCodes.Br,done);
        block[0].MoveLabelsFrom(c[18]);c[18].labels.Add(normal);c[20].labels.Add(done);
        c.InsertRange(18,block);
        return c;
    }
}
