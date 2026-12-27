using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Notifications;
using Mafi.Core.Terrain;
using Mafi.Core.Vehicles;
using Mafi.Core.Vehicles.Excavators;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.Trucks;
using Line=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Vehicles.Trucks.Truck>;
using Jobs=Mafi.Collections.Queueue<Mafi.Core.Vehicles.Jobs.VehicleJob>;

namespace CoISimProfiler;

// A status-and-work adapter independent of the motion solver. No reads of
// the world from workers. It preserves all reentrant fuel, job, cancellation,
// queue and maintenance callbacks, and all third-party methods they call.
internal static class FleetRelay
{
    internal const int Parked=1,Engine=2,Work=4;
    private static readonly Type V=typeof(Vehicle),T=typeof(Truck),E=typeof(Excavator),D=typeof(DrivingEntity),
        G=typeof(DynamicGroundEntity),P=typeof(PathFindingEntity),S=typeof(VehicleJobsSequence),
        B=typeof(VehicleJob),L=typeof(Line),H=typeof(RobustNavHelper),R=typeof(FleetRelay);
    private static int mode,exc,trucks,ordinary,fuel,work;
    private static FieldInfo Field(Type type,string n)=>AccessTools.Field(type,n)??throw new MissingFieldException(type.Name,n);
    private static MethodInfo Method(Type type,string n)=>AccessTools.DeclaredMethod(type,n)??throw new MissingMethodException(type.Name,n);
    private static void Pinned(Type type,params string[] names)
    {
        foreach(var name in names)
        {
            var methods=AccessTools.GetDeclaredMethods(type).Where(m=>m.Name==name).ToList();
            if(methods.Count==0)throw new MissingMethodException(type.Name,name);
            if(methods.Any(m=>Harmony.GetPatchInfo(m)?.Owners.Count>0))
                throw new NotSupportedException("Third party modification at "+type.Name+"."+name);
        }
    }
    internal static string Report()=>$"relay_mode={mode} relay_park_truck={trucks} relay_park_exc={exc} "+
        $"relay_park_empty={ordinary} relay_fuel={fuel} relay_jobs={work}";
    internal static void Install(Harmony h,int variant)
    {
        if(T.Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b") ||
           variant<=0 || (variant&~7)!=0)throw new NotSupportedException("Unsupported relay");
        mode=variant;
        exc=trucks=ordinary=fuel=work=0;
        Pinned(P,"get_HasJobs","get_Jobs");
        Pinned(S,"get_IsEmpty","get_IsNotEmpty");
        Pinned(typeof(Jobs),"get_Count","get_IsEmpty","get_IsNotEmpty","get_Item","get_First");
        if((variant&(Parked|Engine))!=0)
        {
            Pinned(P,"get_IsEngineIdle","get_HasTrueJob");
            Pinned(S,"get_ContainsTrueJob");
        }
        if((variant&Parked)!=0)
        {
            if(!WaveMotion.StrideRoutes())throw new NotSupportedException("Install WaveMotion.Routes before relay");
            Pinned(V,"get_IsOnWayToDepotForReplacement","get_IsOnWayToDepotForScrap","get_IsFuelTankEmpty",
                "GetStateHash","ShouldGetUnstuck","resumeDepotOrderIfPending","SkipNoMovementMonitoring");
            Pinned(P,"SimUpdateInternal","handleState","get_PfState","set_PfState","get_IsFailingToNavigateRepeatedly",
                "get_IsStrandedWhileNavigating","get_NavigationFailedStreak");
            Pinned(D,"IsOnPathableTile","IsPathable","get_IsDrivingOnRoadOrToExit","get_IsDrivingOnRoad",
                "get_DrivingState","get_IsDriving","get_IsMoving","get_Speed","get_IsDrivingToRoadExit");
            Pinned(typeof(Mafi.Core.PathFinding.ClearancePathabilityProvider),"IsPathable");
            Pinned(typeof(Mafi.Core.PathFinding.VehiclePathFindingParams),"ConvertToCornerTileSpace");
            Pinned(G,"get_GroundPositionTile2i","get_IsSpawned");
            Pinned(typeof(Entity),"get_IsEnabled","IsMissingWorkers");
            Pinned(typeof(EntityNotificator),"NotifyIff","get_IsActive");
            Pinned(typeof(TerrainManager),"TryGetTileSurface","GetTileIndex");
            Pinned(T,"GetStateHash");
            Pinned(E,"GetStateHash","SkipNoMovementMonitoring");
            Pinned(typeof(WaitingJob),"get_IsTrueJob","get_SkipNoMovementMonitoring");
            Pinned(L,"get_IsTrueJob","get_SkipNoMovementMonitoring");
            foreach(Type type in new[]{E,T})
            {
                if(AccessTools.Method(type,"ShouldGetUnstuck").DeclaringType!=V ||
                   AccessTools.Method(type,"IsOnPathableTile").DeclaringType!=D ||
                   AccessTools.Method(type,"get_Speed").DeclaringType!=D)
                    throw new NotSupportedException("Vehicle override");
            }
        }
        if((variant&Engine)!=0)Pinned(V,"get_IsEngineOn");
        if((variant&Work)!=0)
        {
            Pinned(T,"doJob");
            Pinned(V,"DoJob","get_IsOnWayToDepotForReplacement","get_IsOnWayToDepotForScrap");
            Pinned(S,"DoJob");
            Pinned(B,"DoJob");
            var doJob=Method(B,"DoJob");
            if(doJob.IsVirtual && !doJob.IsFinal)throw new NotSupportedException("Virtual vehicle job entry");
            Pinned(L,"DoJobInternal","handleNavigation");
            Pinned(H,"StepNavigation","handleNavigationState","get_IsNavigating","get_TaskToInject");
            Pinned(P,"get_IsNavigating","get_PfState");
        }
        void Patch(Type t,string name,string patch)=>h.Patch(Method(t,name),transpiler:new HarmonyMethod(R,patch){priority=Priority.Low});
        if((variant&Parked)!=0)Patch(V,"SimUpdateInternal",nameof(Park));
        if((variant&Engine)!=0)Patch(V,"get_IsEngineOn",nameof(EngineOn));
        if((variant&Work)!=0)
        {
            Patch(R,nameof(TruckWork),nameof(BuildWork));
            Patch(T,"SimUpdateInternal",nameof(UseWork));
        }
    }
    private static bool Idle(Vehicle vehicle,Jobs q)
    {
        ++fuel;
        for(int i=0,n=q.Count;i<n;i++)if(q[i].IsTrueJob)return false;
        return vehicle.Speed.IsZero;
    }
    private static IEnumerable<CodeInstruction> EngineOn(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        int i=c.FindIndex(x=>x.Calls(Method(P,"get_IsEngineIdle")));
        if(i<0 || c[i].labels.Count!=0)throw new NotSupportedException("Fuel gate");
        c[i]=new CodeInstruction(OpCodes.Call,Method(R,nameof(Idle)));
        c.InsertRange(i,new[]{new CodeInstruction(OpCodes.Dup),new CodeInstruction(OpCodes.Ldfld,Field(P,"<Jobs>k__BackingField")),
            new CodeInstruction(OpCodes.Ldfld,Field(S,"m_jobs"))});
        return c;
    }

