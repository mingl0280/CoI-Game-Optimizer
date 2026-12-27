using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Entities.Static;
using Mafi.Core.PathFinding.Goals;
using Mafi.Core.Vehicles;
using Mafi.Core.Vehicles.Excavators;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.Trucks;
using Line=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Vehicles.Trucks.Truck>;
using Dock=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Entities.Dynamic.Vehicle>;
using Berth=Mafi.Core.Vehicles.VehicleQueue<Mafi.Core.Entities.Dynamic.Vehicle,Mafi.Core.Entities.Static.IStaticEntity>;
using MineQueue=Mafi.Core.Vehicles.VehicleQueue<Mafi.Core.Vehicles.Trucks.Truck,Mafi.Core.Entities.Dynamic.Vehicle>;

internal sealed partial class FleetBridge
{
    // Specialize the state that lasts for most of a leg. No change is
    // visible until the real post-fuel job slot. Queue, goal, vehicle and
    // helper must still agree there. A changed tip goes through stock.
    private static void CheckHoldLines()
    {
        CheckHold(typeof(VehicleJob),"DoJob","get_IsDestroyed","get_IsBeingCancelled");
        CheckHold(typeof(RobustNavHelper),"StepNavigation","get_IsNavigating","get_TaskToInject","handleNavigationState");
        CheckHold(RouteP,"get_IsNavigating","get_NavigationGoal","CheckGoalValidityAndRetryNavigationIfNeeded");
        foreach(var j in new[]{typeof(Dock),typeof(Line)})
        {
            CheckHold(j,"DoJobInternal","get_Vehicle","StartNavigation","handleWaiting","handleNavigation","navigateToEntityFormLine");
            if(RouteMethod(j,"StartNavigation").GetMethodBody()?.GetILAsByteArray()?.Length!=522)
                throw new NotSupportedException("Unknown queue navigation "+j);
        }
        foreach(var q in new[]{typeof(MineQueue),typeof(Berth)})
        {
            var name=AccessTools.GetDeclaredMethods(q).Single(x=>x.Name.EndsWith(".GetWaitTargetFor",StringComparison.Ordinal));
            if(name.GetMethodBody()?.GetILAsByteArray()?.Length!=183||
                Harmony.GetPatchInfo(name)?.Owners.Count>0)throw new NotSupportedException("Changed queue resolution");
            CheckHold(q,"get_IsEnabled","get_FirstVehicle","IsFirstVehicle");
        }
        CheckHold(typeof(Mafi.Collections.Queueue<Dock>),"get_First","get_IsEmpty");
        CheckHold(typeof(Mafi.Collections.Queueue<Line>),"get_First","get_IsEmpty");
        CheckHold(typeof(DynamicEntityVehicleGoal),"IsGoalValid","get_GoalVehicle");
        CheckHold(typeof(StaticEntityVehicleGoal),"IsGoalValid","get_GoalStaticEntity");
    }
    private static void InstallHoldLines(Harmony h)
    {
        h.Patch(RouteMethod(typeof(VehicleJob),"DoJob"),
            transpiler:new HarmonyMethod(RouteB,nameof(HoldCall)){priority=Priority.Last-1200});
    }
    private static bool HoldMoving(Truck truck,Vehicle target)
    {
        if((target.GetType()!=RouteT&&target.GetType()!=typeof(Excavator))||
            ReferenceEquals(truck,target)||target.IsDrivingOnRoad||truck.PfTask==null||
            !ReferenceEquals(truck.PfTask.Vehicle,truck))return false;
        var real=RawCache.Goal(truck).Value;
        if(!(real is DynamicEntityVehicleGoal mobile)||real.GetType()!=typeof(DynamicEntityVehicleGoal)||
            !ReferenceEquals(mobile.GoalVehicle.ValueOrNull,target)||!mobile.IsGoalValid(truck,out _))return false;
        ++active!.hold!.Mobile;
        return true;
    }
    private static bool HoldStation(Truck truck,IStaticEntity owner)
    {
        if(!(owner is StaticEntity e)||e.IsDestroyed)return false;
        var live=RawCache.Goal(truck).Value;
        if(!(live is StaticEntityVehicleGoal goal)||live.GetType()!=typeof(StaticEntityVehicleGoal)||
            !ReferenceEquals(RawCache.Owner(goal).Value,e))return false;
        var b=active!;
        int row=b.used-1;
        var cache=b.through!.Stations;
        if((uint)row>=(uint)cache.Length)return false;
        var k=e.GetType();
        if(cache[row]!=k)
        {
            if(k.Module!=RouteT.Module)return false;
            cache[row]=k;
        }
        return ThroughFields.At(goal)==e.CenterTile;
    }
    private static IEnumerable<CodeInstruction> HoldCall(IEnumerable<CodeInstruction> instructions,ILGenerator g)
    {
        var src=instructions.ToList();
        int site=src.FindIndex(x=>x.Calls(RouteMethod(typeof(VehicleJob),"DoJobInternal")));
        if(site<1||src[site-1].opcode!=OpCodes.Ldarg_0||src[site+1].opcode!=OpCodes.Stloc_0||
           src[site].labels.Count!=0||src.Skip(site+1).Any(x=>x.Calls(RouteMethod(typeof(VehicleJob),"DoJobInternal"))))
            throw new NotSupportedException("Changed job entry");
        var fail=g.DefineLabel();var done=g.DefineLabel();var next=g.DefineLabel();
        var c=new List<CodeInstruction>();
        src[site-1].labels.Add(fail);src[site+1].labels.Add(done);
        void Op(OpCode op,object? value=null)=>c.Add(new CodeInstruction(op,value));
        void Mark(Label l)=>c[c.Count-1].labels.Add(l);
        void Local(LocalBuilder x)=>Op(OpCodes.Ldloc,x);
        void Read(LocalBuilder x,string field){Local(x);Op(OpCodes.Ldfld,RouteField(x.LocalType,field));}
        void Option(LocalBuilder x,string field)
        {
            var f=RouteField(x.LocalType,field);Local(x);Op(OpCodes.Ldflda,f);Op(OpCodes.Ldfld,RouteField(f.FieldType,"Value"));
        }
        void Reject()=>Op(OpCodes.Brtrue,fail);
        void Require()=>Op(OpCodes.Brfalse,fail);
        void Equal()=>Op(OpCodes.Bne_Un,fail);
        void Count(string name)
        {
            Op(OpCodes.Ldsfld,RouteField(RouteB,nameof(active)));Op(OpCodes.Ldfld,RouteField(RouteB,nameof(hold)));
            var f=RouteField(typeof(HoldState),name);
            Op(OpCodes.Dup);Op(OpCodes.Ldfld,f);Op(OpCodes.Ldc_I4_1);Op(OpCodes.Add);Op(OpCodes.Stfld,f);
        }
        Op(OpCodes.Volatile);Op(OpCodes.Ldsfld,RouteField(RouteB,nameof(holdMode)));
        Op(OpCodes.Ldc_I4_2);Op(OpCodes.And);Require();
        Op(OpCodes.Ldsfld,RouteField(RouteB,nameof(active)));Require();
        Op(OpCodes.Ldsfld,RouteField(RouteB,nameof(active)));Op(OpCodes.Ldfld,RouteField(RouteB,nameof(hold)));Require();
        void Project(bool line)
        {
            Type t=line?typeof(Line):typeof(Dock);
            Type q=line?typeof(MineQueue):typeof(Berth);
            var current=g.DeclareLocal(t);
            var vehicle=g.DeclareLocal(RouteT);
            var nav=g.DeclareLocal(typeof(RobustNavHelper));
            var queue=g.DeclareLocal(q);
            var waits=g.DeclareLocal(RouteField(q,"WaitingVehicleJobs").FieldType);
            var target=g.DeclareLocal(CV);
            var station=g.DeclareLocal(typeof(IStaticEntity));
            var activePhase=g.DefineLabel();var phaseDone=g.DefineLabel();var checkTip=g.DefineLabel();
            var tipDone=g.DefineLabel();var stable=g.DefineLabel();
            var floor=g.DefineLabel();var box=g.DefineLabel();
            void Exact(Type k)
            {
                Op(OpCodes.Call,RouteMethod(typeof(object),"GetType"));Op(OpCodes.Ldtoken,k);
                Op(OpCodes.Call,RouteMethod(typeof(Type),"GetTypeFromHandle"));Equal();
            }
            Op(OpCodes.Ldarg_0);if(!line)Mark(next);
            Op(OpCodes.Isinst,t);Op(OpCodes.Dup);Op(OpCodes.Stloc,current);Op(OpCodes.Brfalse,line?next:fail);
            if(!t.IsSealed){Local(current);Exact(t);}
            Read(current,"<Vehicle>k__BackingField");Op(OpCodes.Isinst,RouteT);
            Op(OpCodes.Dup);Op(OpCodes.Stloc,vehicle);Require();
            if(!RouteT.IsSealed){Local(vehicle);Exact(RouteT);}
            Read(current,"m_navHelper");Op(OpCodes.Dup);Op(OpCodes.Stloc,nav);Require();
            Option(nav,"<TaskToInject>k__BackingField");Reject();
            Read(current,"m_state");Op(OpCodes.Ldc_I4_1);Op(OpCodes.Beq,activePhase);
            Read(current,"m_state");Op(OpCodes.Ldc_I4_2);Equal();
            Read(nav,"<IsNavigating>k__BackingField");Reject();
            Local(vehicle);Op(OpCodes.Call,RouteMethod(RouteP,"get_IsNavigating"));Reject();Op(OpCodes.Br,phaseDone);
            Local(nav);Mark(activePhase);Op(OpCodes.Ldfld,RouteField(nav.LocalType,"<IsNavigating>k__BackingField"));Require();
            Read(nav,"m_state");Reject();Read(nav,"m_navStarted");Require();
            Option(nav,"m_vehicle");Local(vehicle);Equal();
            Local(vehicle);Op(OpCodes.Call,RouteMethod(RouteP,"get_IsNavigating"));Require();

            // A queue tip is a separate job and can supply a new dynamic
            // goal. Check only the absence of that case without calling it.
            Local(current);Mark(phaseDone);Op(OpCodes.Ldfld,RouteField(t,"m_queue"));
            Op(OpCodes.Isinst,q);Op(OpCodes.Dup);Op(OpCodes.Stloc,queue);Require();
            Local(queue);Exact(line?typeof(TruckQueue):q);
            Read(queue,"<IsEnabled>k__BackingField");Require();
            Read(queue,"WaitingVehicleJobs");Op(OpCodes.Stloc,waits);
            Local(waits);Op(OpCodes.Call,RouteMethod(waits.LocalType,"get_IsEmpty"));Op(OpCodes.Brtrue,checkTip);
            Local(waits);Op(OpCodes.Call,RouteMethod(waits.LocalType,"get_First"));Local(current);Op(OpCodes.Bne_Un,tipDone);
            Local(queue);Mark(checkTip);var tip=RouteField(q,"m_queueTipJob");
            Op(OpCodes.Ldflda,tip);Op(OpCodes.Ldfld,RouteField(tip.FieldType,"Value"));Reject();
            Local(current);Mark(tipDone);Op(OpCodes.Ldfld,RouteField(t,"m_state"));Op(OpCodes.Ldc_I4_2);Op(OpCodes.Bne_Un,stable);
            Read(current,"m_leaveAfterQueueTipJobDone");Op(OpCodes.Brfalse,stable);
            Local(queue);Local(vehicle);Op(OpCodes.Call,RouteMethod(q,"IsFirstVehicle"));Reject();
            Local(current);Mark(stable);var moving=RouteField(t,"m_vehicleOwner");
            Op(OpCodes.Ldflda,moving);Op(OpCodes.Ldfld,RouteField(moving.FieldType,"Value"));Op(OpCodes.Stloc,target);
            Local(target);Op(OpCodes.Brfalse,floor);
            Option(current,"m_currentVehicleNavigationTarget");Local(target);Equal();
            Local(vehicle);Local(target);Op(OpCodes.Call,RouteMethod(RouteB,nameof(HoldMoving)));Require();
            Op(OpCodes.Br,box);
            Local(current);Mark(floor);var mobile=RouteField(t,"m_currentVehicleNavigationTarget");
            Op(OpCodes.Ldflda,mobile);Op(OpCodes.Ldfld,RouteField(mobile.FieldType,"Value"));Reject();
            Option(current,"m_staticOwner");Op(OpCodes.Dup);Op(OpCodes.Stloc,station);Require();
            Option(current,"m_currentStaticNavigationTarget");Local(station);Equal();
            Local(vehicle);Local(station);Op(OpCodes.Call,RouteMethod(RouteB,nameof(HoldStation)));Require();
            Local(current);Mark(box);Op(OpCodes.Ldfld,RouteField(t,"m_state"));Op(OpCodes.Ldc_I4_2);
            var navCount=g.DefineLabel();Op(OpCodes.Bne_Un,navCount);
            Count(nameof(HoldState.Waiting));Op(OpCodes.Nop);Mark(navCount);
            Count(line?nameof(HoldState.Line):nameof(HoldState.Dock));
            Op(OpCodes.Ldc_I4_1);Op(OpCodes.Br,done);
        }
        Project(true);Project(false);
        src.InsertRange(site-1,c);
        return src;
    }
}
