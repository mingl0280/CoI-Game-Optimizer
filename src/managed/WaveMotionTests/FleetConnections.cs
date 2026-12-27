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
using Mafi.Core.Entities.Static;
using Mafi.Core.PathFinding;
using Mafi.Core.PathFinding.Goals;
using Mafi.Core.Roads;
using Mafi.Core.Vehicles.Excavators;
using Mafi.Core.Vehicles.Trucks;

// Widen Through at the existing live goal check. A terrain path may end at
// a road entrance or track a moving vehicle. Only accept built-in reads
// proven free of writes. Effects, invalidation, dirty chunks, unloadable
// targets and all third-party implementations retain their original order.
internal sealed partial class FleetBridge
{
    private sealed class CrossingInfo
    {
        internal int Road,Mobile,Tile,Refused,NotValid,Blocked;
    }
    private CrossingInfo? cross;
    internal static string ConnectionReport()
    {
        var p=timeline?.cross;
        return p==null?"conn_mode=0":$"conn_mode=1 conn_road={p.Road} conn_mobile={p.Mobile} conn_tile={p.Tile} "+
            $"conn_other={p.Refused} conn_invalid={p.NotValid} conn_block={p.Blocked}";
    }
    internal static void InstallConnections(Harmony h)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline first");
        if(b.through==null || b.cross!=null || b.trace!=null || b.runner!=0)
            throw new NotSupportedException("Install connections after Through and before Trace");
        void Pin(Type t,params string[] names)
        {
            foreach(var n in names)
            {
                var m=AccessTools.Method(t,n);
                if(m==null || Harmony.GetPatchInfo(m)?.Owners.Count>0)throw new NotSupportedException("Patched "+t.Name+"."+n);
            }
        }
        var pf=typeof(VehiclePathFindingTask);
        var result=pf.GetNestedType("PathFindingResult",BindingFlags.Public|BindingFlags.NonPublic)
            ??throw new NotSupportedException("Unknown path task");
        Pin(result,"get_ResultStatus","get_Task","get_GoalRawTile");
        Pin(pf,"get_MaxRetries","get_ExtraTolerancePerRetry","get_PathFindingParams","get_Vehicle","get_Result");
        Pin(RouteP,"get_PathFindingResult","get_PathFindingParams","get_PfTask");
        Pin(RouteD,"get_Target","get_IsDriving","get_IsDrivingOnRoad");
        Pin(CG,"get_GroundPositionTile2i","get_IsSpawned","get_Position2f");
        Pin(typeof(Entity),"get_IsDestroyed","get_IsEnabled");
        Pin(typeof(StaticEntity),"get_ConstructionState");
        Pin(typeof(Excavator),"get_MaxServiceRadius");
        Pin(typeof(DynamicEntityVehicleGoal),"get_GoalVehicle","IsGoalValid");
        Pin(typeof(TilePositionVehicleGoal),"IsGoalValid");
        Pin(typeof(MultiTilePositionVehicleGoal),"IsGoalValid");
        Pin(typeof(TilePositionAndDirectionVehicleGoal),"IsGoalValid");
        Pin(typeof(RoadGraphEntityExtensions),"CanPathfindThrough");
        Pin(typeof(LystStruct<RoadPathSegment>),"get_Last","get_IsEmpty");
        b.cross=new CrossingInfo();
        h.Patch(RouteMethod(RouteB,nameof(ThroughStep)),
            transpiler:new HarmonyMethod(RouteB,nameof(WithConnections)){priority=Priority.Last-20});
    }
    private static bool RoadObstructed(VehicleRoadPathSegment? road)
    {
        if(road==null || road.PathReversed.IsEmpty)return false;
        var stats=active!.cross!;
        var target=road.PathReversed.Last.Entity;
        // b640 ramps and bridge entrances dispatch the same Entity and
        // StaticEntity reads as a road body. Exclude custom graph nodes.
        if(target is RoadEntityBase && (target.GetType()==typeof(RoadEntity) ||
           target.GetType()==typeof(RoadEntranceEntity) || target.GetType()==typeof(Mafi.Core.Bridges.BridgeRoadEntrance)) &&
           RoadGraphEntityExtensions.CanPathfindThrough(target))
        {
            ++stats.Road;return false;
        }
        ++stats.Blocked;return true;
    }
    private static bool MovingGoal(IVehicleGoalFull goal,Truck v,VehicleTerrainPathSegment segment)
    {
        var stats=active!.cross!;
        if(segment.GetType()!=typeof(VehicleTerrainPathSegment))return false;
        Type type=goal.GetType();
        if(type==typeof(TilePositionVehicleGoal) || type==typeof(MultiTilePositionVehicleGoal) ||
           type==typeof(TilePositionAndDirectionVehicleGoal))
        {
            if(!goal.IsGoalValid(v,out _))return false;
            ++stats.Tile;
        }
        else if(goal is DynamicEntityVehicleGoal d)
        {
            var target=d.GoalVehicle.ValueOrNull;
            if(!(target is Truck || target is Excavator) || ReferenceEquals(v,target) || target.IsDrivingOnRoad ||
               !ReferenceEquals(v.PfTask.Vehicle,v) || !d.IsGoalValid(v,out _))
            {
                ++stats.NotValid;return false;
            }
            ++stats.Mobile;
        }
        else {++stats.Refused;return false;}
        return !RoadObstructed(segment.NextSegment.Value as VehicleRoadPathSegment);
    }
    private static IEnumerable<CodeInstruction> WithConnections(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        int goal=c.FindIndex(i=>i.opcode==OpCodes.Isinst && Equals(i.operand,typeof(StaticEntityVehicleGoal)));
        int road=c.FindIndex(i=>i.opcode==OpCodes.Isinst && Equals(i.operand,typeof(VehicleRoadPathSegment)));
        int test=c.FindIndex(i=>i.Calls(RouteMethod(typeof(VehicleTerrainPathSegment),"get_NextSegment")));
        int empty=c.FindIndex(i=>i.Calls(RouteMethod(typeof(LystStruct<Tile2i>),"get_IsEmpty")));
        if(goal<1 || test<=goal || road<=test || empty<=road || !c[test-1].opcode.Name!.StartsWith("ldloc",StringComparison.Ordinal) ||
           !c[empty-1].opcode.Name!.StartsWith("ldloca",StringComparison.Ordinal))
            throw new NotSupportedException("Terrain goal layout");
        var station=generator.DefineLabel();var clear=generator.DefineLabel();
        c[empty-1].labels.Add(clear);
        var code=new[]{new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(c[goal]),
            new CodeInstruction(OpCodes.Isinst,typeof(StaticEntityVehicleGoal)),
            new CodeInstruction(OpCodes.Brtrue,station),new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(c[test-1].opcode,c[test-1].operand),CodeInstruction.Call(RouteB,nameof(MovingGoal)),
            new CodeInstruction(OpCodes.Brtrue,clear),new CodeInstruction(OpCodes.Ldc_I4_0),new CodeInstruction(OpCodes.Ret)};
        c[goal].labels.Add(station);
        c.Insert(road+1,CodeInstruction.Call(RouteB,nameof(RoadObstructed)));
        c.InsertRange(goal,code);
        return c;
    }
}
