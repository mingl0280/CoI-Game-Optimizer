using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Entities.Static;
using Mafi.Core.PathFinding.Goals;
using Mafi.Core.Vehicles;
using Mafi.Core.Vehicles.Jobs;
using Dock=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Entities.Dynamic.Vehicle>;
using Berth=Mafi.Core.Vehicles.VehicleQueue<Mafi.Core.Entities.Dynamic.Vehicle,Mafi.Core.Entities.Static.IStaticEntity>;
using Waiting=Mafi.Collections.Queueue<Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Entities.Dynamic.Vehicle>>;
using Jobs=Mafi.Collections.Queueue<Mafi.Core.Vehicles.Jobs.VehicleJob>;

// The bulk of logistics queues are instantiated as Vehicle (not Truck).
// Recognize the unchanged, productive navigation state at the real job slot
// after fuel. No interface method is patched, so shared generic JIT bodies
// and third-party job classes keep their own queue callbacks.
internal sealed partial class FleetBridge
{
    private static void CheckBerth()
    {
        void Require(Type type,params string[] names)
        {
            foreach(var name in names)
            {
                var m=RouteMethod(type,name);
                if(Harmony.GetPatchInfo(m)?.Owners.Count>0)
                    throw new NotSupportedException("Modified "+type.Name+"."+name);
            }
        }
        Require(typeof(VehicleJob),"get_IsBeingCancelled","get_IsCancelled","get_IsDestroyed");
        Require(typeof(Dock),"get_Vehicle","StartNavigation","handleNavigation","navigateToEntityFormLine","DoJobInternal");
        Require(typeof(Berth),"get_IsEnabled");
        Require(typeof(StaticEntityVehicleGoal),"get_GoalStaticEntity","IsGoalValid");
        Require(typeof(StaticEntity),"get_CenterTile");
        Require(typeof(Entity),"get_IsDestroyed");
        Require(typeof(Jobs),"get_IsEmpty","get_First","Peek");
        Require(typeof(Waiting),"get_IsEmpty","get_First");
        Require(RouteP,"get_NavigationGoal");
        var target=AccessTools.GetDeclaredMethods(typeof(Berth)).Single(x=>x.Name.EndsWith(".GetWaitTargetFor",StringComparison.Ordinal));
        if(target.GetMethodBody()!.GetILAsByteArray()!.Length!=183 || Harmony.GetPatchInfo(target)?.Owners.Count>0)
            throw new NotSupportedException("Modified queue target lookup");
    }

