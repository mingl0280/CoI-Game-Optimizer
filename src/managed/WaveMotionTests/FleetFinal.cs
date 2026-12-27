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
using Mafi.Core.PathFinding;
using Mafi.Core.Vehicles.Trucks;

// The worker publishes both possible end states. At the real driving slot
// the main thread still does every admission and world check, including the
// current collision result, prior-tile occupancy and goal tolerance. Only a
// fully silent straight-line branch may write backing fields in one pass.
internal sealed partial class FleetBridge
{
    private struct Finish
    {
        internal Tile2f At;
        internal Tile2i Before;
        internal AngleDegrees1f Heading;
        internal Fix32 Speed,Wheel;
        internal Mafi.RelTile1f Gap;
        internal bool Valid,Crossed;
    }
    private sealed class FinishRows
    {
        internal readonly Finish[] Rows;
        internal Truck? Written;
        internal int Planned,NoEvent,Crossings,Busy,Near;
        internal FinishRows(int capacity)=>Rows=new Finish[2*capacity];
    }
    private FinishRows? final;
    private static class EndFields
    {
        internal static readonly AccessTools.FieldRef<DrivingEntity,RelTile1f> Tolerance=
            Field<DrivingEntity,RelTile1f>("m_targetTolerance");
    }
    internal static string FinalReport()
    {
        var s=timeline?.final;
        return s==null?"finish_count=0":$"finish_count={s.Planned} finish_apply={s.NoEvent} finish_visit={s.Crossings} finish_busy={s.Busy} finish_near={s.Near}";
    }
    internal static void InstallFinal(Harmony h)
    {
        var b=timeline??throw new InvalidOperationException("Install timeline before final writes");
        if(b.runner!=0 || b.final!=null || !WaveMotion.StrideRoutes())throw new InvalidOperationException("Need ordered route and timeline");
        void Require(Type type,params string[] names)
        {
            foreach(string n in names)
            {
                var list=AccessTools.GetDeclaredMethods(type).Where(m=>m.Name==n).ToList();
                if(list.Count==0 || list.Any(m=>Harmony.GetPatchInfo(m)?.Owners.Count>0))
                    throw new NotSupportedException("Modified "+type.Name+"."+n);
            }
        }
        Require(typeof(SmoothDriver),"set_Speed","set_LastStepSpeed","SetSpeed","StartUpdate");
        Require(RouteD,"OnNewTile2iVisited","get_LastValidPosition","set_LastValidPosition","set_PreLastValidPosition","IsPathable","reachedGoal");
        Require(CG,"SetGroundPosition","OnNewTile2iVisited");
        Require(typeof(VehiclePathFindingParams),"ConvertToCornerTileSpace");
        Require(typeof(ClearancePathabilityProvider),"IsPathable");
        if(AccessTools.Method(RouteT,"OnNewTile2iVisited").DeclaringType!=RouteD ||
            AccessTools.Method(RouteT,"IsPathable").DeclaringType!=RouteD)
            throw new NotSupportedException("Vehicle tile override");
        b.final=new FinishRows(b.trucks.Length);
        var tolerance=EndFields.Tolerance;
        if(tolerance==null)throw new InvalidOperationException();
        void Patch(Type type,string method,string via)=>h.Patch(RouteMethod(type,method),
            transpiler:new HarmonyMethod(RouteB,via){priority=Priority.Last});
        Patch(RouteB,nameof(ApplyFinal),nameof(CompileFinal));
        h.Patch(RouteMethod(typeof(CurrentFleet),"SolveRows"),postfix:new HarmonyMethod(RouteB,nameof(WorkerFinal)));
        Patch(RouteB,nameof(Commit),nameof(JoinFinal));
        Patch(RouteD,"SimUpdateInternal",nameof(EndFinal));
        if(b.carrier!=null && (b.carrier.Mode&1)!=0)Patch(RouteB,nameof(CarrierAdvance),nameof(EndFinal));
        else if(b.routeMetrics!=null)Patch(RouteB,nameof(ExecuteRoute),nameof(EndFinal));
    }

