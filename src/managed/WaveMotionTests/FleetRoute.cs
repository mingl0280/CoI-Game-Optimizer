using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using CoISimProfiler;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.PathFinding;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.Trucks;

// One ordered, current-frame route executor. Both the truck status branch
// and the generic vehicle state path join it at the same point. A successful
// visit consumes one worker slot, checks the live goal, updates the terrain
// segment, drives and commits the old tile exactly once before running the
// ground and fuel/job continuations. Nothing is replayed on a retry.
internal sealed partial class FleetBridge
{
    private sealed class RouteMetrics
    {
        internal int Entered,Pop,Read,Commit,Miss,Retry;
        internal readonly int[] Gate=new int[16];
    }
    private RouteMetrics? routeMetrics;
    internal static string RouteReport()
    {
        var p=timeline?.routeMetrics;
        return p==null?"path_exec=0":$"path_exec={p.Entered} path_ready={p.Read} path_pop={p.Pop} "+
            $"path_commit={p.Commit} path_late={p.Miss} path_retry={p.Retry} path_gate={string.Join(",",p.Gate)}";
    }
    private static readonly Type RouteP=typeof(PathFindingEntity),RouteD=typeof(DrivingEntity),
        RouteT=typeof(Truck),RouteB=typeof(FleetBridge);
    private static MethodInfo RouteMethod(Type t,string name)=>AccessTools.DeclaredMethod(t,name)??throw new MissingMethodException(t.Name,name);
    private static FieldInfo RouteField(Type t,string name)=>AccessTools.Field(t,name)??throw new MissingFieldException(t.Name,name);
    internal static void InstallRouteSchedule(Harmony h,bool diagnose=false)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline before RouteSchedule");
        if(b.runner!=0 || b.routeMetrics!=null)throw new InvalidOperationException("RouteSchedule already active");
        void Check(Type t,string name,params Type[] allowed)
        {
            var m=RouteMethod(t,name);
            var p=Harmony.GetPatchInfo(m);
            if(p!=null && (p.Prefixes.Count!=0 || p.Postfixes.Count!=0 || p.Finalizers.Count!=0 ||
                p.Transpilers.Any(patch=>!allowed.Contains(patch.PatchMethod.DeclaringType))))
                throw new NotSupportedException("External modification at "+t.Name+"."+name);
        }
        Check(RouteP,"SimUpdateInternal");
        Check(RouteP,"handleDrivingToDestination",RouteB);
        Check(RouteP,"handleState");Check(RouteP,"maintainDrivingTargetFromPath");
        Check(RouteP,"get_PfState");Check(RouteP,"set_PfState");
        Check(RouteD,"ShouldGetNextTarget");Check(RouteD,"reachedGoal");
        Check(RouteD,"get_CurrentOrLastDrivingTarget");
        Check(RouteD,"SimUpdateInternal",RouteB);
        Check(typeof(SmoothDriver),"get_DistanceToFullStop");
        Check(RouteT,"SimUpdateInternal",typeof(FleetDispatch),typeof(FleetJobs),typeof(FleetRelay));
        var status=Harmony.GetPatchInfo(RouteMethod(RouteT,"SimUpdateInternal"));
        if(status==null || !status.Transpilers.Any(p=>p.PatchMethod.DeclaringType==typeof(FleetDispatch) &&
            p.PatchMethod.Name=="Status"))throw new NotSupportedException("Install Dispatch Ground before RouteSchedule");
        b.routeMetrics=new RouteMetrics();
        void Patch(Type t,string name,string via)=>h.Patch(RouteMethod(t,name),
            transpiler:new HarmonyMethod(RouteB,via){priority=Priority.VeryLow});
        Patch(RouteB,nameof(ExecuteRoute),nameof(CompileRoute));
        Patch(RouteP,"SimUpdateInternal",nameof(JoinRoute));
        Patch(RouteT,"SimUpdateInternal",nameof(JoinRoute));
        if(diagnose)Patch(RouteT,"SimUpdateInternal",nameof(CountRouteGates));
    }
    private static readonly AccessTools.FieldRef<PathFindingEntity,VehicleJobsSequence> RouteJobs=
        Field<PathFindingEntity,VehicleJobsSequence>("<Jobs>k__BackingField");
    private static readonly AccessTools.FieldRef<VehicleJobsSequence,Mafi.Collections.Queueue<VehicleJob>> RouteQueue=
        Field<VehicleJobsSequence,Mafi.Collections.Queueue<VehicleJob>>("m_jobs");
    private static void Declined(Truck v,int stage)
    {
        var b=active;
        if(b==null || b.used>=b.count || !ReferenceEquals(v,b.trucks[b.used]) || b.slots[b.used]<0)return;
        var g=b.routeMetrics!.Gate;
        ++g[stage];
        if(stage!=0)return;
        if(v.NavigationFailedStreak!=0){++g[8];return;}
        var jobs=RouteQueue(RouteJobs(v));
        if(jobs.IsEmpty){++g[9];return;}
        var first=jobs.First;
        if(first is VehicleQueueJob<Truck>)++g[10];
        else if(first is NavigateToJob)++g[11];
        else if(first is ChainedNavigationJob)++g[12];
        else if(first is DumpingJob)++g[13];
        else ++g[14];
    }
    private static IEnumerable<CodeInstruction> CountRouteGates(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        int site=c.FindIndex(x=>x.operand is MethodInfo m && m.DeclaringType==typeof(FleetDispatch) && m.Name=="Traveling");
        if(site<0)return c;
        var keep=(Label)c[site+1].operand;
        int target=c.FindIndex(x=>x.labels.Contains(keep));
        var block=new List<CodeInstruction>();
        int gate=0;
        for(int i=site+1;i<target;++i)
        {
            if(!(c[i].operand is Label to) || !to.Equals(keep))continue;
            var rejected=generator.DefineLabel();c[i].operand=rejected;
            block.Add(new CodeInstruction(OpCodes.Ldarg_0).WithLabels(rejected));
            block.Add(new CodeInstruction(OpCodes.Ldc_I4,gate++));
            block.Add(CodeInstruction.Call(RouteB,nameof(Declined)));
            block.Add(new CodeInstruction(OpCodes.Br,keep));
        }
        if(gate!=8 || c[target-1].opcode!=OpCodes.Br)
            throw new NotSupportedException("Status gate layout");
        c.InsertRange(target,block);
        return c;
    }
    private static IEnumerable<CodeInstruction> JoinRoute(IEnumerable<CodeInstruction> instructions,
        MethodBase original,ILGenerator generator)
    {
        var c=instructions.ToList();
        bool truck=original.DeclaringType==RouteT;
        int dest=c.FindIndex(o=>o.Calls(RouteMethod(RouteP,truck?"handleDrivingToDestination":"handleState")));
        // On unpatch, Dispatch.Status may already be gone.
        if(dest<0 && truck)return c;
        if(dest<2 || c[dest-2].opcode!=OpCodes.Ldarg_0 || c[dest-1].opcode!=OpCodes.Ldarg_0 ||
            !c[dest+1].Calls(RouteMethod(RouteP,"set_PfState")) || c[dest+2].opcode!=OpCodes.Ldarg_0 ||
            !c[dest+3].Calls(RouteMethod(RouteD,"SimUpdateInternal")))
            throw new NotSupportedException("Vehicle route caller changed");
        var next=generator.DefineLabel();c[dest+4].labels.Add(next);
        c.InsertRange(dest-2,new[]{new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[dest-2]),
            new CodeInstruction(OpCodes.Call,RouteMethod(RouteB,nameof(ExecuteRoute))),
            new CodeInstruction(OpCodes.Brtrue,next)});
        return c;
    }
    private static int LookupRoute(PathFindingEntity v)
    {
        var b=active;
        if(b==null || b.used>=b.count || !ReferenceEquals(v,b.trucks[b.used]))return -1;
        int i=b.slots[b.used];
        if(i<0)return -1;
        var m=b.routeMetrics!;
        ++m.Entered;
        if(!b.kernel.IsDone(i)){++m.Miss;return -1;}
        ref var a=ref b.kernel.Outputs[i];
        if(!a.Ready || !Ordinary((Truck)v))return -1;
        ref var p=ref b.kernel.Inputs[i];
        var engine=Motor(v);
        ref var t=ref b.kernel.Fleet[i];
        if(v.Position2f!=p.Start || v.CurrentOrLastDrivingTarget!=p.Goal || engine.Speed!=p.Speed ||
           Brake(engine)!=t.Brake || v.Prototype.EntitySize.X.HalfFast!=t.HalfSize)return -1;
        var path=Segment(v);
        if(!path.HasValue || (a.Pop && path.Value.PathRawReversed.IsEmpty))return -1;
        ++m.Read;
        if(a.Pop)++m.Pop;
        return (i<<1)|(a.Pop?1:0);
    }

    // The original live path checker may invoke a third-party goal or retry.
    // Recheck the roster and controller at the driver boundary. If a world
    // change invalidates the numeric pair, suppress that slot and call the
    // ordinary driver only, without repeating waypoint or goal callbacks.
    private static bool DriveSlot(PathFindingEntity entity,int encoded)
    {
        var b=active!;
        int index=b.used,slot=encoded>>1;
        if(index>=b.count || b.slots[index]!=slot || !ReferenceEquals(b.trucks[index],entity))return false;
        var truck=(Truck)entity;
        if(truck.PfState!=PathFindingEntityState.DrivingToDestination)
        {
            ++b.routeMetrics!.Retry;
            return false;
        }
        b.slots[index]=-1;
        b.observed![index]=truck;
        b.used=index+1;
        if(!b.Commit(truck,slot))
        {
            b.used=index;
            b.observed[index]=null!;
            return false;
        }
        ++b.routeMetrics!.Commit;
        return true;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ExecuteRoute(PathFindingEntity vehicle)=>throw new NotSupportedException("Route not installed");

    private static IEnumerable<CodeInstruction> CompileRoute(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var nav=RouteMethod(RouteP,"handleDrivingToDestination");
        var drive=RouteMethod(RouteD,"SimUpdateInternal");
        var p=PatchProcessor.GetOriginalInstructions(nav,generator);
        var d=PatchProcessor.GetOriginalInstructions(drive,generator);
        if(p.Count!=165 || d.Count!=78 || (p[18].operand as MethodInfo)?.Name!="maintainDrivingTargetFromPath" ||
            p[19].opcode!=OpCodes.Brtrue || !p[103].labels.Contains((Label)p[19].operand) ||
            (p[120].operand as MethodInfo)?.Name!="IsGoalValid" || (p[123].operand as MethodInfo)?.Name!="checkPathValid" ||
            d[39].opcode!=OpCodes.Ldarg_0 || (d[40].operand as FieldInfo)?.Name!="m_state" ||
            (d[76].operand as MethodInfo)?.DeclaringType!=typeof(DynamicGroundEntity) ||
            p.Any(o=>o.blocks.Count>0) || d.Any(o=>o.blocks.Count>0))
            throw new NotSupportedException("Controller layout changed");
        var code=new List<CodeInstruction>();
        void Emit(OpCode op,object? arg=null)=>code.Add(new CodeInstruction(op,arg));
        void This()=>Emit(OpCodes.Ldarg_0);
        void Call(Type type,string name)=>Emit(OpCodes.Call,RouteMethod(type,name));
        void Mark(Label label)=>code[code.Count-1].labels.Add(label);
        var row=generator.DeclareLocal(typeof(int));
        var state=generator.DeclareLocal(typeof(PathFindingEntityState));
        var miss=generator.DefineLabel();var found=generator.DefineLabel();var done=generator.DefineLabel();
        var native=generator.DefineLabel();
        var navLocals=nav.GetMethodBody()!.LocalVariables.Select(v=>generator.DeclareLocal(v.LocalType)).ToArray();
        var driveLocals=drive.GetMethodBody()!.LocalVariables.Select(v=>generator.DeclareLocal(v.LocalType)).ToArray();
        int navBase=((LocalVariableInfo)p[17].operand).LocalIndex;
        int driveBase=((LocalVariableInfo)d[60].operand).LocalIndex-1;
        CodeInstruction Local(CodeInstruction op,LocalBuilder[] locals)
        {
            var k=op.opcode;
            bool load=k==OpCodes.Ldloc_0 || k==OpCodes.Ldloc_1 || k==OpCodes.Ldloc_2 || k==OpCodes.Ldloc_3;
            bool store=k==OpCodes.Stloc_0 || k==OpCodes.Stloc_1 || k==OpCodes.Stloc_2 || k==OpCodes.Stloc_3;
            if(load || store)
                return new CodeInstruction(load?OpCodes.Ldloc:OpCodes.Stloc,locals[k.Value-(load?OpCodes.Ldloc_0:OpCodes.Stloc_0).Value]).MoveLabelsFrom(op);
            if(k==OpCodes.Ldloc_S || k==OpCodes.Ldloc || k==OpCodes.Ldloca_S || k==OpCodes.Ldloca ||
               k==OpCodes.Stloc || k==OpCodes.Stloc_S)
            {
                var original=(LocalVariableInfo)op.operand;
                int index=original.LocalIndex-(ReferenceEquals(locals,navLocals)?navBase:driveBase);
                if((uint)index>=(uint)locals.Length || locals[index].LocalType!=original.LocalType)
                    throw new NotSupportedException("Changed route local");
                return new CodeInstruction(k==OpCodes.Ldloc_S?OpCodes.Ldloc:k==OpCodes.Ldloca_S?OpCodes.Ldloca:
                    k==OpCodes.Stloc_S?OpCodes.Stloc:k,locals[index]).MoveLabelsFrom(op);
            }
            return op;
        }

        This();Call(RouteB,nameof(LookupRoute));Emit(OpCodes.Stloc,row);
        Emit(OpCodes.Ldloc,row);Emit(OpCodes.Ldc_I4_0);Emit(OpCodes.Blt,miss);
        var ship=RouteField(RouteP,"m_currentShipPathSegment");
        This();Emit(OpCodes.Ldflda,ship);Call(ship.FieldType,"get_HasValue");Emit(OpCodes.Brtrue,miss);
        // Keep the stock assertions, including PfTask.IsFinished.
        for(int i=0;i<16;i++)code.Add(Local(p[i],navLocals));
        Emit(OpCodes.Ldloc,row);Emit(OpCodes.Ldc_I4_1);Emit(OpCodes.And);Emit(OpCodes.Brfalse,p[19].operand);
        var segment=RouteField(RouteP,"m_currentTerrainPathSegment");
        This();This();Emit(OpCodes.Ldflda,segment);Emit(OpCodes.Ldfld,RouteField(segment.FieldType,"Value"));
        Call(RouteP,"continueDrivingOnTerrain");
        for(int i=103;i<p.Count;i++)
        {
            var op=p[i];
            if(op.opcode==OpCodes.Ret)code.Add(new CodeInstruction(OpCodes.Br,found).MoveLabelsFrom(op));
            else code.Add(Local(op,navLocals));
        }
        Emit(OpCodes.Stloc,state);Mark(found);This();Emit(OpCodes.Ldloc,state);Call(RouteP,"set_PfState");
        This();Emit(OpCodes.Ldloc,row);Call(RouteB,nameof(DriveSlot));Emit(OpCodes.Brfalse,native);
        Emit(OpCodes.Ldc_I4,(int)DrivingState.DrivingForwards);Emit(OpCodes.Stloc,driveLocals[0]);
        for(int i=39;i<d.Count-1;i++)code.Add(Local(d[i],driveLocals));
        Emit(OpCodes.Br,done);
        This();Mark(native);Call(RouteD,"SimUpdateInternal");
        Emit(OpCodes.Ldc_I4_1);Mark(done);Emit(OpCodes.Ret);
        Emit(OpCodes.Ldc_I4_0);Mark(miss);Emit(OpCodes.Ret);
        return code;
    }
}