    private static IEnumerable<CodeInstruction> AddBerth(List<CodeInstruction> body,ILGenerator g)
    {
        var D=typeof(Dock);var B=typeof(Berth);var J=typeof(VehicleJob);var H=typeof(RobustNavHelper);
        int fuel=body.FindIndex(x=>x.Calls(RouteMethod(CV,"ConsumeFuelPerUpdate")));
        if(fuel<0 || !body[fuel+2].Calls(RouteMethod(RouteP,"get_Jobs")) || body[fuel+3].opcode!=OpCodes.Stloc)
            throw new NotSupportedException("Fuel and job order");
        var seq=body[fuel+3].operand;
        var lines=g.DeclareLocal(typeof(Jobs));
        var job=g.DeclareLocal(D);var queue=g.DeclareLocal(B);
        var target=g.DeclareLocal(typeof(IStaticEntity));var goal=g.DeclareLocal(typeof(StaticEntityVehicleGoal));
        var waiting=g.DeclareLocal(typeof(Waiting));var nav=g.DeclareLocal(H);
        var ordinary=g.DefineLabel();var checkTip=g.DefineLabel();var noTarget=g.DefineLabel();
        body[fuel+4].labels.Add(ordinary);
        var c=new List<CodeInstruction>();
        void Emit(OpCode op,object? arg=null)=>c.Add(new CodeInstruction(op,arg));
        void Mark(Label l)=>c[c.Count-1].labels.Add(l);
        void Local(object a)=>Emit(OpCodes.Ldloc,a);
        void Field(Type t,string name)=>Emit(OpCodes.Ldfld,RouteField(t,name));
        void Read(LocalBuilder x,string name){Local(x);Field(x.LocalType,name);}
        void Call(Type t,string name)=>Emit(OpCodes.Call,RouteMethod(t,name));
        void Reject()=>Emit(OpCodes.Brtrue,ordinary);
        void Need()=>Emit(OpCodes.Brfalse,ordinary);
        void Exact(LocalBuilder x)
        {
            Emit(OpCodes.Isinst,x.LocalType);Emit(OpCodes.Dup);Emit(OpCodes.Stloc,x);Need();
            if(x.LocalType.IsSealed)return;
            Local(x);Call(typeof(object),"GetType");Emit(OpCodes.Ldtoken,x.LocalType);
            Call(typeof(Type),"GetTypeFromHandle");Emit(OpCodes.Bne_Un,ordinary);
        }
        void Option(LocalBuilder x,string name,bool value=true)
        {
            var f=RouteField(x.LocalType,name);Local(x);Emit(OpCodes.Ldflda,f);
            Call(f.FieldType,value?"get_ValueOrNull":"get_HasValue");
        }
        void Count(string name)
        {
            Emit(OpCodes.Ldsfld,RouteField(RouteB,nameof(active)));Field(RouteB,nameof(carrier));
            var f=RouteField(typeof(CarrierCounts),name);
            Emit(OpCodes.Dup);Emit(OpCodes.Ldfld,f);Emit(OpCodes.Ldc_I4_1);Emit(OpCodes.Add);Emit(OpCodes.Stfld,f);
        }
        Emit(OpCodes.Ldsfld,RouteField(RouteB,nameof(active)));Need();
        Local(seq);Field(CS,"m_jobs");Emit(OpCodes.Stloc,lines);
        Local(lines);Call(typeof(Jobs),"get_IsEmpty");Reject();
        Local(lines);Call(typeof(Jobs),"get_First");Exact(job);
        Count(nameof(CarrierCounts.Freight));
        Local(job);Call(J,"get_IsBeingCancelled");Reject();
        Local(job);Call(J,"get_IsDestroyed");Reject();
        Read(job,"m_state");Emit(OpCodes.Ldc_I4_1);Emit(OpCodes.Bne_Un,ordinary);
        Read(job,"<Vehicle>k__BackingField");Emit(OpCodes.Ldarg_0);Emit(OpCodes.Bne_Un,ordinary);
        Emit(OpCodes.Ldarg_0);Call(RouteP,"get_IsNavigating");Need();

        // RobustNavHelper can only return Running without changing its state.
        Read(job,"m_navHelper");Emit(OpCodes.Stloc,nav);
        Read(nav,"<IsNavigating>k__BackingField");Need();
        Read(nav,"m_state");Reject();
        Read(nav,"m_navStarted");Need();
        Option(nav,"<TaskToInject>k__BackingField",false);Reject();
        Option(nav,"m_vehicle");Emit(OpCodes.Ldarg_0);Emit(OpCodes.Bne_Un,ordinary);

        // Pin the exact queue implementation. A front-of-line truck might
        // need to follow a tip job, which may have its own callbacks.
        Read(job,"m_queue");Exact(queue);
        Read(queue,"<IsEnabled>k__BackingField");Need();
        Read(queue,"WaitingVehicleJobs");Emit(OpCodes.Stloc,waiting);
        Local(waiting);Call(typeof(Waiting),"get_IsEmpty");Emit(OpCodes.Brtrue,checkTip);
        Local(waiting);Call(typeof(Waiting),"get_First");Local(job);Emit(OpCodes.Bne_Un,noTarget);
        Local(queue);Mark(checkTip);var tip=RouteField(B,"m_queueTipJob");Emit(OpCodes.Ldflda,tip);
        Call(tip.FieldType,"get_HasValue");Reject();
        Local(job);Mark(noTarget);var mobile=RouteField(D,"m_vehicleOwner");Emit(OpCodes.Ldflda,mobile);
        Call(mobile.FieldType,"get_HasValue");Reject();
        Option(job,"m_currentVehicleNavigationTarget",false);Reject();
        Option(job,"m_staticOwner");Emit(OpCodes.Dup);Emit(OpCodes.Stloc,target);Need();
        Option(job,"m_currentStaticNavigationTarget");Local(target);Emit(OpCodes.Bne_Un,ordinary);

        // Use only the pinned concrete goal with built-in final entity
        // getters. A moved, replaced or destroyed station restarts stock.
        Emit(OpCodes.Ldarg_0);var key=RouteField(RouteP,"m_navGoal");Emit(OpCodes.Ldflda,key);
        Call(key.FieldType,"get_ValueOrNull");Exact(goal);
        Option(goal,"<GoalStaticEntity>k__BackingField");Local(target);Emit(OpCodes.Bne_Un,ordinary);
        Local(target);Emit(OpCodes.Isinst,typeof(StaticEntity));Need();
        Local(target);Call(typeof(object),"GetType");Emit(OpCodes.Callvirt,RouteMethod(typeof(Type),"get_Module"));
        Emit(OpCodes.Ldtoken,typeof(StaticEntity));Call(typeof(Type),"GetTypeFromHandle");
        Emit(OpCodes.Callvirt,RouteMethod(typeof(Type),"get_Module"));Emit(OpCodes.Bne_Un,ordinary);
        var change=g.DeclareLocal(typeof(bool));
        Local(goal);Emit(OpCodes.Ldarg_0);Emit(OpCodes.Ldloca,change);Call(goal.LocalType,"IsGoalValid");Need();
        Count(nameof(CarrierCounts.Docked));Emit(OpCodes.Ret);
        body.InsertRange(fuel+4,c);
        return body;
    }
}
