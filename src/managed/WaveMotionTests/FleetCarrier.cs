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
using Mafi.Core.Notifications;
using Mafi.Core.Vehicles;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.Trucks;
using Jobs=Mafi.Collections.Queueue<Mafi.Core.Vehicles.Jobs.VehicleJob>;
using Line=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Vehicles.Trucks.Truck>;
using Dock=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Entities.Dynamic.Vehicle>;

// A truck with a ready worker slot can bypass all three polymorphic
// controller dispatchers. Enter only after the complete status proof.
// Retry, goal callbacks, late input changes and arrival use continuations,
// never restarting the truck after a status write.
internal sealed partial class FleetBridge
{
    private sealed class CarrierCounts
    {
        internal int Mode,Moved=0,Monitored=0,Failed=0,Loaded=0,Freight=0,Docked=0;
    }
    private CarrierCounts? carrier;
    private static readonly Type CV=typeof(Vehicle),CG=typeof(DynamicGroundEntity),CS=typeof(VehicleJobsSequence);
    internal static string CarrierReport()
    {
        var c=timeline?.carrier;
        return c==null?"carrier_mode=0":$"carrier_mode={c.Mode} carrier_moved={c.Moved} carrier_same={c.Monitored} "+
            $"carrier_failed={c.Failed} carrier_load={c.Loaded} carrier_freight={c.Freight} carrier_dock={c.Docked} "+RouteReport();
    }
    internal static void InstallCarrier(Harmony h,int mode=3)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline before Carrier");
        if(b.runner!=0 || b.carrier!=null || b.routeMetrics!=null || mode<=0 || mode>3)
            throw new InvalidOperationException("Use Carrier without RouteSchedule");
        var status=Harmony.GetPatchInfo(RouteMethod(RouteT,"SimUpdateInternal"));
        if(status==null || !status.Transpilers.Any(p=>p.PatchMethod.DeclaringType==typeof(FleetDispatch) &&
            p.PatchMethod.Name=="Status") || status.Prefixes.Count!=0 || status.Postfixes.Count!=0 ||
            status.Finalizers.Count!=0 || status.Transpilers.Any(p=>p.PatchMethod.DeclaringType!=typeof(FleetDispatch) &&
            p.PatchMethod.DeclaringType!=typeof(FleetJobs)))
            throw new NotSupportedException("Install Dispatch Ground first, without Relay Work");
        void Require(Type t,params string[] names)
        {
            foreach(var n in names)
                if(Harmony.GetPatchInfo(RouteMethod(t,n))?.Owners.Count>0)
                    throw new NotSupportedException("Modified "+t.Name+"."+n);
        }
        if((mode&1)!=0)
        {
            Require(RouteP,"SimUpdateInternal","maintainDrivingTargetFromPath","get_PfState","set_PfState",
                "get_IsStrandedWhileNavigating","get_NavigationFailedStreak");
            Require(RouteD,"ShouldGetNextTarget","reachedGoal","get_CurrentOrLastDrivingTarget");
            Require(typeof(SmoothDriver),"get_DistanceToFullStop");
            Require(CV,"SkipNoMovementMonitoring","GetStateHash","ShouldGetUnstuck");
            Require(RouteT,"GetStateHash");
            Require(typeof(FleetDispatch),"SameSurface");
            Require(typeof(Jobs),"get_Count","get_Item","get_IsEmpty","get_First");
            foreach(var t in new[]{typeof(Line),typeof(Dock),typeof(NavigateToJob),typeof(WaitingJob),typeof(ChainedNavigationJob),
                typeof(CargoDeliveryJob),typeof(CargoPickUpJob),typeof(DumpingJob),typeof(RefuelSelfJob)})
                Require(t,"get_IsTrueJob");
            var method=RouteMethod(RouteP,"handleDrivingToDestination");
            if(Harmony.GetPatchInfo(method)?.Owners.Count>0)throw new NotSupportedException("Use Carrier without Stride.Fuse");
            b.routeMetrics=new RouteMetrics();
        }
        if((mode&2)!=0)
        {
            CheckBerth();
            Require(RouteT,"doJob");
            Require(CV,"DoJob","get_IsOnWayToDepotForReplacement","get_IsOnWayToDepotForScrap");
            Require(CS,"DoJob");
            Require(typeof(VehicleJob),"DoJob");
            Require(typeof(Line),"DoJobInternal","handleNavigation","navigateToEntityFormLine");
            Require(typeof(RobustNavHelper),"StepNavigation","handleNavigationState","get_IsNavigating","get_TaskToInject");
            Require(RouteP,"get_IsNavigating","get_PfState");
            var run=RouteMethod(typeof(VehicleJob),"DoJob");
            if(run.IsVirtual && !run.IsFinal)throw new NotSupportedException("Virtual vehicle job");
        }
        b.carrier=new CarrierCounts{Mode=mode};
        void Patch(Type t,string method,string via)=>h.Patch(RouteMethod(t,method),
            transpiler:new HarmonyMethod(RouteB,via){priority=Priority.Last});
        if((mode&1)!=0)Patch(RouteB,nameof(CarrierAdvance),nameof(CompileCarrier));
        if((mode&2)!=0)Patch(RouteB,nameof(CarrierJobs),nameof(CompileJobs));
        Patch(RouteT,"SimUpdateInternal",nameof(UseCarrier));
    }
    private static IEnumerable<CodeInstruction> UseCarrier(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        int mode=timeline?.carrier?.Mode??0;
        if((mode&2)!=0)
        {
            var work=c.Single(o=>o.Calls(RouteMethod(RouteT,"doJob")));
            work.opcode=OpCodes.Call;work.operand=RouteMethod(RouteB,nameof(CarrierJobs));
        }
        if((mode&1)==0)return c;
        int i=c.FindIndex(x=>x.Calls(RouteMethod(typeof(FleetDispatch),"Traveling")));
        if(i<0)return c; // The dispatch owner has already removed its branch.
        int end=c.FindIndex(x=>x.Calls(RouteMethod(CV,"SimUpdateInternal")));
        if(i<4 || c[i-4].opcode!=OpCodes.Ldarg_0 || c[i-3].opcode!=OpCodes.Ldarg_0 ||
           (c[i-2].operand as FieldInfo)?.Name!="<Jobs>k__BackingField" || (c[i-1].operand as FieldInfo)?.Name!="m_jobs" ||
           end<=i || c[end+1].opcode!=OpCodes.Ldarg_0 || !c[end+2].Calls(RouteMethod(RouteP,"get_HasJobs")))
            throw new NotSupportedException("Carrier dispatch layout");
        var resume=generator.DefineLabel();c[end+1].labels.Add(resume);
        c.InsertRange(i-4,new[]{
            new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[i-4]),
            new CodeInstruction(OpCodes.Call,RouteMethod(RouteB,nameof(CarrierAdvance))),
            new CodeInstruction(OpCodes.Brtrue,resume)});
        return c;
    }
    // All job types in the proof are exact built-ins and have pure, pinned
    // getters. Do not even inspect the tail after ContainsTrueJob would stop.
    private static int CarrierSlot(Truck v,Jobs jobs)
    {
        var b=active;
        if(b==null || b.used>=b.count || !ReferenceEquals(b.trucks[b.used],v) || b.slots[b.used]<0 ||
           !v.IsSpawned || !v.IsEnabled || v.IsFuelTankEmpty || jobs.IsEmpty)return -1;
        int slot=LookupRoute(v);
        if(slot<0)return -1;
        for(int i=0,n=jobs.Count;i<n;++i)
        {
            var j=jobs[i];
            Type t=j.GetType();
            if(t==typeof(Dock) || t==typeof(Line) || t==typeof(NavigateToJob) || t==typeof(WaitingJob))
            {
                if(!j.IsTrueJob)continue;
            }
            else if(t!=typeof(ChainedNavigationJob) && t!=typeof(CargoPickUpJob) &&
                    t!=typeof(CargoDeliveryJob) && t!=typeof(DumpingJob) && t!=typeof(RefuelSelfJob))return -1;
            return slot;
        }
        return v.Speed.IsZero?-1:slot;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CarrierAdvance(Truck vehicle)=>throw new NotSupportedException("Carrier not compiled");
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CarrierJobs(Truck vehicle)=>throw new NotSupportedException("Carrier jobs not compiled");
    private static IEnumerable<CodeInstruction> CompileCarrier(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var route=CompileRoute(instructions,generator).ToList();
        if(!route[1].Calls(RouteMethod(RouteB,nameof(LookupRoute))) || route[5].opcode!=OpCodes.Blt ||
           route[9].opcode!=OpCodes.Brtrue)
            throw new NotSupportedException("Controller template");
        var c=new List<CodeInstruction>();
        void Emit(OpCode op,object? x=null)=>c.Add(new CodeInstruction(op,x));
        void This()=>Emit(OpCodes.Ldarg_0);
        void Read(Type type,string field){This();Emit(OpCodes.Ldfld,RouteField(type,field));}
        void Zero(Type type,string field){This();Emit(OpCodes.Ldc_I4_0);Emit(OpCodes.Stfld,RouteField(type,field));}
        void Call(Type type,string name)=>Emit(OpCodes.Call,RouteMethod(type,name));
        void Mark(Label label)=>c[c.Count-1].labels.Add(label);
        void Count(string field)
        {
            Emit(OpCodes.Ldsfld,RouteField(RouteB,nameof(active)));Emit(OpCodes.Ldfld,RouteField(RouteB,nameof(carrier)));
            var f=RouteField(typeof(CarrierCounts),field);
            Emit(OpCodes.Dup);Emit(OpCodes.Ldfld,f);Emit(OpCodes.Ldc_I4_1);Emit(OpCodes.Add);Emit(OpCodes.Stfld,f);
        }
        var miss=(Label)route[5].operand;
        var accept=generator.DefineLabel();
        var regular=generator.DefineLabel();var nav=generator.DefineLabel();
        var hash=generator.DeclareLocal(typeof(int));
        This();Read(RouteP,"<Jobs>k__BackingField");Emit(OpCodes.Ldfld,RouteField(CS,"m_jobs"));
        Call(RouteB,nameof(CarrierSlot));
        c.AddRange(route.Skip(2).Take(8)); // slot rejection and ship check
        Read(CV,"<Mafi.Core.Population.IEntityWithWorkers.HasWorkersCached>k__BackingField");Emit(OpCodes.Brfalse,miss);
        Read(CV,"m_ticksWithNoFuel");Emit(OpCodes.Brtrue,miss);
        This();Emit(OpCodes.Ldflda,RouteField(CV,"m_noFuelNotif"));
        Call(typeof(EntityNotificator),"get_IsActive");Emit(OpCodes.Brtrue,miss);
        Read(CG,"Terrain");This();Call(CG,"get_GroundPositionTile2i");Read(CV,"m_currentSurfaceSlimId");
        Call(typeof(FleetDispatch),"SameSurface");Emit(OpCodes.Brfalse,miss);
        This();Call(RouteT,"GetStateHash");Emit(OpCodes.Stloc,hash);
        Read(CV,"m_stateHash");Emit(OpCodes.Ldloc,hash);Emit(OpCodes.Bne_Un,accept);
        // Even a healthy truck can encounter a monitor with external side effects.
        Count(nameof(CarrierCounts.Monitored));Emit(OpCodes.Br,miss);
        This();Mark(accept);Emit(OpCodes.Ldflda,RouteField(CV,"m_timeSinceEngineIdle"));Emit(OpCodes.Initobj,typeof(Duration));
        This();Emit(OpCodes.Ldloc,hash);Emit(OpCodes.Stfld,RouteField(CV,"m_stateHash"));
        Zero(CV,"m_stateHashSameCounter");Zero(CV,"m_zeroSpeedOnRoadTicks");
        This();Emit(OpCodes.Ldc_I4,(int)PathFindingEntityState.DrivingToDestination);
        Emit(OpCodes.Stfld,RouteField(RouteP,"m_prevPfState"));
        This();Call(RouteP,"get_NavigationFailedStreak");Emit(OpCodes.Brtrue,regular);
        Read(RouteP,"m_unstuckFailed");Emit(OpCodes.Brtrue,regular);
        This();Emit(OpCodes.Ldflda,RouteField(RouteP,"m_strugglingToNavigateNotif"));
        Call(typeof(EntityNotificator),"get_IsActive");Emit(OpCodes.Brtrue,regular);
        Zero(RouteP,"m_navigationFailedStepsSinceFirst");Emit(OpCodes.Br,nav);
        int start=c.Count;
        Count(nameof(CarrierCounts.Failed));c[start].labels.Add(regular);
        // Notification observers can invalidate the motion packet. Resume
        // at the precise native path boundary, including its live driver.
        This();Call(RouteP,"SimUpdateInternal");Emit(OpCodes.Ldc_I4_1);Emit(OpCodes.Ret);
        start=c.Count;Count(nameof(CarrierCounts.Moved));c[start].labels.Add(nav);
        c.AddRange(route.Skip(10));
        return c;
    }
    private static IEnumerable<CodeInstruction> CompileJobs(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var source=RouteMethod(typeof(FleetRelay),"BuildWork");
        var body=((IEnumerable<CodeInstruction>)source.Invoke(null,new object[]{instructions,generator})!).ToList();
        var field=RouteField(typeof(CarrierCounts),nameof(CarrierCounts.Loaded));
        if((body[0].operand as FieldInfo)?.Name!="work" || body[3].opcode!=OpCodes.Stsfld)
            throw new NotSupportedException("Relay work template");
        body.RemoveRange(0,4);
        body.InsertRange(0,new[]{
            new CodeInstruction(OpCodes.Ldsfld,RouteField(RouteB,nameof(active))),
            new CodeInstruction(OpCodes.Brfalse,generator.DefineLabel())
        });
        body[2].labels.Add((Label)body[1].operand);
        body.InsertRange(2,new[]{
            new CodeInstruction(OpCodes.Ldsfld,RouteField(RouteB,nameof(active))),
            new CodeInstruction(OpCodes.Ldfld,RouteField(RouteB,nameof(carrier))),
            new CodeInstruction(OpCodes.Dup),new CodeInstruction(OpCodes.Ldfld,field),
            new CodeInstruction(OpCodes.Ldc_I4_1),new CodeInstruction(OpCodes.Add),new CodeInstruction(OpCodes.Stfld,field)
        });
        return AddBerth(body,generator);
    }
}
