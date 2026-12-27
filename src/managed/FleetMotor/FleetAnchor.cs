using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Utils;
using Mafi.Core.Vehicles.Excavators;
using Mafi.Core.Vehicles.Trucks;

// A second, direct entry for the stationary cohort. Execute the Hold
// admission program at the original Truck or Excavator slot, without
// probing a motion slot first. A missed gate is still write-free.
internal sealed partial class FleetBridge
{
    private sealed class Anchors
    {
        internal int Mode,Truck,Dig,Wait,Same,Recover;
    }
    private Anchors? anchors;
    private static volatile int anchorMode;
    internal static string AnchorReport()
    {
        var a=timeline?.anchors;
        return a==null?"an_mode=0":$"an_mode={a.Mode} an_truck={a.Truck} an_dig={a.Dig} an_wait={a.Wait} an_same={a.Same} an_recover={a.Recover}";
    }
    internal static void SelectAnchor(int mode)
    {
        var b=timeline;var a=b?.anchors;
        if(b==null||a==null||Volatile.Read(ref b.runner)!=0||(uint)mode>3)
            throw new InvalidOperationException("Select Anchor between passes");
        a.Mode=mode;a.Truck=a.Dig=a.Wait=a.Same=a.Recover=0;anchorMode=mode;
    }
    internal static void InstallAnchor(Harmony h)
    {
        var b=timeline??throw new InvalidOperationException("Install timeline first");
        if(b.hold==null||b.anchors!=null||b.runner!=0)throw new NotSupportedException("Anchor needs Hold");
        CheckHold(RouteT,"tryGetJob");
        CheckHold(typeof(WaitHelper),"WaitOne");
        CheckHold(typeof(Entity),"get_IsNotPaused");
        CheckHold(CG,"get_GroundPositionTile2i");
        var patch=Harmony.GetPatchInfo(RouteMethod(CG,"SimUpdateInternal"));
        if(patch!=null&&(patch.Postfixes.Count!=0||patch.Transpilers.Count!=0||patch.Finalizers.Count!=0||
           patch.Prefixes.Count>1||patch.Prefixes.Any(x=>x.PatchMethod!=RouteMethod(RouteB,nameof(DuplexVisit)))))
            throw new NotSupportedException("Changed stationary ground hook");
        CheckHold(RouteD,"get_IsTerrainDisruptionSuppressed","ClearStaleRoadHeightTransition");
        var ground=RouteField(CG,"Prototype").FieldType;
        CheckHold(ground,"get_IsAmphibious","get_DisruptsSurface");
        if(AccessTools.Method(RouteT,"SkipNoMovementMonitoring").DeclaringType!=CV ||
           AccessTools.Method(RouteT,"get_IsTerrainDisruptionSuppressed").DeclaringType!=RouteD ||
           AccessTools.Method(typeof(Excavator),"get_IsTerrainDisruptionSuppressed").DeclaringType!=RouteD)
            throw new NotSupportedException("Unknown stationary override");
        var p=Harmony.GetPatchInfo(RouteMethod(CV,"SimUpdateInternal"));
        if(p==null||p.Prefixes.Count!=0||p.Postfixes.Count!=0||p.Finalizers.Count!=0||
           !p.Transpilers.Any(x=>x.PatchMethod==RouteMethod(RouteB,nameof(HoldVehicle))))
            throw new NotSupportedException("Missing Hold");
        anchorMode=0;b.anchors=new Anchors();
        h.Patch(RouteMethod(RouteB,nameof(AnchorBody)),transpiler:new HarmonyMethod(RouteB,nameof(BuildAnchor)));
        h.Patch(RouteMethod(RouteB,nameof(AnchorRecover)),transpiler:new HarmonyMethod(RouteB,nameof(BuildRecovery)));
        h.Patch(RouteMethod(RouteB,nameof(AnchorFloor)),transpiler:new HarmonyMethod(RouteB,nameof(BuildAnchorFloor)));
        foreach(var t in new[]{RouteT,typeof(Excavator)})
            h.Patch(RouteMethod(t,"SimUpdateInternal"),transpiler:new HarmonyMethod(RouteB,nameof(AnchorCall)){priority=Priority.Last-1900});
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int AnchorBody(Vehicle vehicle)=>throw new NotSupportedException("Missing anchor");
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AnchorRecover(Vehicle vehicle)=>throw new NotSupportedException("Missing recovery");
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AnchorFloor(Vehicle vehicle)=>throw new NotSupportedException("Missing ground");
    private static void AnchorCount(Vehicle vehicle,int kind)
    {
        var a=active!.anchors!;
        if(vehicle is Truck)++a.Truck;else ++a.Dig;
        HoldCount(vehicle,kind);
    }
    private static void AnchorObserve(Vehicle vehicle)
    {
        var b=active!;
        if(!(vehicle is Truck t))return;
        int n=b.used;
        if(n<b.count&&ReferenceEquals(b.trucks[n],t)&&b.slots[n]<0)
        {b.observed![n]=t;b.used=n+1;return;}
        Step(vehicle);
    }

    // Continue at the original recovery block. This path includes the
    // original road-stall diagnostic and hands off to the real pathfinder.
    private static IEnumerable<CodeInstruction> BuildRecovery(IEnumerable<CodeInstruction> instructions,ILGenerator g)
    {
        var m=RouteMethod(CV,"SimUpdateInternal");
        var locals=m.GetMethodBody()!.LocalVariables.Select(x=>g.DeclareLocal(x.LocalType)).ToArray();
        if(locals[0].LocalIndex!=0)throw new NotSupportedException("Recovery stub locals");
        var src=PatchProcessor.GetOriginalInstructions(m,g);
        int stuck=src.FindIndex(x=>x.Calls(RouteMethod(CV,"ShouldGetUnstuck")));
        if(stuck<1 || src[stuck+1].opcode!=OpCodes.Brfalse || src[stuck+2].opcode!=OpCodes.Ldarg_0 ||
           !Equals(src[stuck+3].operand,RouteField(CV,"m_unstuckJobFactory")) ||
           !src[src.Count-2].Calls(RouteMethod(RouteP,"SimUpdateInternal")))
            throw new NotSupportedException("Recovery b640");
        return src.Skip(stuck+2);
    }
    private static IEnumerable<CodeInstruction> BuildAnchorFloor(IEnumerable<CodeInstruction> instructions,ILGenerator g)
    {
        var m=RouteMethod(CG,"SimUpdateInternal");
        var src=PatchProcessor.GetOriginalInstructions(m,g);
        if(src.Count!=48||src[21].opcode!=OpCodes.Ldarg_0||src[21].labels.Count!=3||
           !src[43].Calls(AccessTools.DeclaredMethod(CG,"disruptSurfaceAt",new[]{typeof(Tile2i)})))
            throw new NotSupportedException("Unknown height update");
        var stock=g.DefineLabel();
        var c=new List<CodeInstruction>();
        void Op(OpCode op,object? value=null)=>c.Add(new CodeInstruction(op,value));
        // Unknown or amphibious surface policy, or an outstanding imprint,
        // must get the original update exactly once.
        var quiet=g.DefineLabel();
        Op(OpCodes.Ldarg_0);Op(OpCodes.Ldfld,RouteField(CG,"Prototype"));
        Op(OpCodes.Callvirt,RouteMethod(RouteField(CG,"Prototype").FieldType,"get_DisruptsSurface"));
        Op(OpCodes.Brfalse,quiet);
        Op(OpCodes.Ldarg_0);Op(OpCodes.Ldfld,RouteField(RouteD,"Prototype"));
        Op(OpCodes.Callvirt,RouteMethod(RouteField(CG,"Prototype").FieldType,"get_IsAmphibious"));
        Op(OpCodes.Brtrue,stock);
        Op(OpCodes.Ldarg_0);Op(OpCodes.Ldfld,RouteField(CG,"LastDisruptedTile"));
        Op(OpCodes.Ldarg_0);Op(OpCodes.Call,RouteMethod(CG,"get_GroundPositionTile2i"));
        Op(OpCodes.Call,RouteMethod(typeof(Tile2i),"op_Inequality"));Op(OpCodes.Brtrue,stock);
        // Preserve the periodic height invalidation even on a parked tile.
        Op(OpCodes.Ldarg_0);c[c.Count-1].labels.Add(quiet);
        Op(OpCodes.Call,RouteMethod(RouteB,nameof(DuplexVisit)));
        c.AddRange(src.Take(21));
        Op(OpCodes.Ldsfld,RouteField(RouteB,nameof(active)));
        c[c.Count-1].labels.AddRange(src[21].labels);
        Op(OpCodes.Ldfld,RouteField(RouteB,nameof(anchors)));
        var f=RouteField(typeof(Anchors),nameof(Anchors.Same));
        Op(OpCodes.Dup);Op(OpCodes.Ldfld,f);Op(OpCodes.Ldc_I4_1);Op(OpCodes.Add);Op(OpCodes.Stfld,f);
        Op(OpCodes.Ret);
        Op(OpCodes.Ldarg_0);c[c.Count-1].labels.Add(stock);
        Op(OpCodes.Call,m);Op(OpCodes.Ret);return c;
    }
    private static IEnumerable<CodeInstruction> BuildAnchor(IEnumerable<CodeInstruction> instructions,ILGenerator g)
    {
        var seed=new[]{new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.Call(CV,"ShouldGetUnstuck"),
            new CodeInstruction(OpCodes.Brfalse,g.DefineLabel()),new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldfld,RouteField(CV,"m_unstuckJobFactory"))};
        var c=HoldVehicle(seed,g).ToList();
        int cut=c.IndexOf(seed[0]);
        if(cut<10||!c[cut-2].Calls(RouteMethod(CG,"SimUpdateInternal"))||c[cut-1].opcode!=OpCodes.Ret)
            throw new NotSupportedException("Hold entry shape");
        c.RemoveRange(cut-1,c.Count-cut+1);
        c[c.Count-1].operand=RouteMethod(RouteB,nameof(AnchorFloor));
        c.Single(x=>x.Calls(RouteMethod(RouteB,nameof(HoldCount)))).operand=RouteMethod(RouteB,nameof(AnchorCount));
        int step=c.FindIndex(x=>x.Calls(RouteMethod(RouteB,nameof(Step))));
        if(step<0||c[step+1].opcode!=OpCodes.Pop||c[step+1].labels.Count!=0)throw new NotSupportedException("Hold observation");
        c[step].operand=RouteMethod(RouteB,nameof(AnchorObserve));c.RemoveAt(step+1);
        // A truck with an empty queue always skips the no-progress monitor.
        // Never touch an excavator's virtual monitor, including ATD.
        int monitor=c.FindIndex(x=>x.Calls(RouteMethod(CV,"SkipNoMovementMonitoring")));
        int gate=c.FindIndex(x=>x.Calls(RouteMethod(RouteB,nameof(HoldEntry))));
        if(gate<0 || monitor<gate||c[gate+1].opcode!=OpCodes.Stloc || c[monitor+1].opcode!=OpCodes.Brtrue)
            throw new NotSupportedException("Hold monitor");
        var kind=(LocalBuilder)c[gate+1].operand;
        var invoke=g.DefineLabel();c[monitor-1].labels.Add(invoke);
        c.InsertRange(monitor-1,new[]{new CodeInstruction(OpCodes.Ldloc,kind),new CodeInstruction(OpCodes.Ldc_I4_1),
            new CodeInstruction(OpCodes.Bne_Un,invoke),new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Isinst,RouteT),
            new CodeInstruction(OpCodes.Brtrue,c[monitor+1].operand)});
        void Op(OpCode code,object? arg=null)=>c.Add(new CodeInstruction(code,arg));
        Op(OpCodes.Ldloc,kind);Op(OpCodes.Ret);
        Op(OpCodes.Ldc_I4_0);c[c.Count-1].labels.AddRange(seed[0].labels);Op(OpCodes.Ret);
        Op(OpCodes.Ldsfld,RouteField(RouteB,nameof(active)));c[c.Count-1].labels.AddRange(seed[3].labels);
        Op(OpCodes.Ldfld,RouteField(RouteB,nameof(anchors)));
        var f=RouteField(typeof(Anchors),nameof(Anchors.Recover));
        Op(OpCodes.Dup);Op(OpCodes.Ldfld,f);Op(OpCodes.Ldc_I4_1);Op(OpCodes.Add);Op(OpCodes.Stfld,f);
        Op(OpCodes.Ldarg_0);Op(OpCodes.Call,RouteMethod(RouteB,nameof(AnchorRecover)));Op(OpCodes.Ldc_I4_2);Op(OpCodes.Ret);
        return c;
    }
    private static IEnumerable<CodeInstruction> AnchorCall(IEnumerable<CodeInstruction> instructions,MethodBase original,ILGenerator g)
    {
        var c=instructions.ToList();
        bool truck=original.DeclaringType==RouteT;
        int status=c.FindIndex(x=>x.Calls(RouteMethod(CV,"SimUpdateInternal")));
        if(status<1||c[status+1].opcode!=OpCodes.Ldarg_0)throw new NotSupportedException("Anchor status");
        var resume=g.DefineLabel();var regular=g.DefineLabel();
        int insert=0;
        int probe=c.FindIndex(x=>x.operand is MethodInfo m&&m.Name=="SliceBegin"&&m.DeclaringType==RouteB);
        if(probe>=0)
        {
            if(c[probe+1].opcode!=OpCodes.Nop)throw new NotSupportedException("Slice entry");
            insert=probe+2;
        }
        c[insert].labels.Add(regular);c[status+1].labels.Add(resume);
        var a=new List<CodeInstruction>();
        void Op(OpCode op,object? value=null)=>a.Add(new CodeInstruction(op,value));
        void Read(Type t,string name){Op(OpCodes.Ldarg_0);Op(OpCodes.Ldfld,RouteField(t,name));}
        Op(OpCodes.Volatile);Op(OpCodes.Ldsfld,RouteField(RouteB,nameof(anchorMode)));
        Op(OpCodes.Ldc_I4,truck?1:2);Op(OpCodes.And);Op(OpCodes.Brfalse,regular);
        Read(RouteD,"m_state");Op(OpCodes.Brtrue,regular);
        Op(OpCodes.Ldarg_0);Op(OpCodes.Call,RouteMethod(RouteB,nameof(AnchorBody)));
        if(truck)
        {
            var phase=g.DeclareLocal(typeof(int));Op(OpCodes.Dup);Op(OpCodes.Stloc,phase);Op(OpCodes.Brfalse,regular);
            Op(OpCodes.Ldloc,phase);Op(OpCodes.Ldc_I4_1);Op(OpCodes.Bne_Un,resume);
            Read(RouteT,"m_waitHelper");Op(OpCodes.Ldfld,RouteField(typeof(WaitHelper),"m_currTicks"));
            Op(OpCodes.Ldc_I4_0);Op(OpCodes.Ble,resume);
            Read(RouteT,"m_waitHelper");Op(OpCodes.Call,RouteMethod(typeof(WaitHelper),"WaitOne"));Op(OpCodes.Pop);
            Op(OpCodes.Ldsfld,RouteField(RouteB,nameof(active)));Op(OpCodes.Ldfld,RouteField(RouteB,nameof(anchors)));
            var f=RouteField(typeof(Anchors),nameof(Anchors.Wait));
            Op(OpCodes.Dup);Op(OpCodes.Ldfld,f);Op(OpCodes.Ldc_I4_1);Op(OpCodes.Add);Op(OpCodes.Stfld,f);
            int idle=c.FindIndex(x=>x.Calls(RouteMethod(typeof(Entity),"get_IsNotPaused")))-1;
            if(idle<=status||c[idle].opcode!=OpCodes.Ldarg_0)throw new NotSupportedException("Missing idle statistics");
            var done=g.DefineLabel();c[idle].labels.Add(done);Op(OpCodes.Br,done);
        }
        else Op(OpCodes.Brtrue,resume);
        c.InsertRange(insert,a);return c;
    }
}
