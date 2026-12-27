using System;
using System.Collections.Generic;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Entities.Static;
using Mafi.Core.Notifications;
using Mafi.Core.PathFinding;
using Mafi.Core.Products;
using Mafi.Core.Roads;
using Mafi.Core.Utils;
using Mafi.Core.Vehicles;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.Trucks;

namespace CoISimProfiler;

// Called outside the timer. The snapshot follows all live vehicles in world
// order. Never query a provider, refresh a reservation, force a lazy height,
// run a pathfinder, serialize an entity or inspect a Unity render cursor.
internal static partial class WaveMotion
{
    private static class Read
    {
        internal static readonly HarmonyLib.AccessTools.FieldRef<DrivingEntity,SmoothDriver> Engine=Field<DrivingEntity,SmoothDriver>("m_speedDriver"),
            Steering=Field<DrivingEntity,SmoothDriver>("m_steeringDriver");
        internal static readonly HarmonyLib.AccessTools.FieldRef<DrivingEntity,int> Segment=Field<DrivingEntity,int>("m_currentRoadSegmentIndex"),
            Trajectory=Field<DrivingEntity,int>("m_currentRoadTrajIndex");
        internal static readonly HarmonyLib.AccessTools.FieldRef<DrivingEntity,bool> Approaching=Field<DrivingEntity,bool>("m_approachingRoad"),
            Reverse=Field<DrivingEntity,bool>("m_driveBackwards"), Skip=Field<DrivingEntity,bool>("m_skipMoveStep");
        internal static readonly HarmonyLib.AccessTools.FieldRef<DrivingEntity,RelTile1f> Limit=Field<DrivingEntity,RelTile1f>("m_speedLimitPerTick"),
            Tolerance=Field<DrivingEntity,RelTile1f>("m_targetTolerance");
        internal static readonly HarmonyLib.AccessTools.FieldRef<DrivingEntity,AngleDegrees1f?> GoalAngle=Field<DrivingEntity,AngleDegrees1f?>("DrivingTargetAngle");
        internal static readonly HarmonyLib.AccessTools.FieldRef<DrivingEntity,DrivingState> Previous=Field<DrivingEntity,DrivingState>("m_previousState");
        internal static readonly HarmonyLib.AccessTools.FieldRef<DrivingEntity,RoadPathSegment> Road=Field<DrivingEntity,RoadPathSegment>("m_currentRoadSegment");
        internal static readonly HarmonyLib.AccessTools.FieldRef<PathFindingEntity,Tile2i> PathTile=Field<PathFindingEntity,Tile2i>("m_pathCheckTile"),
            Target=Field<PathFindingEntity,Tile2i>("m_targetRaw");
        internal static readonly HarmonyLib.AccessTools.FieldRef<PathFindingEntity,VehicleJobsSequence> Jobs=Field<PathFindingEntity,VehicleJobsSequence>("<Jobs>k__BackingField");
        internal static readonly HarmonyLib.AccessTools.FieldRef<VehicleJob,Duration> Deadline=Field<VehicleJob,Duration>("m_cancelDeadline");
        internal static readonly HarmonyLib.AccessTools.FieldRef<PathFindingEntity,EntityNotificator> Unreachable=Field<PathFindingEntity,EntityNotificator>("m_goalUnreachableNotif"),
            Struggling=Field<PathFindingEntity,EntityNotificator>("m_strugglingToNavigateNotif");
        internal static readonly HarmonyLib.AccessTools.FieldRef<Vehicle,EntityNotificator> Low=Field<Vehicle,EntityNotificator>("m_noFuelNotif");
        internal static readonly HarmonyLib.AccessTools.FieldRef<Vehicle,Duration> Idle=Field<Vehicle,Duration>("m_timeSinceEngineIdle");
        internal static readonly HarmonyLib.AccessTools.FieldRef<Vehicle,int> Dry=Field<Vehicle,int>("m_ticksWithNoFuel"),
            Stalled=Field<Vehicle,int>("m_zeroSpeedOnRoadTicks"), NoMove=Field<Vehicle,int>("m_stateHashSameCounter");
        internal static readonly HarmonyLib.AccessTools.FieldRef<FuelTank,Percent> Partial=Field<FuelTank,Percent>("m_partialFuelConsumptionBuffer");
        internal static readonly HarmonyLib.AccessTools.FieldRef<FuelTank,Duration> Exhaust=Field<FuelTank,Duration>("m_pollutionDuration");
        internal static readonly HarmonyLib.AccessTools.FieldRef<Truck,Option<ProductBuffer>> Cargo=Field<Truck,Option<ProductBuffer>>("m_cargoBuffer");
        internal static readonly HarmonyLib.AccessTools.FieldRef<ProductBuffer,LystStruct<KeyValuePair<MixedMemberProductProto,Quantity>>> Mix=
            Field<ProductBuffer,LystStruct<KeyValuePair<MixedMemberProductProto,Quantity>>>("m_mixedBreakdown");
        internal static readonly HarmonyLib.AccessTools.FieldRef<ProductBuffer,int> Rotation=Field<ProductBuffer,int>("m_memberRotation");
        internal static readonly HarmonyLib.AccessTools.FieldRef<Truck,WaitHelper> Wait=Field<Truck,WaitHelper>("m_waitHelper");
        internal static readonly HarmonyLib.AccessTools.FieldRef<WaitHelper,int> Ticks=Field<WaitHelper,int>("m_currTicks"),
            Retries=Field<WaitHelper,int>("m_retriesCount");
        internal static readonly HarmonyLib.AccessTools.FieldRef<Truck,EntityNotificator> Mixed=Field<Truck,EntityNotificator>("m_cannotDeliverMixedNotif"),
            NoExcavator=Field<Truck,EntityNotificator>("m_hasNoValidExcavatorNotif");
        internal static readonly HarmonyLib.AccessTools.FieldRef<Truck,EntityNotificatorWithProtoParam> Deliver=Field<Truck,EntityNotificatorWithProtoParam>("m_cannotDeliverNotif");
        internal static readonly HarmonyLib.AccessTools.FieldRef<CargoPickUpJob,RegisteredOutputBuffer> Source=Field<CargoPickUpJob,RegisteredOutputBuffer>("m_outputBuffer");
        internal static readonly HarmonyLib.AccessTools.FieldRef<CargoDeliveryJob,RegisteredInputBuffer> Destination=Field<CargoDeliveryJob,RegisteredInputBuffer>("m_inputBuffer");
        internal static readonly HarmonyLib.AccessTools.FieldRef<RefuelSelfJob,RegisteredOutputBuffer> Station=Field<RefuelSelfJob,RegisteredOutputBuffer>("m_outputBuffer");
        internal static readonly HarmonyLib.AccessTools.FieldRef<RefuelSelfJob,Quantity> Reserved=Field<RefuelSelfJob,Quantity>("m_reservedFuel");
        internal static readonly HarmonyLib.AccessTools.FieldRef<CargoPickUpJob,Quantity> Loaded=Field<CargoPickUpJob,Quantity>("m_loadedOnTruck");
        internal static readonly HarmonyLib.AccessTools.FieldRef<CargoDeliveryJob,Quantity> Unloaded=Field<CargoDeliveryJob,Quantity>("m_cargoTakenFromTruck");
        internal static readonly HarmonyLib.AccessTools.FieldRef<CargoPickUpJob,Option<ProductBuffer>> Moving=Field<CargoPickUpJob,Option<ProductBuffer>>("m_cargoTakenFromSourceConcrete");
    }
    private struct Digest
    {
        private ulong value;
        internal void Add(long n)=>value=unchecked((value^(ulong)n)*1099511628211UL);
        internal void Add(bool b)=>Add(b?1:0);
        internal void Add(Tile2i t){Add(t.X);Add(t.Y);}
        internal void Add(Tile2f t){Add(t.X.RawValue);Add(t.Y.RawValue);}
        internal void Add(RoadPathSegment road)
        {
            Add(road.Entity is Entity e ? (long)e.Id.Value : -1);
            Add(road.LaneIndex);
        }
        internal void Add(SmoothDriver? d)
        {
            Add(d!=null);
            if(d!=null){Add(d.Speed.RawValue);Add(d.LastStepSpeed.RawValue);}
        }
        internal void Add(ProductQuantity pq){Add(pq.Product?.SlimId.Value??-1);Add(pq.Quantity.Value);}
        internal void Add(ProductBuffer? b)
        {
            if(b==null){Add(-1);return;}
            Add(b.Product?.SlimId.Value??-2);Add(b.Quantity.Value);Add(b.Capacity.Value);Add(Read.Rotation(b));
            var members=Read.Mix(b);
            Add(members.Count);
            for(int j=0;j<members.Count;++j){Add(members[j].Key?.SlimId.Value??-1);Add(members[j].Value.Value);}
        }
        internal void Job(VehicleJob job)
        {
            var type=job.GetType();
            Add(type.Assembly==typeof(VehicleJob).Assembly ? type.MetadataToken : -1);
            Add(job.Id.Value); Add(job.IsDestroyed); Add(job.IsBeingCancelled); Add(Read.Deadline(job).Ticks);
            if(type.Assembly!=typeof(VehicleJob).Assembly)return;
            Add(job.HoldsResourceReservation);
            if(job is CargoPickUpJob pickup)
            {
                Add(pickup.CargoToPickup);Add(Read.Loaded(pickup).Value);Add(Read.Moving(pickup).ValueOrNull);
                var b=Read.Source(pickup);
                Add(b?.Entity is Entity e ? (long)e.Id.Value : -1);Add(b?.PendingQuantity.Value??-1);
            }
            else if(job is CargoDeliveryJob drop)
            {
                Add(drop.CargoToDeliver);Add(Read.Unloaded(drop).Value);
                var b=Read.Destination(drop);
                Add(b?.Entity is Entity e ? (long)e.Id.Value : -1);Add(b?.PendingQuantity.Value??-1);
            }
            else if(job is RefuelSelfJob fuel)
            {
                Add(Read.Reserved(fuel).Value);
                var b=Read.Station(fuel);
                Add(b?.Entity is Entity e ? (long)e.Id.Value : -1);Add(b?.PendingQuantity.Value??-1);
            }
        }
        internal void Path(IVehiclePathSegment? segment)
        {
            for(int hop=0;segment!=null && hop<4096;++hop)
            {
                if(segment is VehicleTerrainPathSegment t)
                {
                    Add(1);var q=t.PathRawReversed;Add(q.Count);
                    for(int k=0;k<q.Count;++k)Add(q[k]);
                    segment=t.NextSegment.ValueOrNull;
                }
                else if(segment is VehicleRoadPathSegment r)
                {
                    Add(2);var q=r.PathReversed;Add(q.Count);
                    for(int k=0;k<q.Count;++k)Add(q[k]);
                    segment=r.NextSegment.ValueOrNull;
                }
                else {Add(-1);return;}
            }
            Add(segment==null ? 0 : -2);
        }
        public override string ToString()=>value.ToString("x16");
    }