    private static bool SameSurface(TerrainManager terrain,Tile2i at,TileSurfaceSlimId? prior)
    {
        bool found=terrain.TryGetTileSurface(terrain.GetTileIndex(at),out var surface);
        return found==prior.HasValue && (!found || surface.SurfaceSlimId==prior.GetValueOrDefault());
    }
    private static bool Stationary(Vehicle v)
    {
        if(v.GetType()!=T && v.GetType()!=E)return false;
        return v.DrivingState==DrivingState.Stopped && (int)v.PfState==0 && v.IsSpawned &&
            !v.IsDriving && !v.IsMoving && v.IsEnabled && v.NavigationFailedStreak==0 && !v.IsFuelTankEmpty &&
            !v.IsOnWayToDepotForReplacement && !v.IsOnWayToDepotForScrap && !v.IsDrivingOnRoadOrToExit;
    }

    private static int Waiting(Vehicle v,Jobs jobs,Mafi.Numerics.UInt128 mask)
    {
        // All accepted queues also have SkipNoMovementMonitoring=true.
        // A jobless truck needs a live pathability proof for ShouldGetUnstuck.
        if(jobs.IsEmpty)
        {
            if(!WaveMotion.ProveOld(v.PathabilityProvider,mask,v.GroundPositionTile2i))return 0;
            ++ordinary;return 1;
        }
        var job=jobs.First;
        if(job.GetType()==typeof(WaitingJob))return jobs.Count==1?1:0;
        if(job.GetType()!=L || !job.SkipNoMovementMonitoring)return 0;
        return job.IsTrueJob?2:jobs.Count==1?1:0;
    }
    private static void Count(Vehicle v)
    {
        if(v is Excavator)++exc;else ++trucks;
    }
    private static IEnumerable<CodeInstruction> Park(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        var keep=generator.DefineLabel();
        var full=generator.DefineLabel();
        var commit=generator.DefineLabel();
        var engine=generator.DeclareLocal(typeof(int));
        c[0].labels.Add(keep);
        var b=new List<CodeInstruction>();
        void Emit(OpCode code,object? arg=null)=>b.Add(new CodeInstruction(code,arg));
        void This()=>Emit(OpCodes.Ldarg_0);
        void Read(Type t,string name){This();Emit(OpCodes.Ldfld,Field(t,name));}
        void Zero(Type t,string name){This();Emit(OpCodes.Ldc_I4_0);Emit(OpCodes.Stfld,Field(t,name));}
        void Inactive(Type t,string name)
        {
            This();Emit(OpCodes.Ldflda,Field(t,name));Emit(OpCodes.Call,Method(typeof(EntityNotificator),"get_IsActive"));
            Emit(OpCodes.Brtrue,keep);
        }
        This();Emit(OpCodes.Call,Method(R,nameof(Stationary)));Emit(OpCodes.Brfalse,keep);
        Read(V,"<Mafi.Core.Population.IEntityWithWorkers.HasWorkersCached>k__BackingField");Emit(OpCodes.Brfalse,keep);
        Read(V,"m_ticksWithNoFuel");Emit(OpCodes.Brtrue,keep);
        Read(P,"m_unstuckFailed");Emit(OpCodes.Brtrue,keep);
        var road=Field(P,"m_currentRoadPathSegment");
        This();Emit(OpCodes.Ldflda,road);Emit(OpCodes.Call,Method(road.FieldType,"get_HasValue"));Emit(OpCodes.Brtrue,keep);
        Inactive(V,"m_noFuelNotif");Inactive(P,"m_strugglingToNavigateNotif");
        Read(G,"Terrain");This();Emit(OpCodes.Call,Method(G,"get_GroundPositionTile2i"));
        Read(V,"m_currentSurfaceSlimId");Emit(OpCodes.Call,Method(R,nameof(SameSurface)));Emit(OpCodes.Brfalse,keep);
        This();Read(P,"<Jobs>k__BackingField");Emit(OpCodes.Ldfld,Field(S,"m_jobs"));Read(D,"PathabilityMask");
        Emit(OpCodes.Call,Method(R,nameof(Waiting)));Emit(OpCodes.Stloc,engine);Emit(OpCodes.Ldloc,engine);Emit(OpCodes.Brfalse,keep);
        Emit(OpCodes.Ldloc,engine);Emit(OpCodes.Ldc_I4_2);Emit(OpCodes.Beq,full);
        This();Read(V,"m_timeSinceEngineIdle");Emit(OpCodes.Ldsfld,Field(typeof(Duration),"OneTick"));
        Emit(OpCodes.Call,Method(typeof(Duration),"op_Addition"));Emit(OpCodes.Stfld,Field(V,"m_timeSinceEngineIdle"));
        Emit(OpCodes.Br,commit);
        This();b[b.Count-1].labels.Add(full);Emit(OpCodes.Ldflda,Field(V,"m_timeSinceEngineIdle"));Emit(OpCodes.Initobj,typeof(Duration));
        This();b[b.Count-1].labels.Add(commit);This();Emit(OpCodes.Callvirt,Method(V,"GetStateHash"));
        Emit(OpCodes.Stfld,Field(V,"m_stateHash"));Zero(V,"m_stateHashSameCounter");Zero(V,"m_zeroSpeedOnRoadTicks");
        Zero(P,"m_prevPfState");Zero(P,"m_navigationFailedStepsSinceFirst");
        This();Emit(OpCodes.Call,Method(R,nameof(Count)));
        // Keep real driver entry even when stationary. It owns the timeline
        // cursor, road transition cleanup, height invalidation and tracks.
        This();Emit(OpCodes.Call,Method(D,"SimUpdateInternal"));Emit(OpCodes.Ret);
        c.InsertRange(0,b);
        return c;
    }

