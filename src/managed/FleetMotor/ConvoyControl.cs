using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Roads;

internal sealed partial class FleetBridge
{
    private sealed partial class Convoy
    {
        internal int Selected,Advanced,OnSteer,OnMove;
        internal DrivingEntity? WatchEntity,Moving;
        internal Cabin? Watch,Move;
        internal Cabin? Peek(DrivingEntity v)
        {
            if(Diff!=0||Generation<1||Mode<3||!Index.TryGetValue(v,out int ix))return null;
            var row=Frames[ix];
            if(Volatile.Read(ref row.Published)!=Generation)return null;
            return row.Buffers[(Generation-1)&1].Driver;
        }
    }
    private static bool BeginSteer(DrivingEntity v,out RelTile1f speed)
    {
        speed=default;
        var c=active?.convoy;
        if(c==null)return false;
        c.WatchEntity=null;
        var plan=c.Peek(v);
        if(plan==null||!plan.CanSteer(v))return false;
        ++c.Selected;
        if(c.Mode==3||(c.Selected&127)==0)
        {
            if(plan.CanCompare(v)){c.WatchEntity=v;c.Watch=plan;}
            return false;
        }
        speed=plan.Apply(v);
        return true;
    }
    private static void CheckSteer(DrivingEntity v)
    {
        var c=active?.convoy;
        if(c==null||!ReferenceEquals(c.WatchEntity,v))return;
        ++c.OnSteer;
        if(!c.Watch!.Check(v))++c.Diff;
        c.WatchEntity=null;
    }
    private static bool BeginMove(DrivingEntity v,out Tile2f query)
    {
        query=default;
        var c=active?.convoy;
        if(c==null)return false;
        c.Moving=null;
        var plan=c.Peek(v);
        if(plan==null||!plan.CanShift(v))return false;
        ++c.Advanced;
        if(c.Mode==3||(c.Advanced&127)==0){c.Moving=v;c.Move=plan;return false;}
        Heading(v)=plan.Heading;
        query=plan.Pose.At;
        return true;
    }
    private static void CheckMove(Convoy c,DrivingEntity v,Tile2f query)
    {
        if(!ReferenceEquals(c.Moving,v))return;
        ++c.OnMove;
        if(c.Move!.Pose.At!=query||v.Direction!=c.Move.Heading)++c.Diff;
        c.Moving=null;
    }
    private static void InstallPilot(Harmony h,MethodInfo move)
    {
        var control=RouteMethod(RouteD,"handleDrivingForwardsOnRoad");
        if(control.GetMethodBody()?.GetILAsByteArray()?.Length!=559 ||
            Harmony.GetPatchInfo(control)?.Owners.Count>0)throw new NotSupportedException("Changed road phase");
        foreach(var m in AccessTools.GetDeclaredMethods(RouteD))
        {
            bool advance=m.Name.Contains("advanceTargetAlongRoadIfNeeded");
            if(!advance && m.Name!="get_SteeringAngle" && m.Name!="get_DrivingData" && m.Name!="get_Speed" &&
                m.Name!="steerTowardsGoal" && m.Name!="steerTowards" && m.Name!="getRequiredSteeringAngleFor" &&
                m.Name!="isTargetUnreachable" && m.Name!="getRelativeTurnCenter")continue;
            var p=Harmony.GetPatchInfo(m);
            if(p==null||p.Owners.Count==0)continue;
            if(p.Prefixes.Count==0 && p.Postfixes.Count==0 && p.Finalizers.Count==0 && p.Transpilers.Count==1)
            {
                var patch=p.Transpilers[0].PatchMethod;
                if(advance && patch.DeclaringType==typeof(CoISimProfiler.FleetRoadIndex) && patch.Name=="Watch")continue;
                if(m.Name=="getRelativeTurnCenter" && patch.DeclaringType==typeof(CoISimProfiler.WaveMotion) && patch.Name=="Movement")continue;
            }
            throw new NotSupportedException("Changed road control "+m.Name);
        }
        foreach(var type in new[]{typeof(RoadEntityBase),typeof(RoadEntityProtoBase),typeof(DrivingData),typeof(DynamicGroundEntity)})
            foreach(var m in AccessTools.GetDeclaredMethods(type))
                if((m.Name=="get_RoadProto"||m.Name=="get_MaxVehicleSpeedPerTick"||m.Name=="get_AxlesDistance"||
                    m.Name=="GetTransformedLane"||m.Name=="GetTransformedLanes"||
                    m.Name=="get_Direction"||m.Name=="set_Direction"||m.Name=="get_Position2f")&&Harmony.GetPatchInfo(m)?.Owners.Count>0)
                    throw new NotSupportedException("Changed road model "+m.Name);
        Cabin.Prepare();
        h.Patch(control,transpiler:new HarmonyMethod(RouteB,nameof(ControlCalls)));
        h.Patch(move,transpiler:new HarmonyMethod(RouteB,nameof(MovementCalls)){priority=Priority.Last});
    }
    private static IEnumerable<CodeInstruction> ControlCalls(IEnumerable<CodeInstruction> instructions,ILGenerator gen)
    {
        var c=instructions.ToList();
        if(c.Count!=173 || !c[60].labels.Contains((Label)c[23].operand) ||
            (c[154].operand as MethodInfo)?.Name!="steerTowardsGoal"||c[156].opcode!=OpCodes.Ldarg_0)
            throw new NotSupportedException("Road control boundary");
        var slow=gen.DefineLabel();var done=gen.DefineLabel();
        c[156].labels.Add(done);
        c.InsertRange(156,new[]{new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.Call(RouteB,nameof(CheckSteer))});
        var entry=new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[60]);
        c[60].labels.Add(slow);
        c.InsertRange(60,new[]{entry,CodeInstruction.LoadLocal(3,true),CodeInstruction.Call(RouteB,nameof(BeginSteer)),
            new CodeInstruction(OpCodes.Brfalse,slow),new CodeInstruction(OpCodes.Br,done)});
        return c;
    }
    private static IEnumerable<CodeInstruction> MovementCalls(IEnumerable<CodeInstruction> instructions,ILGenerator gen)
    {
        var c=instructions.ToList();
        if(c.Count!=135 || !c[20].labels.Contains((Label)c[18].operand) ||
            c[114].opcode!=OpCodes.Stloc_1 || c[115].opcode!=OpCodes.Ldarg_0)
            throw new NotSupportedException("Road pose boundary");
        var done=gen.DefineLabel();
        c[115].labels.Add(done);
        var entry=new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[20]);
        c.InsertRange(20,new[]{entry,CodeInstruction.LoadLocal(1,true),CodeInstruction.Call(RouteB,nameof(BeginMove)),
            new CodeInstruction(OpCodes.Brtrue,done)});
        return c;
    }
}
