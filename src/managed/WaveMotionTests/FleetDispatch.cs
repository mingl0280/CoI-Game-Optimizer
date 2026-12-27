using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Notifications;
using Mafi.Core.Terrain;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.Trucks;
using Mafi.Numerics;
using Mafi.Core.PathFinding;
using Line=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Vehicles.Trucks.Truck>;
using Mask=Mafi.Numerics.UInt128;

namespace CoISimProfiler;

// One coordinated ground-vehicle path. The first hot branch is placed at the
// stock truck status call, the numeric lanes commit at the exact driver entry,
// and truck work is still scheduled after fuel. No object is advanced early.
// Each group of changes has its own flag for paired runs.
internal static class FleetDispatch
{
    internal const int JobQueues=1,Direct=2,Ground=4,LineNavigation=8,Packed=16;
    private static readonly Type V=typeof(Vehicle),T=typeof(Truck),P=typeof(PathFindingEntity),
        D=typeof(DrivingEntity),G=typeof(DynamicGroundEntity),M=typeof(SmoothDriver),
        Q=typeof(VehicleJobsSequence),F=typeof(FleetBridge),B=typeof(FleetDispatch);
    private static int selected,lowered;
    private static MethodInfo Method(Type t,string n)=>AccessTools.DeclaredMethod(t,n)??throw new MissingMethodException(t.Name,n);
    private static FieldInfo Field(Type t,string n)=>AccessTools.Field(t,n)??throw new MissingFieldException(t.Name,n);
    private static void Require(Type t,params string[] methods)
    {
        foreach(var name in methods)
        {
            var entries=AccessTools.GetDeclaredMethods(t).Where(m=>m.Name==name).ToArray();
            if(entries.Length==0)throw new MissingMethodException(t.Name,name);
            foreach(var method in entries)
            {
                var patches=Harmony.GetPatchInfo(method);
                if(patches!=null && patches.Owners.Count>0)
                    throw new NotSupportedException("Modified status path "+t.Name+"."+name);
            }
        }
    }
    internal static string Report()=>$"dispatch_vehicles={selected} dispatch_fields={lowered} "+FleetJobs.Report()+" "+FleetBridge.PackedReport();
    internal static void Install(Harmony h,int mode=JobQueues|Direct|Ground)
    {
        if(T.Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b") ||
           (mode&~31)!=0 || mode==0)throw new NotSupportedException("Unsupported fleet scheduler");
        selected=lowered=0;
        FleetJobs.Reset();
        if((mode&Packed)!=0)FleetBridge.InstallPacked(h);
        if((mode&Direct)!=0)
        {
            Require(F,"Gather","Ordinary","Commit","VerifyTuning");
            foreach(string k in new[]{(mode&Packed)!=0?"ReadPacket":"Gather","Ordinary","Commit","VerifyTuning"})
                h.Patch(Method(F,k),transpiler:new HarmonyMethod(B,nameof(Lower)));
        }
        if((mode&Ground)!=0)
        {
            Require(T,"SimUpdateInternal","GetStateHash","get_TotalCargoQuantity","get_Cargo");
            Require(V,"SimUpdateInternal","get_IsFuelTankEmpty","ShouldGetUnstuck");
            Require(P,"SimUpdateInternal","get_IsEngineIdle","get_HasTrueJob","handleState","get_IsStrandedWhileNavigating",
                "get_IsFailingToNavigateRepeatedly","get_HasJobs","get_PfState","set_PfState","get_Jobs");
            Require(typeof(Entity),"get_IsEnabled","IsMissingWorkers");
            Require(typeof(EntityNotificator),"NotifyIff","get_IsActive");
            Require(typeof(TerrainManager),"TryGetTileSurface","GetTileIndex");
            Require(Q,"get_ContainsTrueJob","get_CurrentJob");
            Require(typeof(Line),"get_IsTrueJob");
            Require(typeof(NavigateToJob),"get_IsTrueJob");
            if(AccessTools.Method(T,"ShouldGetUnstuck").DeclaringType!=V)
                throw new NotSupportedException("Truck stuck handling changed");
            h.Patch(Method(T,"SimUpdateInternal"),transpiler:new HarmonyMethod(B,nameof(Status)){priority=Priority.High});
        }
        int jobs=(mode&JobQueues)|((mode&LineNavigation)>>2);
        if(jobs!=0)FleetJobs.Install(h,jobs);
    }