    // The truck calls this only after HasJobs. At that point the two depot
    // empty-job recovery branches cannot be entered. Fuel still runs exactly
    // once before reading the current job, including all external prefixes.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TruckWork(Truck truck)=>throw new NotSupportedException();
    private static IEnumerable<CodeInstruction> UseWork(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        var site=c.Single(x=>x.Calls(Method(T,"doJob")));
        site.operand=Method(R,nameof(TruckWork));site.opcode=OpCodes.Call;
        return c;
    }
    private static IEnumerable<CodeInstruction> BuildWork(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var code=new List<CodeInstruction>();
        var fuelOverride=generator.DeclareLocal(typeof(VehicleFuelConsumption?));
        var seq=generator.DeclareLocal(S);
        var first=generator.DeclareLocal(B);
        var running=generator.DeclareLocal(typeof(bool));
        var head=generator.DeclareLocal(B);
        var exit=generator.DefineLabel();
        var complete=generator.DefineLabel();
        void Emit(OpCode op,object? arg=null)=>code.Add(new CodeInstruction(op,arg));
        Emit(OpCodes.Ldsfld,Field(R,nameof(work)));Emit(OpCodes.Ldc_I4_1);Emit(OpCodes.Add);Emit(OpCodes.Stsfld,Field(R,nameof(work)));
        Emit(OpCodes.Ldarg_0);Emit(OpCodes.Ldloca,fuelOverride);Emit(OpCodes.Initobj,fuelOverride.LocalType);
        Emit(OpCodes.Ldloc,fuelOverride);Emit(OpCodes.Call,Method(V,"ConsumeFuelPerUpdate"));
        Emit(OpCodes.Ldarg_0);Emit(OpCodes.Call,Method(P,"get_Jobs"));Emit(OpCodes.Stloc,seq);
        var loop=PatchProcessor.GetOriginalInstructions(Method(S,"DoJob"),generator);
        var task=PatchProcessor.GetOriginalInstructions(Method(B,"DoJob"),generator);
        if(loop.Count!=60 || !loop[27].Calls(Method(B,"DoJob")) || loop[26].opcode!=OpCodes.Ldloc_0 ||
           loop[27].labels.Count!=0 || loop.Any(x=>x.blocks.Count>0) || task.Any(x=>x.blocks.Count>0))
            throw new NotSupportedException("VehicleJobsSequence dispatcher");
        // Reuse the tested line dispatcher at build time. Its labels and
        // temporaries are allocated by this same generator.
        var nested=(IEnumerable<CodeInstruction>)Method(typeof(FleetJobs),"Navigation")
            .Invoke(null,new object[]{task,generator})!;
        for(int i=0;i<loop.Count;i++)
        {
            var x=loop[i];
            var op=x.opcode;
            if(i==26)
            {
                int start=code.Count;
                foreach(var j in nested)
                {
                    var k=j.opcode;
                    CodeInstruction value=j;
                    if(k==OpCodes.Ldarg_0)value=new CodeInstruction(OpCodes.Ldloc,first);
                    else if(k==OpCodes.Stloc_0)value=new CodeInstruction(OpCodes.Stloc,running);
                    else if(k==OpCodes.Ldloc_0)value=new CodeInstruction(OpCodes.Ldloc,running);
                    else if(k==OpCodes.Ret)value=new CodeInstruction(OpCodes.Br,complete);
                    if(!ReferenceEquals(j,value))value.MoveLabelsFrom(j);
                    code.Add(value);
                }
                code[start].MoveLabelsFrom(x);
                loop[28].labels.Add(complete);++i;continue;
            }
            CodeInstruction mapped=x;
            if(op==OpCodes.Ldarg_0)mapped=new CodeInstruction(OpCodes.Ldloc,seq);
            else if(op==OpCodes.Ret)mapped=new CodeInstruction(OpCodes.Br,exit);
            else if(op==OpCodes.Ldloc_0 || op==OpCodes.Stloc_0)mapped=new CodeInstruction(op==OpCodes.Ldloc_0?OpCodes.Ldloc:OpCodes.Stloc,first);
            else if(op==OpCodes.Ldloc_1 || op==OpCodes.Stloc_1)mapped=new CodeInstruction(op==OpCodes.Ldloc_1?OpCodes.Ldloc:OpCodes.Stloc,running);
            else if(op==OpCodes.Ldloc_2 || op==OpCodes.Stloc_2)mapped=new CodeInstruction(op==OpCodes.Ldloc_2?OpCodes.Ldloc:OpCodes.Stloc,head);
            if(!ReferenceEquals(mapped,x))mapped.MoveLabelsFrom(x);
            code.Add(mapped);
        }
        var done=generator.DefineLabel();
        Emit(OpCodes.Brtrue,done);code[code.Count-1].labels.Add(exit);
        Emit(OpCodes.Ldarg_0);Emit(OpCodes.Call,Method(T,"tryGetJob"));
        Emit(OpCodes.Ret);code[code.Count-1].labels.Add(done);
        return code;
    }
}
