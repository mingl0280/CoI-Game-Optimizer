using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports;
using Mafi.Core.Simulation;
using Ring = Mafi.Collections.Queueue<Mafi.Core.Factory.Transports.TransportedProductMutable>;

namespace CoISimProfiler;

internal static partial class Flux
{
    private static void Require(bool ok,string source)
    {
        if(!ok) throw new NotSupportedException("Flux requires an audited build of "+source);
    }
    private static MethodInfo Clean(MethodInfo m)
    {
        if(m==null || Harmony.GetPatchInfo(m)?.Owners.Count>0)
            throw new NotSupportedException("Flux overlap / missing "+m);
        return m;
    }
    private static void Bind()
    {
        var t=typeof(Transport);
        var dm=new DynamicMethod("CSL_FluxAccount",typeof(void),new[]{t,typeof(Map),typeof(int)},typeof(Flux),true);
        var method=AccessTools.DeclaredMethod(typeof(Flux),nameof(Account));
        var parameters=method.GetParameters();
        var il=dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldarg_2);
        int i=3;
        foreach(var name in new[]{"m_productivityCounter","m_electricityConsumer","m_canWorkOnLowPower",
                    "m_powerLow","<IsMoving>k__BackingField","<MovedStepsTotal>k__BackingField"})
        {
            var field=AccessTools.Field(t,name);
            Require(field!=null && !field.IsStatic && field.FieldType.MakeByRefType()==parameters[i++].ParameterType,name);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda,field!);
        }
        il.Emit(OpCodes.Call,method); il.Emit(OpCodes.Ret);
        packedTick=(Action<Transport,Map,int>)dm.CreateDelegate(typeof(Action<Transport,Map,int>));
    }
    private static Func<Exception,bool,bool>? outdated;
    private static Action<Type,string,Exception>? genericFail;
    private static void BindErrors(MethodInfo target,bool revised)
    {
        // Bind through the installed manager's own references. The older
        // common assembly does not have these APIs at all.
        outdated=null; genericFail=null;
        if(!revised) return;
        var handlers=PatchProcessor.GetOriginalInstructions(target).Select(op=>op.operand).OfType<MethodInfo>()
            .Where(m=>m.DeclaringType?.FullName=="Mafi.CaughtErrors").Distinct().ToArray();
        Require(handlers.Length==2,"simulation exception handlers");
        var likely=handlers.Single(m=>m.Name=="IsLikelyFromOutdatedAssembly");
        var report=handlers.Single(m=>m.Name=="ReportGenericFail");
        outdated=(Func<Exception,bool,bool>)likely.CreateDelegate(typeof(Func<Exception,bool,bool>));
        genericFail=(Action<Type,string,Exception>)report.CreateDelegate(typeof(Action<Type,string,Exception>));
    }
    private static void ReportFailure(IEntityWithSimUpdate item,Exception error)
    {
        Log.Exception(error,"Exception thrown in entity sim update.");
        if(outdated!=null && outdated(error,false))
            genericFail!(item.GetType(),"SimUpdate",error);
    }
    internal static void Install(Harmony h) => InstallRoster(h,false);
    private static void InstallRoster(Harmony h,bool resident,int features=0)
    {
        Reset();
        const string gate="Mafi.Core.Ports.IEntityWithPortsEarlyExit.CouldReceiveFromPortEarlyExit";
        const string tick="Mafi.Core.Entities.IEntityWithSimUpdate.SimUpdate";
        var t=typeof(Transport); var z=typeof(MiniZipper);
        Guid core=t.Module.ModuleVersionId, common=typeof(Ring).Module.ModuleVersionId;
        bool classic=core==new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") &&
                     common==new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19");
        bool revised=core==new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") &&
                     common==new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b");
        Require((classic || revised) &&
             AccessTools.DeclaredMethod(t,tick).GetMethodBody()?.GetILAsByteArray()?.Length==(revised?399:387) &&
             z.IsSealed && AccessTools.Field(t,"m_products").IsInitOnly,"assemblies");
        var roster=AccessTools.DeclaredMethod(typeof(EntitiesManager),"simUpdate");
        Require(roster.GetMethodBody()?.GetILAsByteArray()?.Length==(revised?836:773) &&
                !(Harmony.GetPatchInfo(roster)?.Transpilers.Count>0),"manager");
        BindErrors(roster,revised);
        var enter=Clean(AccessTools.DeclaredMethod(t,"receiveFromPort"));
        var accept=Clean(AccessTools.DeclaredMethod(z,"Mafi.Core.Ports.IEntityWithPorts.ReceiveAsMuchAsFromPort"));
        var movement=Clean(AccessTools.DeclaredMethod(t,"tryMoveProducts"));
        foreach(var m in new[]{Clean(AccessTools.DeclaredMethod(t,gate)),Clean(AccessTools.DeclaredMethod(z,gate))})
        {
            Require(m.DeclaringType!.GetInterfaceMap(typeof(IEntityWithPortsEarlyExit)).TargetMethods.Single()==m,"gate");
            foreach(var op in PatchProcessor.GetOriginalInstructions(m))
                if(op.operand is MethodInfo helper) Clean(helper);
        }
        foreach(var dep in new[]{AccessTools.DeclaredMethod(t,tick),AccessTools.DeclaredMethod(t,"trySendToOutput"),
            AccessTools.DeclaredMethod(z,"SimUpdate"), AccessTools.DeclaredMethod(z,"trySendFromSlot"),
            AccessTools.PropertyGetter(typeof(Entity),"IsDestroyed"),AccessTools.PropertyGetter(typeof(Entity),"IsEnabled"),
            AccessTools.PropertyGetter(typeof(Entity),"IsNotEnabled"),AccessTools.PropertyGetter(typeof(SimLoopEvents),"CurrentStep"),
            AccessTools.PropertyGetter(t,"IsMoving"),AccessTools.PropertySetter(t,"IsMoving"),
            AccessTools.PropertyGetter(t,"IsProductsRemovalInProgress"),AccessTools.PropertyGetter(t,"TransportedProducts"),
            AccessTools.PropertyGetter(t,"RecentlyExitedProduct"),AccessTools.PropertyGetter(t,"IsTooLongTransportNotificationOn"),
            AccessTools.DeclaredMethod(typeof(ElectricityConsumer),"CanConsume")
        }) Clean(dep);
        Require(enter.GetMethodBody()?.GetILAsByteArray()?.Length==560 &&
                accept.GetMethodBody()?.GetILAsByteArray()?.Length==358 &&
                movement.GetMethodBody()?.GetILAsByteArray()?.Length==542,"receive");
        move=(Func<Transport,bool>)movement.CreateDelegate(typeof(Func<Transport,bool>));
        Bind();
        // Rare edits are structural barriers. No need to reason about both
        // sides of a split/merge or about mutable ports during reconnection.
        var barriers=new List<MethodInfo>();
        foreach(string name in new[]{"initAfterLoad","destroyMixedPilesWithoutMembers","updateProperties",
              "setTrajectory","resetTrajectory","updateEndStopIndex","OnPortConnectionChanged",
              "squeezeProductsOntoTrajectory","buildPorts","OnDestroy","ClearTransportedProducts",
              "TransferProductsSharedStart","TransferProductsSharedEnd","realignProductsToNewTrajectory",
              "removeProductOfType","TryReverse","TryChangeDirectionAtStart","TryChangeDirectionAtEnd",
              "Mafi.Core.Factory.Transports.ITransportFriend.InsertNewProduct"})
            barriers.Add(Clean(AccessTools.DeclaredMethod(t,name)));
        foreach(string name in new[]{"initialize","OnPortConnectionChanged","recomputePortInfo","clearAllProducts","OnDestroy"})
            barriers.Add(Clean(AccessTools.DeclaredMethod(z,name)));
        var installed=new List<(MethodInfo,MethodInfo)>();
        void Hook(MethodInfo target,string name,bool prefix=false)
        {
            var method=AccessTools.DeclaredMethod(typeof(Flux),name);
            var patch=new HarmonyMethod(method);
            installed.Add((target,method));
            if(prefix) h.Patch(target,prefix:patch);
            else h.Patch(target,transpiler:patch);
        }
        try
        {
            foreach(var barrier in barriers) Hook(barrier,nameof(Invalidate),true);
            if(resident) ResidentPorts.Install(h,features);
            else
            {
            Hook(enter,nameof(Receive));
            Hook(accept,nameof(Receive));
            }
            Hook(roster,nameof(Inject));
        }
        catch
        {
            foreach(var pair in installed) h.Unpatch(pair.Item1,pair.Item2);
            Reset();
            throw;
        }
    }
    private static IEnumerable<CodeInstruction> Receive(IEnumerable<CodeInstruction> instructions,MethodBase original)
    {
        var c=instructions.ToList();
        void Before(int i)
        {
            c.InsertRange(i,new[]{
                new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[i]),
                CodeInstruction.Call(typeof(Flux),nameof(Write))});
        }
        if(original.DeclaringType==typeof(Transport))
        {
            // Actual writes, including stacking into an existing tail. The
            // failed space, type and mixed-member checks are left untouched.
            Require(c[70].opcode==OpCodes.Ldloc_1 && c[120].opcode==OpCodes.Ldarga_S,"belt receipt");
            Before(120); Before(70);
        }
        else
        {
            // All successful hub branches converge on the total increment.
            // No calls out can occur between a slot store and this point.
            int final=c.FindLastIndex(o=>o.opcode==OpCodes.Stfld && (o.operand as FieldInfo)?.Name=="m_quantityInInputBuffer");
            Require(final>5 && c[final-5].opcode==OpCodes.Ldarg_0 &&
                    c[final-4].opcode==OpCodes.Ldarg_0 && c[final-3].opcode==OpCodes.Ldfld &&
                    (c[final-1].operand as MethodInfo)?.Name=="op_Addition","hub receipt");
            Before(final-5);
        }
        return c;
    }

    // Keep the game's timed branch, cursor creation/disposal, validation
    // and exception boundaries intact. Only the normal foreach can opt in.
    private static IEnumerable<CodeInstruction> Inject(IEnumerable<CodeInstruction> instructions,ILGenerator il)
    {
        var code=instructions.ToList();
        var list=AccessTools.Field(typeof(EntitiesManager),"m_entitiesWithSimUpdate").FieldType;
        var cursor=list.GetNestedType("EnumeratorClass",BindingFlags.NonPublic|BindingFlags.Public)!
            .MakeGenericType(list.GetGenericArguments());
        var it=il.DeclareLocal(cursor);
        int get=code.FindLastIndex(c=>c.operand is MethodInfo m && m.DeclaringType==list && m.Name=="GetEnumerator");
        int start=get+2;
        int next=code.FindIndex(start,c=>(c.operand as MethodInfo)?.Name=="MoveNext");
        Require(get>=0 && code[get+1].opcode==OpCodes.Stloc_S && code[start].opcode==OpCodes.Br &&
            code[start].blocks.Count==1 && code[start].blocks[0].blockType==ExceptionBlockType.BeginExceptionBlock &&
            (code[start+2].operand as MethodInfo)?.Name=="get_Current" &&
            next>start && code[next+1].opcode==OpCodes.Brtrue && code[next+2].opcode==OpCodes.Leave &&
            code[next+3].blocks.Any(b=>b.blockType==ExceptionBlockType.BeginFinallyBlock),"cursor");
        var original=il.DefineLabel();
        var first=CodeInstruction.LoadField(typeof(Flux),nameof(enabled))
            .MoveBlocksFrom(code[start]).MoveLabelsFrom(code[start]);
        code[start].labels.Add(original);
        code.InsertRange(start,new[]{
            first,new CodeInstruction(OpCodes.Brfalse,original),
            new CodeInstruction(OpCodes.Ldloc,code[get+1].operand),
            new CodeInstruction(OpCodes.Isinst,cursor),new CodeInstruction(OpCodes.Stloc,it),
            new CodeInstruction(OpCodes.Ldloc,it),new CodeInstruction(OpCodes.Brfalse,original),
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldloc,it),CodeInstruction.LoadField(cursor,"m_index",true),
            new CodeInstruction(OpCodes.Ldloc,it),CodeInstruction.LoadField(cursor,"m_maxIndex",true),
            new CodeInstruction(OpCodes.Ldloc,it),CodeInstruction.LoadField(cursor,"m_lyst"),
            CodeInstruction.LoadField(list,"m_items",true),
            CodeInstruction.Call(typeof(Flux),nameof(CircuitWalk)),
            new CodeInstruction(OpCodes.Brfalse,original),
            new CodeInstruction(OpCodes.Leave,code[next+2].operand)
        });
        return code;
    }
}