    // The generated code is verifier-compatible with the original ref-return
    // delegates. The full tuning comparison, path validity and commit gate are
    // retained. Reject any new delegate pattern rather than guessing a layout.
    private static IEnumerable<CodeInstruction> Lower(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        var sources=new Stack<FieldInfo>();
        int replaced=0;
        foreach(var op in c)
        {
            if(op.opcode==OpCodes.Ldsfld && op.operand is FieldInfo f && f.DeclaringType==F &&
               typeof(Delegate).IsAssignableFrom(f.FieldType))
            {
                sources.Push(f);op.opcode=OpCodes.Nop;op.operand=null;continue;
            }
            if(op.opcode!=OpCodes.Callvirt || !(op.operand is MethodInfo invoke) || invoke.Name!="Invoke")continue;
            var handle=sources.Pop();
            if(handle.FieldType!=invoke.DeclaringType)throw new NotSupportedException("Field access ordering");
            if(handle.Name=="SetGround")
            {
                op.opcode=OpCodes.Call;op.operand=Method(G,"SetGroundPosition");
            }
            else
            {
                var field=handle.Name switch {
                    "Segment"=>Field(P,"m_currentTerrainPathSegment"),"Motor"=>Field(D,"m_speedDriver"),
                    "Steering"=>Field(D,"m_steeringDriver"),"Reverse"=>Field(D,"m_driveBackwards"),
                    "Approaching"=>Field(D,"m_approachingRoad"),"Ignore"=>Field(D,"m_doNotSlowDownForObstacles"),
                    "Skip"=>Field(D,"m_skipMoveStep"),"Limit"=>Field(D,"m_speedLimitPerTick"),
                    "Single"=>Field(D,"SingleTilePathabilityMask"),"Lifetime"=>Field(D,"<LifetimeDistanceTraveled>k__BackingField"),
                    "Heading"=>Field(G,"<Direction>k__BackingField"),"Max"=>Field(M,"m_maxForwardsSpeed"),
                    "Back"=>Field(M,"m_maxBackwardsSpeed"),"Brake"=>Field(M,"m_maxBraking"),
                    "Accel"=>Field(M,"m_maxAcceleration"),"Safety"=>Field(M,"m_brakingConservativeness"),
                    "Data"=>Field(typeof(ClearancePathabilityProvider),"m_data"),
                    _=>throw new NotSupportedException("Unknown field "+handle.Name)
                };
                if(invoke.ReturnType!=field.FieldType.MakeByRefType() ||
                   invoke.GetParameters()[0].ParameterType!=field.DeclaringType)
                    throw new NotSupportedException("Unexpected return type for "+field.Name);
                op.opcode=OpCodes.Ldflda;op.operand=field;
            }
            ++replaced;
        }
        if(sources.Count!=0 || replaced==0)throw new NotSupportedException("Incomplete field access rewrite");
        lowered+=replaced;
        return c;
    }
    private static bool SameSurface(TerrainManager terrain,Tile2i tile,TileSurfaceSlimId? prior)
    {
        bool found=terrain.TryGetTileSurface(terrain.GetTileIndex(tile),out var surface);
        return found==prior.HasValue && (!found || prior.GetValueOrDefault()==surface.SurfaceSlimId);
    }
    private static bool Traveling(Truck truck,Queueue<VehicleJob> jobs)
    {
        if(truck.GetType()!=T || truck.DrivingState!=DrivingState.DrivingForwards ||
           truck.PfState!=PathFindingEntityState.DrivingToDestination || !truck.IsDriving ||
           !truck.IsSpawned || !truck.IsEnabled || truck.IsDrivingOnRoad || truck.NavigationFailedStreak!=0 ||
           truck.IsFuelTankEmpty || jobs.IsEmpty)return false;
        var j=jobs.First;
        return (j.GetType()==typeof(Line) || j.GetType()==typeof(NavigateToJob)) && j.IsTrueJob;
    }

