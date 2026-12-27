using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Notifications;
using Mafi.Core.PathFinding;
using Mafi.Core.Terrain;
using Mafi.Core.Vehicles.Excavators;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.Trucks;
using Line=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Vehicles.Trucks.Truck>;

namespace CoISimProfiler;

// Use the normal FleetRelay status gate, but attach the actual monitoring
// call at the original post-idle point. The ATD postfix therefore observes
// the same state, even when the normal result for this cohort is true.
internal static class FleetParking
{
    private static readonly Type V=typeof(Vehicle),P=typeof(PathFindingEntity),D=typeof(DrivingEntity),
        T=typeof(Truck),E=typeof(Excavator),S=typeof(VehicleJobsSequence),R=typeof(FleetRelay);
    private static int checks;
    internal static string Report()=>$"park_watch={checks}";
    internal static void Install(Harmony h)
    {
        if(!WaveMotion.StrideRoutes() || V.Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))
            throw new NotSupportedException("Parking requires b640 WaveMotion.Routes");
        var target=AccessTools.DeclaredMethod(V,"SimUpdateInternal");
        var applied=Harmony.GetPatchInfo(target);
        if(applied!=null && applied.Transpilers.Any(x=>x.PatchMethod.DeclaringType==R))
            throw new NotSupportedException("Use Parking with FleetRelay Engine, not Parked");
        var info=Harmony.GetPatchInfo(AccessTools.DeclaredMethod(E,"SkipNoMovementMonitoring"));
        if(info!=null && (info.Prefixes.Count!=0 || info.Transpilers.Count!=0 || info.Finalizers.Count!=0 ||
           info.Postfixes.Any(x=>!AtdBuild.Known(x.PatchMethod.Module.ModuleVersionId) ||
              x.PatchMethod.DeclaringType?.FullName!="AutoTerrainDesignations.AutoDepthDesignation+DefaultMinePatches" ||
              x.PatchMethod.Name!="WaitingMonitoringPostfix")))
            throw new NotSupportedException("Unrecognized excavator motion monitor");
        var check=(Action<Type,string[]>)AccessTools.DeclaredMethod(R,"Pinned").CreateDelegate(typeof(Action<Type,string[]>));
        void Pinned(Type type,params string[] names)=>check(type,names);
        Pinned(V,"get_IsOnWayToDepotForReplacement","get_IsOnWayToDepotForScrap","get_IsFuelTankEmpty",
            "GetStateHash","ShouldGetUnstuck","resumeDepotOrderIfPending","SkipNoMovementMonitoring");
        Pinned(P,"SimUpdateInternal","handleState","get_PfState","set_PfState","get_IsFailingToNavigateRepeatedly",
            "get_IsStrandedWhileNavigating","get_NavigationFailedStreak","get_IsEngineIdle","get_HasTrueJob","get_HasJobs","get_Jobs");
        Pinned(S,"get_IsEmpty","get_IsNotEmpty","get_ContainsTrueJob");
        Pinned(typeof(Mafi.Collections.Queueue<VehicleJob>),"get_Count","get_IsEmpty","get_IsNotEmpty","get_Item","get_First");
        Pinned(D,"IsOnPathableTile","IsPathable","get_IsDrivingOnRoadOrToExit","get_IsDrivingOnRoad",
            "get_DrivingState","get_IsDriving","get_IsMoving","get_Speed","get_IsDrivingToRoadExit");
        Pinned(typeof(ClearancePathabilityProvider),"IsPathable");
        Pinned(typeof(VehiclePathFindingParams),"ConvertToCornerTileSpace");
        Pinned(typeof(DynamicGroundEntity),"get_GroundPositionTile2i","get_IsSpawned");
        Pinned(typeof(Entity),"get_IsEnabled","IsMissingWorkers");
        Pinned(typeof(EntityNotificator),"NotifyIff","get_IsActive");
        Pinned(typeof(TerrainManager),"TryGetTileSurface","GetTileIndex");
        Pinned(T,"GetStateHash");Pinned(E,"GetStateHash");
        Pinned(typeof(WaitingJob),"get_IsTrueJob","get_SkipNoMovementMonitoring");
        Pinned(typeof(Line),"get_IsTrueJob","get_SkipNoMovementMonitoring");
        foreach(Type type in new[]{E,T})
            if(AccessTools.Method(type,"ShouldGetUnstuck").DeclaringType!=V ||
               AccessTools.Method(type,"IsOnPathableTile").DeclaringType!=D ||
               AccessTools.Method(type,"get_Speed").DeclaringType!=D)
                throw new NotSupportedException("Vehicle override");
        checks=0;
        h.Patch(target,transpiler:new HarmonyMethod(typeof(FleetParking),nameof(Watch)){priority=Priority.Low});
    }
    private static IEnumerable<CodeInstruction> Watch(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var park=(Func<IEnumerable<CodeInstruction>,ILGenerator,IEnumerable<CodeInstruction>>)
            AccessTools.DeclaredMethod(R,"Park").CreateDelegate(typeof(Func<IEnumerable<CodeInstruction>,ILGenerator,IEnumerable<CodeInstruction>>));
        var c=park(instructions,generator).ToList();
        var call=AccessTools.DeclaredMethod(V,"SkipNoMovementMonitoring");
        var hash=AccessTools.Field(V,"m_stateHash");
        int guard=c.FindIndex(x=>x.Calls(AccessTools.DeclaredMethod(V,"GetStateHash")))+1;
        int normal=c.FindIndex(x=>x.Calls(call));
        if(guard<1 || c[guard].opcode!=OpCodes.Stfld || !Equals(c[guard].operand,hash) || normal<guard ||
            c[normal+1].opcode!=OpCodes.Brtrue || c[normal-3].opcode!=OpCodes.Ldloc_0 ||
            c[normal+2].opcode!=OpCodes.Ldarg_0)
            throw new NotSupportedException("Movement monitor update");
        var commit=generator.DefineLabel();var defer=generator.DefineLabel();
        c[normal+2].labels.Add(defer);
        // The original unchanged-state path uses local zero for the hash.
        // If a monitor declines, continue there without replaying callbacks.
        c.InsertRange(guard,new[]{new CodeInstruction(OpCodes.Stloc_0),new CodeInstruction(OpCodes.Pop),
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldfld,hash),
            new CodeInstruction(OpCodes.Ldloc_0),new CodeInstruction(OpCodes.Bne_Un,commit),
            new CodeInstruction(OpCodes.Ldsfld,AccessTools.Field(typeof(FleetParking),nameof(checks))),
            new CodeInstruction(OpCodes.Ldc_I4_1),new CodeInstruction(OpCodes.Add),
            new CodeInstruction(OpCodes.Stsfld,AccessTools.Field(typeof(FleetParking),nameof(checks))),
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Callvirt,call),
            new CodeInstruction(OpCodes.Brfalse,defer),new CodeInstruction(OpCodes.Ldarg_0).WithLabels(commit),
            new CodeInstruction(OpCodes.Ldloc_0)});
        return c;
    }
}