    internal static string Snapshot(LystMutableDuringIter<IEntityWithSimUpdate> list)
    {
        Digest move=default,route=default,jobs=default;
        for(int i=0;i<list.Count;++i)
        {
            if(!(list[i] is Vehicle v) || v.IsDestroyed)continue;
            move.Add(v.Id.Value);move.Add(v.IsSpawned);move.Add(v.Position2f);move.Add(v.Direction.Degrees.RawValue);
            move.Add(v.LifetimeDistanceTraveled.RawValue);move.Add((int)v.DrivingState);move.Add((int)Read.Previous(v));
            move.Add(v.CurrentOrLastDrivingTarget);move.Add(Read.GoalAngle(v)?.Degrees.RawValue??int.MinValue);
            move.Add(v.TargetIsTerminal);move.Add(v.IsDriving);move.Add(Read.Engine(v));move.Add(Read.Steering(v));
            move.Add(Read.Reverse(v));move.Add(Read.Skip(v));move.Add(Read.Limit(v).Value.RawValue);move.Add(Read.Tolerance(v).Value.RawValue);
            move.Add(v.SpeedFactor.RawValue);move.Add(v.LastDisruptedTile);move.Add(Read.Stalled(v));move.Add(Read.NoMove(v));
            route.Add(v.Id.Value);route.Add((int)v.PfState);route.Add(v.NavigationFailed);route.Add(v.NavigatedSuccessfully);route.Add(v.NavigationFailedStreak);
            route.Add(Read.PathTile(v));route.Add(Read.Target(v));route.Add(Read.Segment(v));route.Add(Read.Trajectory(v));route.Add(Read.Approaching(v));route.Add(Read.Road(v));
            route.Add(Read.Unreachable(v).IsActive);route.Add(Read.Struggling(v).IsActive);
            route.Path(v.CurrentPathSegment.ValueOrNull);
            var pf=v.PfTask;
            route.Add(pf!=null);
            if(pf!=null)
            {
                route.Add(pf.IsFinished);route.Add(pf.IsBeingProcessed);route.Add(pf.IsAbortRequested);
                route.Add(pf.EnqueuedAtTick.Value);route.Add(pf.StartedProcessingAtTick.Value);route.Add(pf.FinishedProcessingAtTick.Value);
            }
            jobs.Add(v.Id.Value);jobs.Add(Read.Idle(v).Ticks);jobs.Add(Read.Dry(v));jobs.Add(Read.Low(v).IsActive);
            var tank=v.FuelTank.ValueOrNull as FuelTank;
            jobs.Add(tank!=null);
            if(tank!=null){jobs.Add(tank.RemainingDuration.Ticks);jobs.Add(Read.Partial(tank).RawValue);jobs.Add(Read.Exhaust(tank).Ticks);}
            var q=Read.Jobs(v);jobs.Add(q?.Count??-1);
            if(q!=null)for(int j=0;j<q.Count;++j)
                if(q[j] is VehicleJob job)jobs.Job(job);else jobs.Add(-2);
            if(v is Truck truck)
            {
                jobs.Add(truck.Capacity.Value);jobs.Add(truck.LifetimeLoadedQuantity.Value);jobs.Add(truck.IsDumping);
                jobs.Add(Read.Cargo(truck).ValueOrNull);jobs.Add(Read.Deliver(truck).IsActive);jobs.Add(Read.Mixed(truck).IsActive);jobs.Add(Read.NoExcavator(truck).IsActive);
                var wait=Read.Wait(truck);
                if(wait!=null){jobs.Add(Read.Ticks(wait));jobs.Add(Read.Retries(wait));}
            }
        }
        return $"motion_sig={move} route_sig={route} job_sig={jobs}";
    }
}
