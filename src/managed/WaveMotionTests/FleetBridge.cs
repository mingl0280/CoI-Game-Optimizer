using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.PathFinding;
using Mafi.Core.Roads;
using Mafi.Core.Vehicles.Trucks;
using Mafi.Numerics;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Mask=Mafi.Numerics.UInt128;

// World reads and writes occur on the simulation thread, including both
// pathability calls and the old tile visit. See FleetPipeline for game hooks.
internal sealed partial class FleetBridge : IDisposable
{
    private readonly CurrentFleet kernel;
    private Truck[] trucks;
    private readonly DrivingData?[] models;
    private readonly int[] slots;
    private int count;
    [ThreadStatic] private static FleetBridge? active;
    internal int Gathered,Applied,Replans,Stale,Occupied,Dirty,Remaining,Missed;
    internal long ReadTicks,WorkerTicks,WorldTicks;
    private static AccessTools.FieldRef<T,V> Field<T,V>(string n) where T:class=>AccessTools.FieldRefAccess<T,V>(n);
    private static readonly AccessTools.FieldRef<PathFindingEntity,Option<VehicleTerrainPathSegment>> Segment=Field<PathFindingEntity,Option<VehicleTerrainPathSegment>>("m_currentTerrainPathSegment");
    private static readonly AccessTools.FieldRef<DrivingEntity,SmoothDriver> Motor=Field<DrivingEntity,SmoothDriver>("m_speedDriver"),Steering=Field<DrivingEntity,SmoothDriver>("m_steeringDriver");
    private static readonly AccessTools.FieldRef<DrivingEntity,bool> Reverse=Field<DrivingEntity,bool>("m_driveBackwards"),
        Approaching=Field<DrivingEntity,bool>("m_approachingRoad"),Ignore=Field<DrivingEntity,bool>("m_doNotSlowDownForObstacles"),
        Skip=Field<DrivingEntity,bool>("m_skipMoveStep");
    private static readonly AccessTools.FieldRef<DrivingEntity,RelTile1f> Limit=Field<DrivingEntity,RelTile1f>("m_speedLimitPerTick");
    private static readonly AccessTools.FieldRef<DrivingEntity,Mask> Single=Field<DrivingEntity,Mask>("SingleTilePathabilityMask");
    private static readonly AccessTools.FieldRef<DrivingEntity,Fix64> Lifetime=Field<DrivingEntity,Fix64>("<LifetimeDistanceTraveled>k__BackingField");
    private static readonly AccessTools.FieldRef<DynamicGroundEntity,AngleDegrees1f> Heading=Field<DynamicGroundEntity,AngleDegrees1f>("<Direction>k__BackingField");
    private static readonly AccessTools.FieldRef<SmoothDriver,Fix32> Max=Field<SmoothDriver,Fix32>("m_maxForwardsSpeed"),
        Back=Field<SmoothDriver,Fix32>("m_maxBackwardsSpeed"),Brake=Field<SmoothDriver,Fix32>("m_maxBraking"),
        Accel=Field<SmoothDriver,Fix32>("m_maxAcceleration"),Safety=Field<SmoothDriver,Fix32>("m_brakingConservativeness");
    private static readonly AccessTools.FieldRef<ClearancePathabilityProvider,Option<Chunk>[]> Data=Field<ClearancePathabilityProvider,Option<Chunk>[]>("m_data");
    private static readonly Action<DynamicGroundEntity,Tile2f> SetGround=(Action<DynamicGroundEntity,Tile2f>)
        AccessTools.DeclaredMethod(typeof(DynamicGroundEntity),"SetGroundPosition").CreateDelegate(typeof(Action<DynamicGroundEntity,Tile2f>));
    internal FleetBridge(Truck[] vehicles,int lanes,bool vehicle=false,bool overlap=false)
    {
        trucks=vehicles;count=vehicles.Length;
        kernel=new CurrentFleet(trucks.Length,Math.Max(1,lanes),overlap);
        models=new DrivingData[vehicles.Length];
        slots=new int[vehicles.Length];
    }
    public void Dispose()=>kernel.Dispose();
    private static bool Ordinary(Truck v)=>v.GetType()==typeof(Truck) && !v.IsDestroyed && v.IsDriving &&
        v.DrivingState==DrivingState.DrivingForwards && v.PfState==PathFindingEntityState.DrivingToDestination &&
        !v.IsDrivingOnRoad && !v.IsInRoadHeightTransition && !Reverse(v) && !Approaching(v) && !Skip(v);