    // No partial write on a failed proof. On success the tick is known to
    // keep both inactive notifications, have workers, and need neither
    // maintenance adjustment nor recovery. The original navigation method
    // and the original road/ground callbacks still run once, in order.
    private static IEnumerable<CodeInstruction> Status(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        int i=c.FindIndex(x=>x.Calls(Method(V,"SimUpdateInternal")));
        if(i<1 || c[i-1].opcode!=OpCodes.Ldarg_0 || c[i].labels.Count!=0)
            throw new NotSupportedException("Truck status");
        var keep=generator.DefineLabel();var resume=generator.DefineLabel();
        var hash=generator.DeclareLocal(typeof(int));
        var block=new List<CodeInstruction>();
        void Op(OpCode code,object? arg=null)=>block.Add(new CodeInstruction(code,arg));
        void This()=>Op(OpCodes.Ldarg_0);
        void Call(Type type,string name)=>Op(OpCodes.Call,Method(type,name));
        void Read(Type type,string name){This();Op(OpCodes.Ldfld,Field(type,name));}
        void Zero(Type type,string name){This();Op(OpCodes.Ldc_I4_0);Op(OpCodes.Stfld,Field(type,name));}
        void Inactive(Type type,string name)
        {
            This();Op(OpCodes.Ldflda,Field(type,name));Call(typeof(EntityNotificator),"get_IsActive");Op(OpCodes.Brtrue,keep);
        }
        This();Read(P,"<Jobs>k__BackingField");Op(OpCodes.Ldfld,Field(Q,"m_jobs"));
        Call(B,nameof(Traveling));Op(OpCodes.Brfalse,keep);
        Read(V,"<Mafi.Core.Population.IEntityWithWorkers.HasWorkersCached>k__BackingField");Op(OpCodes.Brfalse,keep);
        Read(V,"m_ticksWithNoFuel");Op(OpCodes.Brtrue,keep);
        Read(P,"m_unstuckFailed");Op(OpCodes.Brtrue,keep);
        Inactive(V,"m_noFuelNotif");Inactive(P,"m_strugglingToNavigateNotif");
        Read(G,"Terrain");This();Call(G,"get_GroundPositionTile2i");Read(V,"m_currentSurfaceSlimId");
        Call(B,nameof(SameSurface));Op(OpCodes.Brfalse,keep);
        This();Call(T,"GetStateHash");Op(OpCodes.Stloc,hash);
        Read(V,"m_stateHash");Op(OpCodes.Ldloc,hash);Op(OpCodes.Beq,keep);
        This();Op(OpCodes.Ldflda,Field(V,"m_timeSinceEngineIdle"));Op(OpCodes.Initobj,typeof(Duration));
        This();Op(OpCodes.Ldloc,hash);Op(OpCodes.Stfld,Field(V,"m_stateHash"));
        Zero(V,"m_stateHashSameCounter");Zero(V,"m_zeroSpeedOnRoadTicks");
        This();Op(OpCodes.Ldc_I4,(int)PathFindingEntityState.DrivingToDestination);Op(OpCodes.Stfld,Field(P,"m_prevPfState"));
        Zero(P,"m_navigationFailedStepsSinceFirst");
        This();This();Call(P,"handleDrivingToDestination");Call(P,"set_PfState");
        This();Call(D,"SimUpdateInternal");
        Op(OpCodes.Ldsfld,Field(B,nameof(selected)));Op(OpCodes.Ldc_I4_1);Op(OpCodes.Add);
        Op(OpCodes.Stsfld,Field(B,nameof(selected)));Op(OpCodes.Br,resume);
        block[0].MoveLabelsFrom(c[i-1]);
        c[i-1].labels.Add(keep);c[i+1].labels.Add(resume);
        c.InsertRange(i-1,block);
        return c;
    }
}
