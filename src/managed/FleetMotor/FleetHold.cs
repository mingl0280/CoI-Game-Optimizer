using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Collections.Generic;
using CoISimProfiler;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Notifications;
using Mafi.Core.Terrain;
using Mafi.Core.Vehicles.Excavators;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.Trucks;
using Jobs=Mafi.Collections.Queueue<Mafi.Core.Vehicles.Jobs.VehicleJob>;
using Line=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Vehicles.Trucks.Truck>;
using Dock=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Entities.Dynamic.Vehicle>;

// One stationary controller at the original vehicle slot. Never move an idle
// tick over a provider, job, ATD callback, other vehicle or ground update.
internal sealed partial class FleetBridge
{
    private sealed class HoldState
    {
        internal bool Excavators;
        internal int Mode,Truck,Idle,Dig,Watching,Recovery,Line,Dock,Mobile,Waiting;
    }
    private HoldState? hold;
    private static volatile int holdMode;
    internal static string HoldReport()
    {
        var q=timeline?.hold;
        return q==null?"hold_mode=0":$"hold_mode={q.Mode} hold_truck={q.Truck} hold_idle={q.Idle} hold_dig={q.Dig} "+
            $"hold_watch={q.Watching} hold_recover={q.Recovery} hold_line={q.Line} "+
            $"hold_dock={q.Dock} hold_mobile={q.Mobile} hold_wait={q.Waiting}";
    }
    internal static void SelectHold(int mode)
    {
        var t=timeline;
        if(t==null||t.hold==null||Volatile.Read(ref t.runner)!=0||(uint)mode>3)
            throw new InvalidOperationException("Select Hold between vehicle passes");
        var h=t.hold;
        h.Mode=mode;h.Truck=h.Idle=h.Dig=h.Watching=h.Recovery=h.Line=h.Dock=h.Mobile=h.Waiting=0;
        holdMode=mode;
    }
    private static void CheckHold(Type type,params string[] names)
    {
        foreach(string n in names)
        {
            var candidates=AccessTools.GetDeclaredMethods(type).Where(m=>m.Name==n).ToArray();
            if(candidates.Length==0||candidates.Any(m=>Harmony.GetPatchInfo(m)?.Owners.Count>0))
                throw new NotSupportedException("Changed Hold dependency "+type.Name+"."+n);
        }
    }
    internal static void InstallHold(Harmony h)
    {
        var b=timeline??throw new InvalidOperationException("Install timeline first");
        if(b.hold!=null||b.through==null||b.cross==null||b.runner!=0 ||
           CV.Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))
            throw new NotSupportedException("Hold requires b640 Through and Connections");
        var exc=typeof(Excavator);
        foreach(var type in new[]{RouteT,exc})
        {
            CheckHold(type,"GetStateHash");
            foreach(var name in new[]{"ShouldGetUnstuck","get_Speed","IsOnPathableTile","get_IsMoving"})
                if(AccessTools.Method(type,name).DeclaringType!=(name=="ShouldGetUnstuck"?CV:RouteD))
                    throw new NotSupportedException("Changed stationary dispatch "+name);
        }
        bool allowExcavators=true;
        var atd=Harmony.GetPatchInfo(RouteMethod(exc,"SkipNoMovementMonitoring"));
        if(atd!=null&&(atd.Prefixes.Count!=0||atd.Finalizers.Count!=0||atd.Transpilers.Count!=0||
           atd.Postfixes.Any(x=>!AtdBuild.Known(x.PatchMethod.Module.ModuleVersionId)||
            x.PatchMethod.Module.Assembly!=ModCompatibility.Atd||
            x.PatchMethod.DeclaringType?.FullName!="AutoTerrainDesignations.AutoDepthDesignation+DefaultMinePatches"||
            x.PatchMethod.Name!="WaitingMonitoringPostfix")))
            allowExcavators=false;
        CheckHold(CV,"get_IsOnWayToDepotForReplacement","get_IsOnWayToDepotForScrap","get_IsFuelTankEmpty",
            "GetStateHash","ShouldGetUnstuck","resumeDepotOrderIfPending","SkipNoMovementMonitoring");
        CheckHold(RouteP,"handleState","get_PfState","set_PfState","get_IsFailingToNavigateRepeatedly",
            "get_IsStrandedWhileNavigating","get_NavigationFailedStreak","get_IsEngineIdle","get_HasTrueJob",
            "get_HasJobs","get_Jobs");
        CheckHold(RouteD,"get_IsMoving","get_IsDriving","get_IsDrivingOnRoadOrToExit","get_IsDrivingOnRoad",
            "get_DrivingState","get_IsDrivingToRoadExit","get_Speed","handleStopped","handleState",
            "StopDriving","set_IsDriving","set_IsDrivingToRoadExit","abortRoadApproach","reachedGoal");
        CheckHold(typeof(SmoothDriver),"get_Speed","StartUpdate");
        CheckHold(typeof(EntityNotificator),"NotifyIff","get_IsActive");
        CheckHold(typeof(Entity),"get_IsEnabled","IsMissingWorkers");
        CheckHold(typeof(TerrainManager),"TryGetTileSurface","GetTileIndex");
        CheckHold(CG,"get_GroundPositionTile2i","get_IsSpawned");
        CheckHold(CS,"get_ContainsTrueJob","get_CurrentJob","get_IsEmpty","get_IsNotEmpty");
        CheckHold(typeof(Jobs),"get_Count","get_IsEmpty","get_IsNotEmpty","get_Item","get_First");
        foreach(var type in new[]{typeof(Line),typeof(Dock),typeof(MiningJob),typeof(WaitingJob)})
            CheckHold(type,"get_IsTrueJob");
        foreach(var type in new[]{RouteP,RouteD,CV})
        {
            var p=Harmony.GetPatchInfo(RouteMethod(type,"SimUpdateInternal"));
            if(p!=null && (p.Prefixes.Count!=0 || p.Postfixes.Count!=0 || p.Finalizers.Count!=0 ||
                p.Transpilers.Any(x=>x.PatchMethod.DeclaringType!=RouteB &&
                    x.PatchMethod.DeclaringType!=typeof(FleetJobs) && x.PatchMethod.DeclaringType!=typeof(WaveMotion))))
                throw new NotSupportedException("Unknown Hold pass "+type.Name);
        }
        foreach(string name in new[]{"STRUGGLING_STREAK_NOTIF_THRESHOLD_FAILURES","STRUGGLING_STREAK_NOTIF_THRESHOLD_FAILURES_LONG"})
            if((int)RouteField(RouteP,name).GetValue(null)!<=0)throw new NotSupportedException("Unknown navigation threshold");
        CheckHoldLines();
        b.hold=new HoldState{Excavators=allowExcavators};
        holdMode=0;
        h.Patch(RouteMethod(CV,"SimUpdateInternal"),transpiler:new HarmonyMethod(RouteB,nameof(HoldVehicle)){priority=Priority.Last-1200});
        InstallHoldLines(h);
    }

    // 0 stock, 1 no work, 2 true job, 3 waiting but engine idle.
    private static int HoldEntry(Vehicle v,Jobs jobs)
    {
        if(active?.hold==null || (v.GetType()!=RouteT&&(!active.hold.Excavators||v.GetType()!=typeof(Excavator))) ||
            !v.IsSpawned || !v.IsEnabled || v.IsFuelTankEmpty || v.IsDrivingOnRoadOrToExit || v.IsMoving ||
            v.IsOnWayToDepotForReplacement || v.IsOnWayToDepotForScrap)return 0;
        if(jobs.IsEmpty)return 1;
        var job=jobs.First;
        var k=job.GetType();
        if(k!=typeof(Line)&&k!=typeof(Dock)&&k!=typeof(WaitingJob)&&k!=typeof(MiningJob))return 0;
        return job.IsTrueJob?2:jobs.Count==1?3:0;
    }
    private static void HoldCount(Vehicle v,int kind)
    {
        var h=active!.hold!;
        if(v is Truck)++h.Truck;else ++h.Dig;
        if(kind==1)++h.Idle;
    }
    private static IEnumerable<CodeInstruction> HoldVehicle(IEnumerable<CodeInstruction> instructions,ILGenerator g)
    {
        var src=instructions.ToList();
        int stuck=src.FindIndex(x=>x.Calls(RouteMethod(CV,"ShouldGetUnstuck")));
        if(stuck<0 || src[stuck+1].opcode!=OpCodes.Brfalse || src[stuck+2].opcode!=OpCodes.Ldarg_0||
            !Equals(src[stuck+3].operand,RouteField(CV,"m_unstuckJobFactory")))
            throw new NotSupportedException("Unexpected recovery continuation");
        var miss=g.DefineLabel();var recover=g.DefineLabel();var reset=g.DefineLabel();
        var full=g.DefineLabel();var hash=g.DefineLabel();var watch=g.DefineLabel();
        var success=g.DefineLabel();
        src[0].labels.Add(miss);src[stuck+2].labels.Add(recover);
        var work=g.DeclareLocal(typeof(int));var stamp=g.DeclareLocal(typeof(int));
        var c=new List<CodeInstruction>();
        void Op(OpCode op,object? x=null)=>c.Add(new CodeInstruction(op,x));
        void This()=>Op(OpCodes.Ldarg_0);
        void Mark(Label l)=>c[c.Count-1].labels.Add(l);
        void Call(Type t,string name)=>Op(OpCodes.Call,RouteMethod(t,name));
        void Read(Type t,string name){This();Op(OpCodes.Ldfld,RouteField(t,name));}
        void Zero(Type t,string name){This();Op(OpCodes.Ldc_I4_0);Op(OpCodes.Stfld,RouteField(t,name));}
        void Reject(Type t,string name){Read(t,name);Op(OpCodes.Brtrue,miss);}
        void Inactive(Type t,string name)
        {
            This();Op(OpCodes.Ldflda,RouteField(t,name));Call(typeof(EntityNotificator),"get_IsActive");Op(OpCodes.Brtrue,miss);
        }
        void Count(string name)
        {
            Op(OpCodes.Ldsfld,RouteField(RouteB,nameof(active)));Op(OpCodes.Ldfld,RouteField(RouteB,nameof(hold)));
            var f=RouteField(typeof(HoldState),name);
            Op(OpCodes.Dup);Op(OpCodes.Ldfld,f);Op(OpCodes.Ldc_I4_1);Op(OpCodes.Add);Op(OpCodes.Stfld,f);
        }
        Op(OpCodes.Volatile);Op(OpCodes.Ldsfld,RouteField(RouteB,nameof(holdMode)));
        Op(OpCodes.Ldc_I4_1);Op(OpCodes.And);Op(OpCodes.Brfalse,miss);
        Reject(RouteD,"m_state");Reject(RouteP,"<PfState>k__BackingField");
        Reject(RouteD,"<IsDriving>k__BackingField");Reject(RouteD,"m_approachingRoad");Reject(RouteD,"m_skipMoveStep");
        Reject(CV,"m_ticksWithNoFuel");Reject(RouteP,"<NavigationFailedStreak>k__BackingField");
        Reject(RouteP,"m_unstuckFailed");Read(CV,"<Mafi.Core.Population.IEntityWithWorkers.HasWorkersCached>k__BackingField");Op(OpCodes.Brfalse,miss);
        Read(CV,"m_stateHashSameCounter");Op(OpCodes.Ldsflda,RouteField(CV,"MAX_NO_MOVEMENT_DURATION"));
        Op(OpCodes.Ldfld,RouteField(typeof(Duration),"Ticks"));Op(OpCodes.Ldc_I4,11);Op(OpCodes.Sub);Op(OpCodes.Bge_Un,miss);
        var road=RouteField(RouteP,"m_currentRoadPathSegment");
        This();Op(OpCodes.Ldflda,road);Op(OpCodes.Ldfld,RouteField(road.FieldType,"Value"));Op(OpCodes.Brtrue,miss);
        This();Read(RouteP,"<Jobs>k__BackingField");Op(OpCodes.Ldfld,RouteField(CS,"m_jobs"));
        Call(RouteB,nameof(HoldEntry));Op(OpCodes.Stloc,work);Op(OpCodes.Ldloc,work);Op(OpCodes.Brfalse,miss);
        Inactive(CV,"m_noFuelNotif");Inactive(RouteP,"m_strugglingToNavigateNotif");
        Read(CG,"Terrain");This();Call(CG,"get_GroundPositionTile2i");
        Read(CV,"m_currentSurfaceSlimId");Call(typeof(FleetDispatch),"SameSurface");Op(OpCodes.Brfalse,miss);

        // The only external monitor still executes once, at its stock slot.
        // After this point there is no branch that could restart the vehicle.
        This();Op(OpCodes.Ldloc,work);Call(RouteB,nameof(HoldCount));
        Op(OpCodes.Ldloc,work);Op(OpCodes.Ldc_I4_2);Op(OpCodes.Beq,full);
        This();Read(CV,"m_timeSinceEngineIdle");Op(OpCodes.Ldsfld,RouteField(typeof(Duration),"OneTick"));
        Call(typeof(Duration),"op_Addition");Op(OpCodes.Stfld,RouteField(CV,"m_timeSinceEngineIdle"));Op(OpCodes.Br,hash);
        This();Mark(full);Op(OpCodes.Ldflda,RouteField(CV,"m_timeSinceEngineIdle"));Op(OpCodes.Initobj,typeof(Duration));
        This();Mark(hash);Op(OpCodes.Callvirt,RouteMethod(CV,"GetStateHash"));Op(OpCodes.Stloc,stamp);
        Read(CV,"m_stateHash");Op(OpCodes.Ldloc,stamp);Op(OpCodes.Bne_Un,reset);
        This();Op(OpCodes.Callvirt,RouteMethod(CV,"SkipNoMovementMonitoring"));Op(OpCodes.Brtrue,reset);
        // The warning and cancellation thresholds are excluded at admission.
        Count(nameof(HoldState.Watching));
        This();Read(CV,"m_stateHashSameCounter");Op(OpCodes.Ldc_I4_1);Op(OpCodes.Add);
        Op(OpCodes.Stfld,RouteField(CV,"m_stateHashSameCounter"));Op(OpCodes.Br,watch);
        This();Mark(reset);Op(OpCodes.Ldloc,stamp);Op(OpCodes.Stfld,RouteField(CV,"m_stateHash"));
        Zero(CV,"m_stateHashSameCounter");
        Op(OpCodes.Ldloc,work);Mark(watch);Op(OpCodes.Ldc_I4_1);Op(OpCodes.Bne_Un,success);
        This();Op(OpCodes.Callvirt,RouteMethod(CV,"ShouldGetUnstuck"));Op(OpCodes.Brfalse,success);
        Count(nameof(HoldState.Recovery));Op(OpCodes.Br,recover);
        // No active movement, no pending road approach, both driver speeds
        // zero. Reaching the goal would only assign values already present.
        This();Mark(success);Op(OpCodes.Ldc_I4_0);Op(OpCodes.Stfld,RouteField(CV,"m_zeroSpeedOnRoadTicks"));
        Zero(RouteP,"m_prevPfState");Zero(RouteP,"m_navigationFailedStepsSinceFirst");
        This();Call(RouteB,nameof(Step));Op(OpCodes.Pop);
        Read(RouteD,"m_speedDriver");Call(typeof(SmoothDriver),"StartUpdate");
        Read(RouteD,"m_steeringDriver");Call(typeof(SmoothDriver),"StartUpdate");
        This();Call(RouteD,"ClearStaleRoadHeightTransition");Zero(RouteD,"m_previousState");
        This();Call(CG,"SimUpdateInternal");Op(OpCodes.Ret);
        c.AddRange(src);return c;
    }
}