    private static bool VerifyTuning(SmoothDriver s,SmoothDriver w,in CurrentFleet.Tune t)=>
        Max(s)==t.Max && Back(s)>=0 && Brake(s)==t.Brake && Accel(s)==t.Accel && Safety(s)==t.Safety &&
        Max(w)==t.Steer && Back(w)==t.Steer && Brake(w)==t.SteerStep && Accel(w)==t.SteerStep;
    // A vehicle tuning mod can replace or update a prototype in place.
    private static bool VerifyModel(DrivingData d,in CurrentFleet.Tune t)=>
        !d.CanTurnInPlace && d.MaxSteeringAngle==t.Angle && d.MaxSteeringSpeed.Degrees==t.SteerStep &&
        d.MaxForwardsSpeed==t.Top && d.Braking.Value==t.Brake && d.BrakingConservativness==t.Safety &&
        d.AxlesDistance.Value==t.Axles && d.NonSteeringAxleOffset.Value==t.Rear &&
        d.SteeringSpeedMult==t.TurnFraction;

    private int Gather()
    {
        int n=0;
        for(int i=0;i<count;++i)
        {
            slots[i]=-1;
            var v=trucks[i];
            if(!v.IsSpawned || !Ordinary(v) || !Segment(v).HasValue)continue;
            var d=v.DrivingData;
            var motor=Motor(v);
            ref var tuning=ref kernel.Fleet[n];
            if(!ReferenceEquals(models[n],d) || tuning.Max!=Max(motor) || tuning.Accel!=Accel(motor) ||
                !VerifyModel(d,in tuning))
            {
                var max=d.MaxSteeringAngle;
                if(d.CanTurnInPlace || max.Degrees.RawValue<5120 || max.Degrees.RawValue>75*1024 ||
                    d.MaxForwardsSpeed.Value.RawValue<=0 || d.MaxForwardsSpeed.Value.RawValue>16384 ||
                    d.AxlesDistance.Value.RawValue<=0 || d.AxlesDistance.Value.RawValue>65536 ||
                    d.NonSteeringAxleOffset.IsNegative || d.NonSteeringAxleOffset>d.AxlesDistance ||
                    d.Braking.Value.RawValue<=0 || d.Braking.Value.RawValue>16384 ||
                    d.BrakingConservativness<1 || d.BrakingConservativness>10 ||
                    d.SteeringSpeedMult.RawValue<0 || d.SteeringSpeedMult>Percent.Hundred ||
                    d.MaxSteeringSpeed.Degrees<=0 || d.MaxSteeringSpeed.Degrees>180 ||
                    Max(motor)<=0 || Max(motor)>16 || Accel(motor)<0 || Accel(motor)>16)continue;
                models[n]=d;
                tuning=new CurrentFleet.Tune{
                    Axles=d.AxlesDistance.Value,Rear=d.NonSteeringAxleOffset.Value,
                    Steer=max.Degrees,SteerStep=d.MaxSteeringSpeed.Degrees,Angle=max,
                    Max=Max(motor),Accel=Accel(motor),Brake=d.Braking.Value,Safety=d.BrakingConservativness,
                    Turning=d.AxlesDistance.Value/(0.9.ToFix32()*max).Tan().ToFix32(),
                    Top=d.MaxForwardsSpeed,TurnFraction=d.SteeringSpeedMult,
                    TurnCap=d.MaxForwardsSpeed.ScaledBy(d.SteeringSpeedMult)};
            }
            tuning.HalfSize=((DrivingEntity)v).Prototype.EntitySize.X.HalfFast;
            tuning.Clearance=v.PathFindingParams.MinSizeClearance.Value;
            ref var p=ref kernel.Inputs[n];
            p.Goal=v.CurrentOrLastDrivingTarget;p.Start=v.Position2f;p.Heading=v.Direction;
            p.Speed=motor.Speed;p.Wheel=Steering(v).Speed;p.Limit=Limit(v);p.Terminal=v.TargetIsTerminal;
            var path=Segment(v).Value.PathRawReversed;
            p.Remaining=path.Count;
            if(p.Remaining>0)p.RawNext=path.Last;
            if(index!=null)index[v.Id.Value&(index.Length-1)]=i;
            slots[i]=n++;
        }
        Gathered+=n;
        return n;
    }
    private bool Commit(Truck v,int i)
    {
        if(!kernel.IsDone(i)){Missed++;return false;}
        ref var a=ref kernel.Outputs[i];
        if(!a.Ready){Remaining++;return false;}
        ref var row=ref kernel.Inputs[i];
        var engine=Motor(v);var steering=Steering(v);
        if(!v.IsSpawned || !Ordinary(v) || !ReferenceEquals(models[i],v.DrivingData) || row.Start!=v.Position2f ||
            row.Heading!=v.Direction || row.Speed!=engine.Speed || row.Wheel!=steering.Speed ||
            v.CurrentOrLastDrivingTarget!=a.Goal || v.TargetIsTerminal!=a.Terminal || Limit(v)!=a.Limit ||
            !VerifyModel(v.DrivingData,in kernel.Fleet[i]) ||
            !VerifyTuning(engine,steering,in kernel.Fleet[i])){Stale++;return false;}
        bool open=true;
        if(!Ignore(v))
        {
            if(!(v.PathabilityProvider is ClearancePathabilityProvider grid) || grid.GetType()!=typeof(ClearancePathabilityProvider))
                return false;
            if(grid.TryGetChunkIndexIfNotOffLimits(a.Probe,out var idx))
            {
                var c=Data(grid)[idx.Value].ValueOrNull;
                if(c==null || !c.IsAdoptedBySim || c.IsDirty || c.IsDirtyForSim){Dirty++;return false;}
            }
            // Pinned built-in provider, fully adopted, clean, no outstanding
            // charge. This exact call is read-only. All dirty paths retain
            // the original order and any goal/obstacle world side effects.
            open=grid.IsTileFullyPathable(a.Probe,Single(v));
        }
        engine.StartUpdate();steering.StartUpdate();
        steering.SetSpeed(a.Wheel);
        ref var pose=ref(open ? ref a.Open : ref a.Blocked);
        engine.SetSpeed(pose.Speed);
        Lifetime(v)+=pose.Speed;
        if(!pose.Arc)Heading(v)=pose.Angle;
        SetGround(v,pose.At);
        if(pose.Arc)Heading(v)=(v.Direction+pose.Angle).Normalized;
        Applied++;
        if(!open)Occupied++;
        if(a.Pop)Replans++;
        return true;
    }
    private static bool Step(DrivingEntity v)
    {
        var b=active;
        if(b==null)return false;
        return b.Observe(v);
    }
    private static IEnumerable<CodeInstruction> Patch(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        int resume=c.Count==78?39:43;
        if((c.Count!=79 && c.Count!=78) || (c[18].operand as System.Reflection.MethodInfo)?.Name!="handleState" ||
           (c[resume+1].operand as System.Reflection.FieldInfo)?.Name!="m_state" ||
           !c[resume].labels.Contains((Label)c[28].operand) || c[10].opcode!=OpCodes.Ldarg_0)
            throw new NotSupportedException("drive stage");
        var live=generator.DefineLabel();
        c[resume].labels.Add(live);
        c.InsertRange(10,new[]{new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[10]),
            new CodeInstruction(OpCodes.Call,AccessTools.DeclaredMethod(typeof(FleetBridge),nameof(Step))),
            new CodeInstruction(OpCodes.Brtrue,live)});
        return c;
    }
    internal static void Install(Harmony h)=>h.Patch(AccessTools.DeclaredMethod(typeof(DrivingEntity),"SimUpdateInternal"),
        transpiler:new HarmonyMethod(typeof(FleetBridge),nameof(Patch)));
}