    private static void WorkerFinal(CurrentFleet __instance,int begin,int last)
    {
        var b=timeline;
        if(b?.final==null || !ReferenceEquals(__instance,b.kernel))return;
        var rows=b.final.Rows;
        for(int i=begin;i<last;++i)
        {
            ref var a=ref __instance.Outputs[i];
            if(!a.Ready)continue;
            ref var p=ref __instance.Inputs[i];
            ref var t=ref __instance.Fleet[i];
            Prepare(in p,in t,in a,in a.Open,ref rows[2*i]);
            if(a.Open.Speed==a.Blocked.Speed)rows[2*i+1]=rows[2*i];
            else Prepare(in p,in t,in a,in a.Blocked,ref rows[2*i+1]);
        }
    }
    private static void Prepare(in CurrentFleet.Packet p,in CurrentFleet.Tune t,
        in CurrentFleet.ActionPair a,in CurrentFleet.Pose pose,ref Finish row)
    {
        row.Valid=false;
        if(pose.At==p.Start || pose.Speed<0 || pose.Speed>t.Max || a.Wheel.Abs()>t.Steer)return;
        row.Before=p.Start.Tile2i;
        row.At=pose.At;
        row.Crossed=row.Before!=row.At.Tile2i;
        row.Heading=pose.Arc?(p.Heading+pose.Angle).Normalized:pose.Angle;
        row.Speed=pose.Speed;
        row.Wheel=a.Wheel;
        row.Gap=new RelTile1f((a.Goal-row.At).Length);
        row.Valid=true;
    }
    private bool FinishNow(Truck truck,int slot,bool open)
    {
        var s=final!;
        s.Written=null;
        ref var row=ref s.Rows[2*slot+(open?0:1)];
        ++s.Planned;
        if(!row.Valid || row.Gap<=EndFields.Tolerance(truck)){++s.Near;return false;}
        if(row.Crossed)
        {
            if(!WaveMotion.ProveOld(truck.PathabilityProvider,Footprint(truck),row.Before)){++s.Busy;return false;}
            ++s.Crossings;
        }
        ApplyFinal(truck,ref row);
        s.Written=truck;
        return true;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ApplyFinal(Truck truck,ref Finish row)=>throw new NotSupportedException("Write program not installed");

    private static IEnumerable<CodeInstruction> CompileFinal(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=new List<CodeInstruction>();
        var motor=typeof(SmoothDriver);
        void Emit(OpCode op,object? arg=null)=>c.Add(new CodeInstruction(op,arg));
        void This()=>Emit(OpCodes.Ldarg_0);
        void Read(string n){Emit(OpCodes.Ldarg_1);Emit(OpCodes.Ldfld,RouteField(typeof(Finish),n));}
        void Set(Type t,string n)=>Emit(OpCodes.Stfld,RouteField(t,n));
        void Driver(string name,string field)
        {
            This();Emit(OpCodes.Ldfld,RouteField(RouteD,name));Emit(OpCodes.Dup);Emit(OpCodes.Dup);
            Emit(OpCodes.Ldfld,RouteField(motor,"<Speed>k__BackingField"));Set(motor,"<LastStepSpeed>k__BackingField");
            Read(field);Set(motor,"<Speed>k__BackingField");
        }
        Driver("m_speedDriver",nameof(Finish.Speed));Driver("m_steeringDriver",nameof(Finish.Wheel));
        var dist=RouteField(RouteD,"<LifetimeDistanceTraveled>k__BackingField");
        var plus=AccessTools.DeclaredMethod(typeof(Fix64),"op_Addition",new[]{typeof(Fix64),typeof(Fix32)});
        if(plus==null)throw new NotSupportedException("Missing distance operator");
        This();This();Emit(OpCodes.Ldfld,dist);Read(nameof(Finish.Speed));Emit(OpCodes.Call,plus);Emit(OpCodes.Stfld,dist);
        This();Read(nameof(Finish.Heading));Set(CG,"<Direction>k__BackingField");
        This();Read(nameof(Finish.At));Set(CG,"m_groundPosition");This();Emit(OpCodes.Ldc_I4_0);Set(CG,"m_isHeightComputed");
        var done=generator.DefineLabel();
        Read(nameof(Finish.Crossed));Emit(OpCodes.Brfalse,done);
        This();This();Emit(OpCodes.Ldfld,RouteField(RouteD,"<LastValidPosition>k__BackingField"));
        Set(RouteD,"<PreLastValidPosition>k__BackingField");
        This();Read(nameof(Finish.Before));Set(RouteD,"<LastValidPosition>k__BackingField");
        Emit(OpCodes.Ret);c[c.Count-1].labels.Add(done);
        return c;
    }

    private static IEnumerable<CodeInstruction> JoinFinal(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        int answer=c.FindIndex(x=>(x.operand as MethodInfo)?.Name=="IsTileFullyPathable")+1;
        int write=c.FindIndex(x=>(x.operand as MethodInfo)?.Name=="StartUpdate")-1;
        int end=c.FindIndex(x=>(x.operand as FieldInfo)?.Name==nameof(Applied));
        if(answer<=0 || write<=answer || end<=write || !c[answer].opcode.Name!.StartsWith("stloc",StringComparison.Ordinal))
            throw new NotSupportedException("Unexpected driver write boundary");
        var op=c[answer].opcode;
        var read=op==OpCodes.Stloc_0?OpCodes.Ldloc_0:op==OpCodes.Stloc_1?OpCodes.Ldloc_1:
            op==OpCodes.Stloc_2?OpCodes.Ldloc_2:op==OpCodes.Stloc_3?OpCodes.Ldloc_3:
            op==OpCodes.Stloc_S?OpCodes.Ldloc_S:OpCodes.Ldloc;
        if((c[end-1].opcode!=OpCodes.Dup && c[end-1].opcode!=OpCodes.Ldarg_0) || c[end-2].opcode!=OpCodes.Ldarg_0)
            throw new NotSupportedException("Commit counter boundary "+string.Join(", ",c.Skip(end-4).Take(7)));
        var next=generator.DefineLabel();c[end-2].labels.Add(next);
        c.InsertRange(write,new[]{
            new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[write]),new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Ldarg_2),new CodeInstruction(read,c[answer].operand),
            new CodeInstruction(OpCodes.Call,RouteMethod(RouteB,nameof(FinishNow))),
            new CodeInstruction(OpCodes.Brtrue,next)});
        return c;
    }
    private static bool FinalApplied(DrivingEntity v)
    {
        var s=active?.final;
        if(s==null || !ReferenceEquals(s.Written,v))return false;
        s.Written=null;++s.NoEvent;
        return true;
    }
    private static IEnumerable<CodeInstruction> EndFinal(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        int entry=c.FindIndex(x=>x.Calls(RouteMethod(RouteB,nameof(DriveSlot))) || x.Calls(RouteMethod(RouteB,nameof(Step))));
        if(entry<0)return c;
        int i=c.FindIndex(entry+1,x=>x.opcode==OpCodes.Ldfld && (x.operand as FieldInfo)?.Name=="m_state")-1;
        if(c[entry].Calls(RouteMethod(RouteB,nameof(Step))))
            i=c.FindIndex(x=>x.labels.Contains((Label)c[entry+1].operand));
        int j=c.FindIndex(entry+1,x=>(x.operand as FieldInfo)?.Name=="m_previousState")-2;
        if(i<=entry || j<=i || c[i].opcode!=OpCodes.Ldarg_0 || c[j].opcode!=OpCodes.Ldarg_0)
            throw new NotSupportedException("Driver tail boundary");
        var next=generator.DefineLabel();c[j].labels.Add(next);
        c.InsertRange(i,new[]{
            new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[i]),
            new CodeInstruction(OpCodes.Call,RouteMethod(RouteB,nameof(FinalApplied))),
            new CodeInstruction(OpCodes.Brtrue,next)});
        return c;
    }
}
