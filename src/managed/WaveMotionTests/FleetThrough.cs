using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using CoISimProfiler;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Entities.Static;
using Mafi.Core.Notifications;
using Mafi.Core.PathFinding;
using Mafi.Core.PathFinding.Goals;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.Trucks;
using Dock=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Entities.Dynamic.Vehicle>;
using Line=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Vehicles.Trucks.Truck>;

// One live admission and one write for a healthy, non-arriving truck.
// The first external continuation is always the stock ground update.
// Nothing computed here can be reused past that continuation.
internal sealed partial class FleetBridge
{
    private sealed class ThroughState
    {
        internal int Seen,Travel,Healthy,Map,Commit,Pop;
        internal RelTile1f Tolerance;
        internal Fix64 Distance;
        internal readonly Type?[] Stations;
        internal ThroughState(int size)=>Stations=new Type?[size];
    }
    private ThroughState? through;
    internal static string ThroughReport()
    {
        var q=timeline?.through;
        return q==null?"through_mode=0":$"through_mode=1 through_seen={q.Seen} through_travel={q.Travel} "+
            $"through_healthy={q.Healthy} through_map={q.Map} through_commit={q.Commit} through_pop={q.Pop}";
    }

    internal static void InstallThrough(Harmony owner)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline first");
        if(b.runner!=0 || b.through!=null || b.final==null || b.ledger==null ||
            b.routeMetrics==null || b.carrier!=null)
            throw new NotSupportedException("Through requires Ledger, RouteSchedule and Final without Carrier");
        foreach(var x in new[]{RouteMethod(RouteP,"checkPathValid"),RouteMethod(RouteD,"SimUpdateInternal"),
            RouteMethod(RouteT,"SimUpdateInternal"),RouteMethod(CV,"SimUpdateInternal"),RouteMethod(RouteP,"SimUpdateInternal")})
        {
            var info=Harmony.GetPatchInfo(x);
            if(info==null || info.Prefixes.Count!=0 || info.Postfixes.Count!=0 || info.Finalizers.Count!=0 ||
                info.Transpilers.Any(p=>p.PatchMethod.DeclaringType!=RouteB && p.PatchMethod.DeclaringType!=typeof(WaveMotion)
                    && p.PatchMethod.DeclaringType!=typeof(FleetDispatch) && p.PatchMethod.DeclaringType!=typeof(FleetJobs)))
                throw new NotSupportedException("Unexpected controller patches "+x.Name);
        }
        void Require(Type t,params string[] names)
        {
            foreach(var n in names)
                if(Harmony.GetPatchInfo(RouteMethod(t,n))?.Owners.Count>0)
                    throw new NotSupportedException("Modified "+t.Name+"."+n);
        }
        Require(RouteP,"get_PfTask","get_NavigatedSuccessfully","get_NavigationFailedStreak","get_IsNavigating");
        Require(typeof(VehiclePathFindingTask),"get_IsFinished");
        Require(typeof(StaticEntityVehicleGoal),"get_GoalStaticEntity","IsGoalValid");
        Require(typeof(StaticEntity),"get_CenterTile");
        Require(typeof(Entity),"get_IsDestroyed");
        Require(typeof(Dock),"get_IsTrueJob");
        Require(typeof(Line),"get_IsTrueJob");
        Require(typeof(NavigateToJob),"get_IsTrueJob");
        Require(typeof(FleetDispatch),"SameSurface");
        Require(typeof(WaveMotion),"Corridor","ProveOld");
        Require(RouteP,"continueDrivingOnTerrain");
        Require(RouteD,"SetDrivingTarget","abortRoadApproach","set_TargetIsTerminal","set_DriveSideways","set_IsDrivingToRoadExit","set_IsDriving");
        Require(typeof(VehiclePathFindingParams),"ConvertToCenterTileSpace");
        Require(typeof(VehicleTerrainPathSegment),"get_NextSegment");
        b.through=new ThroughState(b.trucks.Length){
            Tolerance=(RelTile1f)RouteField(RouteD,"DEFAULT_DRIVING_TOLERANCE").GetValue(null)!,
            Distance=(Fix64)RouteField(RouteP,"LONG_DRIVE_MAX_DIST_SQR").GetValue(null)!
        };
        void Inject(string method,string via)=>owner.Patch(RouteMethod(RouteB,method),
            transpiler:new HarmonyMethod(RouteB,via){priority=Priority.Last});
        Inject(nameof(ThroughGate),nameof(BuildThroughGate));
        Inject(nameof(ThroughStatus),nameof(BuildThroughStatus));
        Inject(nameof(ThroughStep),nameof(DirectThrough));
        owner.Patch(RouteMethod(RouteT,"SimUpdateInternal"),
            transpiler:new HarmonyMethod(RouteB,nameof(SelectThrough)){priority=Priority.Last-5});
    }

    private static IEnumerable<CodeInstruction> SelectThrough(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        int status=c.FindIndex(x=>x.Calls(RouteMethod(CV,"SimUpdateInternal")));
        if(status<1 || !c[status+2].Calls(RouteMethod(RouteP,"get_HasJobs")))
            throw new NotSupportedException("Truck continuation");
        var next=generator.DefineLabel();
        c[status+1].labels.Add(next);
        c.InsertRange(0,new[]{new CodeInstruction(OpCodes.Ldarg_0),
            CodeInstruction.Call(RouteB,nameof(ThroughStep)),new CodeInstruction(OpCodes.Brtrue,next)});
        return c;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ThroughGate(Truck truck,out int hash)=>throw new NotSupportedException();
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThroughStatus(Truck truck,int hash,ref Finish row,bool pop)=>throw new NotSupportedException();

    private static IEnumerable<CodeInstruction> BuildThroughGate(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=new List<CodeInstruction>();
        var miss=generator.DefineLabel();
        void Op(OpCode op,object? arg=null)=>c.Add(new CodeInstruction(op,arg));
        void This()=>Op(OpCodes.Ldarg_0);
        void Reject()=>Op(OpCodes.Brtrue,miss);
        void Read(Type t,string f){This();Op(OpCodes.Ldfld,RouteField(t,f));}
        void Inactive(Type t,string f)
        {
            This();Op(OpCodes.Ldflda,RouteField(t,f));Op(OpCodes.Call,RouteMethod(typeof(EntityNotificator),"get_IsActive"));Reject();
        }
        Read(CV,"<Mafi.Core.Population.IEntityWithWorkers.HasWorkersCached>k__BackingField");Op(OpCodes.Brfalse,miss);
        Read(CV,"m_ticksWithNoFuel");Reject();
        Read(RouteP,"<NavigationFailedStreak>k__BackingField");Reject();
        Read(RouteP,"m_unstuckFailed");Reject();
        var ship=RouteField(RouteP,"m_currentShipPathSegment");
        This();Op(OpCodes.Ldflda,ship);Op(OpCodes.Ldfld,RouteField(ship.FieldType,"Value"));Reject();
        Read(RouteP,"<NavigatedSuccessfully>k__BackingField");Reject();
        Inactive(CV,"m_noFuelNotif");Inactive(RouteP,"m_strugglingToNavigateNotif");
        Read(RouteP,"<PfTask>k__BackingField");Op(OpCodes.Brfalse,miss);
        Read(RouteP,"<PfTask>k__BackingField");Op(OpCodes.Call,RouteMethod(typeof(VehiclePathFindingTask),"get_IsFinished"));Op(OpCodes.Brfalse,miss);
        Read(CG,"Terrain");This();Op(OpCodes.Call,RouteMethod(CG,"get_GroundPositionTile2i"));
        Read(CV,"m_currentSurfaceSlimId");Op(OpCodes.Call,RouteMethod(typeof(FleetDispatch),"SameSurface"));Op(OpCodes.Brfalse,miss);
        Op(OpCodes.Ldarg_1);This();Op(OpCodes.Call,RouteMethod(RouteT,"GetStateHash"));Op(OpCodes.Stind_I4);
        Read(CV,"m_stateHash");Op(OpCodes.Ldarg_1);Op(OpCodes.Ldind_I4);Op(OpCodes.Beq,miss);
        Op(OpCodes.Ldc_I4_1);Op(OpCodes.Ret);
        Op(OpCodes.Ldc_I4_0);c[c.Count-1].labels.Add(miss);Op(OpCodes.Ret);
        return c;
    }
    private static IEnumerable<CodeInstruction> BuildThroughStatus(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=new List<CodeInstruction>();
        void Op(OpCode op,object? arg=null)=>c.Add(new CodeInstruction(op,arg));
        void This()=>Op(OpCodes.Ldarg_0);
        void Value(Type t,string f,int n=0){This();Op(OpCodes.Ldc_I4,n);Op(OpCodes.Stfld,RouteField(t,f));}
        This();Op(OpCodes.Ldflda,RouteField(CV,"m_timeSinceEngineIdle"));Op(OpCodes.Initobj,typeof(Duration));
        This();Op(OpCodes.Ldarg_1);Op(OpCodes.Stfld,RouteField(CV,"m_stateHash"));
        Value(CV,"m_stateHashSameCounter");Value(CV,"m_zeroSpeedOnRoadTicks");
        Value(RouteP,"m_prevPfState",(int)PathFindingEntityState.DrivingToDestination);
        Value(RouteP,"m_navigationFailedStepsSinceFirst");
        var skip=generator.DefineLabel();
        var part=RouteField(RouteP,"m_currentTerrainPathSegment");
        Op(OpCodes.Ldarg_3);Op(OpCodes.Brfalse,skip);
        This();This();Op(OpCodes.Ldflda,part);Op(OpCodes.Ldfld,RouteField(part.FieldType,"Value"));
        Op(OpCodes.Call,RouteMethod(RouteP,"continueDrivingOnTerrain"));
        This();c[c.Count-1].labels.Add(skip);Op(OpCodes.Ldarg_2);Op(OpCodes.Ldfld,RouteField(typeof(Finish),nameof(Finish.Before)));
        Op(OpCodes.Stfld,RouteField(RouteP,"m_pathCheckTile"));
        This();Op(OpCodes.Ldarg_2);Op(OpCodes.Call,RouteMethod(RouteB,nameof(ApplyFinal)));
        Value(RouteD,"m_previousState",(int)DrivingState.DrivingForwards);
        This();Op(OpCodes.Call,RouteMethod(CG,"SimUpdateInternal"));Op(OpCodes.Ret);
        return c;
    }

    private static class ThroughFields
    {
        internal static readonly AccessTools.FieldRef<PathFindingEntity,Tile2i> PathTile=Field<PathFindingEntity,Tile2i>("m_pathCheckTile");
        internal static readonly AccessTools.FieldRef<StaticEntityVehicleGoal,Tile3i> At=Field<StaticEntityVehicleGoal,Tile3i>("m_position");
    }
    // Nothing can change vehicle, route, job or surface between the stock
    // status check and the successful write. Unknown owners and all dirty
    // chunks fall back before even the first status assignment.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ThroughStep(Truck v)
    {
        var b=active;
        if(b==null || b.used>=b.count || !ReferenceEquals(v,b.trucks[b.used]))return false;
        int rank=b.used,i=b.slots[rank];
        if(i<0 || !b.kernel.IsDone(i))return false;
        var q=b.through!;
        ++q.Seen;
        ref var a=ref b.kernel.Outputs[i];
        if(!a.Ready || !v.IsSpawned || !v.IsEnabled || !Ordinary(v) || v.IsFuelTankEmpty)return false;
        var seg=Segment(v).Value;
        if(seg==null)return false;
        var jobs=RouteQueue(RouteJobs(v));
        if(jobs.IsEmpty)return false;
        var first=jobs.First;
        var kind=first.GetType();
        if((kind!=typeof(Dock) && kind!=typeof(Line) && kind!=typeof(NavigateToJob)) || !first.IsTrueJob)return false;
        ++q.Travel;
        ref var t=ref b.kernel.Fleet[i];
        ref var p=ref b.kernel.Inputs[i];
        var motor=Motor(v);var steering=Steering(v);
        if(!ReferenceEquals(b.models[i],v.DrivingData) || p.Start!=v.Position2f || p.Heading!=v.Direction ||
           p.Speed!=motor.Speed || p.Wheel!=steering.Speed || p.Goal!=v.CurrentOrLastDrivingTarget ||
           p.Terminal!=v.TargetIsTerminal || p.Limit!=Limit(v) || ((DrivingEntity)v).Prototype.EntitySize.X.HalfFast!=t.HalfSize ||
           !VerifyModel(v.DrivingData,in t) || !VerifyTuning(motor,steering,in t) || !ThroughGate(v,out int hash))return false;
        ++q.Healthy;
        if(!(v.PathabilityProvider is ClearancePathabilityProvider grid) || grid.GetType()!=typeof(ClearancePathabilityProvider))return false;
        var goal=RawCache.Goal(v).Value;
        if(goal==null)return false;
        var before=p.Start.Tile2i;
        var path=seg.PathRawReversed;
        var start=RawTarget(v);
        if(a.Pop)
        {
            var length=p.Start.DistanceSqrTo(a.Goal);
            if(path.Count==0 || path.Count!=p.Remaining || path.Last!=p.RawNext || length>=q.Distance || length>1024 ||
                v.PathFindingParams.ConvertToCenterTileSpace(p.RawNext)!=a.Goal)return false;
            // Never pop from an aliased backing array during a read. Only
            // reduce the length of this local value for the corridor test.
            --ReadMap.Count(ref path);
            start=p.RawNext;
        }
        if(ThroughFields.PathTile(v)!=before)
        {
            if(!(goal is StaticEntityVehicleGoal station) || !(RawCache.Owner(station).Value is StaticEntity target) ||
                seg.GetType()!=typeof(VehicleTerrainPathSegment) || seg.NextSegment.Value is VehicleRoadPathSegment)
                return false;
            var type=target.GetType();
            if(q.Stations[rank]!=type)
            {
                if(type.Module!=RouteT.Module)return false;
                q.Stations[rank]=type;
            }
            if(target.IsDestroyed || ThroughFields.At(station)!=target.CenterTile ||
                (!path.IsEmpty && !WaveMotion.Corridor(grid,Footprint(v),start,ref path)))return false;
        }
        bool open=true;
        if(a.Pop || !Ignore(v))
        {
            if(!grid.TryGetChunkIndexIfNotOffLimits(a.Probe,out var idx))return false;
            var c=Data(grid)[idx.Value].ValueOrNull;
            if(c==null || !c.IsAdoptedBySim || c.IsDirty || c.IsDirtyForSim)return false;
            open=grid.IsTileFullyPathable(a.Probe,Single(v));
        }
        ++q.Map;
        var s=b.final!;
        ref var row=ref s.Rows[2*i+(open?0:1)];
        if(!row.Valid || row.Gap<=(a.Pop?q.Tolerance:EndFields.Tolerance(v)) ||
           (row.Crossed && !WaveMotion.ProveOld(grid,Footprint(v),row.Before)))return false;
        // The next-row numeric operands are known. Only the path tail can
        // change independently of the target; capture its live coordinates.
        p.Start=row.At;p.Heading=row.Heading;p.Speed=row.Speed;p.Wheel=row.Wheel;
        if(a.Pop){p.Goal=a.Goal;p.Limit=a.Limit;p.Terminal=a.Terminal;++b.Replans;++q.Pop;}
        p.Remaining=path.Count;if(p.Remaining>0)p.RawNext=path.Last;
        b.ledger![rank]=new Consumed{Epoch=b.Frames+2,Source=i,Id=v.Id.Value};++b.saved;
        b.slots[rank]=-1;b.observed![rank]=v;b.used=rank+1;
        ++b.Applied;++q.Commit;++s.Planned;++s.NoEvent;
        if(!open)++b.Occupied;
        if(row.Crossed)++s.Crossings;
        ThroughStatus(v,hash,ref row,a.Pop);
        return true;
    }
    private static IEnumerable<CodeInstruction> DirectThrough(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        var calls=new Stack<FieldInfo>();
        foreach(var op in c)
        {
            if(op.opcode==OpCodes.Ldsfld && op.operand is FieldInfo f && typeof(Delegate).IsAssignableFrom(f.FieldType) &&
                f.DeclaringType!=typeof(ReadMap))
            {
                calls.Push(f);op.opcode=OpCodes.Nop;op.operand=null;
            }
            if(op.opcode!=OpCodes.Callvirt || !(op.operand is MethodInfo m) || m.Name!="Invoke")continue;
            if(m.DeclaringType==ReadMap.Count.GetType())continue;
            var fn=calls.Pop();
            var fld=fn.Name switch {
                "Segment"=>RouteField(RouteP,"m_currentTerrainPathSegment"),
                "RouteJobs"=>RouteField(RouteP,"<Jobs>k__BackingField"),
                "RouteQueue"=>RouteField(CS,"m_jobs"),
                "Motor"=>RouteField(RouteD,"m_speedDriver"),"Steering"=>RouteField(RouteD,"m_steeringDriver"),
                "Limit"=>RouteField(RouteD,"m_speedLimitPerTick"),"Ignore"=>RouteField(RouteD,"m_doNotSlowDownForObstacles"),
                "Goal"=>RouteField(RouteP,"m_navGoal"),"Owner"=>RouteField(typeof(StaticEntityVehicleGoal),"<GoalStaticEntity>k__BackingField"),
                "PathTile"=>RouteField(RouteP,"m_pathCheckTile"),"At"=>RouteField(typeof(StaticEntityVehicleGoal),"m_position"),
                "Footprint"=>RouteField(RouteD,"PathabilityMask"),"RawTarget"=>RouteField(RouteP,"m_targetRaw"),
                "Data"=>RouteField(typeof(ClearancePathabilityProvider),"m_data"),"Single"=>RouteField(RouteD,"SingleTilePathabilityMask"),
                "Tolerance"=>RouteField(RouteD,"m_targetTolerance"),
                _=>throw new NotSupportedException("Unknown through reader "+fn.Name)
            };
            if(m.DeclaringType!=fn.FieldType || m.ReturnType!=fld.FieldType.MakeByRefType() ||
                m.GetParameters()[0].ParameterType!=fld.DeclaringType)throw new NotSupportedException("Changed field "+fld);
            op.opcode=OpCodes.Ldflda;op.operand=fld;
        }
        if(calls.Count!=0)throw new NotSupportedException("Incomplete through reads");
        return c;
    }
}
