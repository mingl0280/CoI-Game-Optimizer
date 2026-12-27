using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using CoISimProfiler;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Roads;
using Mafi.Core.Vehicles.Trucks;
using Prefixes=Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.RelTile1f>;

// The previous step recorded the post-move position, target, axle offsets
// and immutable lane samples. A worker may reduce this to commands, but the
// simulation thread owns every live read, destination change and speed choice.
internal sealed partial class FleetBridge
{
    private sealed class Cabin
    {
        private static readonly AccessTools.FieldRef<DrivingEntity,RoadPathSegment> Current=
            Field<DrivingEntity,RoadPathSegment>("m_currentRoadSegment");
        private static readonly AccessTools.FieldRef<DrivingEntity,RoadLaneTrajectory> Shape=
            Field<DrivingEntity,RoadLaneTrajectory>("m_currentRoadTraj");
        private static readonly AccessTools.FieldRef<DrivingEntity,int> Target=
            Field<DrivingEntity,int>("m_currentRoadTrajIndex");
        private static readonly AccessTools.FieldRef<DrivingEntity,Tile2f> Point=
            Field<DrivingEntity,Tile2f>("DrivingTarget");
        private static readonly AccessTools.StructFieldRef<Prefixes,RelTile1f[]> Sums=
            AccessTools.StructFieldRefAccess<Prefixes,RelTile1f[]>("m_items");
        private delegate bool Steer(in CurrentFleet.Tune t,RelTile2f delta,out AngleDegrees1f command);
        private delegate bool Move(in CurrentFleet.Packet p,Fix32 wheel,Fix32 speed,RelTile2f center,Fix32 radius,out CurrentFleet.Pose dst);
        private static readonly Steer Calculate=(Steer)RouteMethod(typeof(CurrentFleet),"Steering").CreateDelegate(typeof(Steer));
        private static readonly Move Advance=(Move)RouteMethod(typeof(CurrentFleet),"Advance").CreateDelegate(typeof(Move));
        private static readonly Func<Fix32,Fix32,Fix32,Fix32,Fix32,Fix32> Adjust=
            (Func<Fix32,Fix32,Fix32,Fix32,Fix32,Fix32>)RouteMethod(typeof(CurrentFleet),"Adjust")
                .CreateDelegate(typeof(Func<Fix32,Fix32,Fix32,Fix32,Fix32,Fix32>));
        internal static void Prepare()
        {
            if(Current==null||Shape==null||Target==null||Point==null||Sums==null||
                Calculate==null||Advance==null||Adjust==null)throw new NotSupportedException("Pilot layout");
        }
        private RelTile3f[]? lane;
        private RelTile1f[]? prefix;
        private Tile2f origin;
        private CurrentFleet.Packet raw;
        private CurrentFleet.Tune model;
        private Fix32 front,request,desired,cap;
        private int initial,waypoint;
        private Tile2f goal;
        internal AngleDegrees1f Heading;
        internal CurrentFleet.Pose Pose;
        internal bool Available,GotPose;
        internal void Read(DrivingEntity v,Tile2f q)
        {
            lane=null;Available=GotPose=false;
            if(v.GetType()!=typeof(Truck) || Current(v).Entity is not RoadEntity road ||
                road.GetType()!=typeof(RoadEntity)||Reverse(v))return;
            var d=v.DrivingData;
            if(d.CanTurnInPlace || d.MaxSteeringAngle.Degrees<5 || d.MaxSteeringAngle.Degrees>75 ||
                d.MaxForwardsSpeed.Value<=0 || d.MaxForwardsSpeed.Value>16 ||
                d.AxlesDistance.Value<=0 || d.AxlesDistance.Value>64 || d.NonSteeringAxleOffset.IsNegative ||
                d.NonSteeringAxleOffset>d.AxlesDistance || d.MaxSteeringSpeed.Degrees<=0 ||
                d.MaxSteeringSpeed.Degrees>180)return;
            var shape=Shape(v);
            var c=shape.LaneCenterSamples;
            var s=shape.SegmentLengthsPrefixSums;
            prefix=Sums(ref s);
            var samples=Convoy.Words(ref c);
            initial=Target(v);
            if(prefix==null||samples==null||initial<0||initial>=samples.Length||
                samples.Length!=prefix.Length||samples.Length>512)return;
            var current=road.CenterTile;
            origin=current.Xy.CornerTile2f;
            cap=road.RoadProto.MaxVehicleSpeedPerTick.Value;
            if(cap<=0 || cap>16)return;
            raw=new CurrentFleet.Packet{Start=q,Goal=Point(v),Heading=v.Direction,Speed=v.Speed.Value,Wheel=Steering(v).Speed};
            front=d.SteeringAxleOffset.Value;
            model=new CurrentFleet.Tune{Axles=d.AxlesDistance.Value,Rear=d.NonSteeringAxleOffset.Value,
                Angle=d.MaxSteeringAngle,Steer=d.MaxSteeringAngle.Degrees,SteerStep=d.MaxSteeringSpeed.Degrees,
                Top=d.MaxForwardsSpeed};
            lane=samples;
        }
        private static bool Safe(RelTile2f v)=>Math.Abs((long)v.X.RawValue)<=65536 && Math.Abs((long)v.Y.RawValue)<=65536;
        internal void Run()
        {
            if(lane==null||prefix==null)return;
            var head=raw.Heading;
            var nose=raw.Start+new RelTile2f(head.DirectionVector)*front;
            var waypointPos=origin+lane[initial].Xy;
            if(!Safe(nose-waypointPos)||!Safe(raw.Goal-raw.Start))return;
            var distance=nose.DistanceTo(waypointPos);
            var length=2*cap.Max(model.Top.Value);
            var turning=model.Axles/(0.9.ToFix32()*model.Angle).Tan().ToFix32();
            var center=new RelTile2f(-model.Rear,turning);
            var other=center.SetY(-turning);
            var vector=raw.Goal-raw.Start;
            goal=raw.Goal;waypoint=initial;
            if(distance<=length || (vector-WaveMotion.Spin(ref center,head)).LengthSqr<=center.LengthSqr ||
                (vector-WaveMotion.Spin(ref other,head)).LengthSqr<=other.LengthSqr)
            {
                for(++waypoint;waypoint<prefix.Length;++waypoint)
                {
                    var change=prefix[waypoint].Value-prefix[waypoint-1].Value;
                    if(change<0||change>128)return;
                    distance+=change;
                    if(distance>length)break;
                }
                if(waypoint>=prefix.Length)return; // segment crossing or exit
                goal=origin+lane[waypoint].Xy;vector=goal-raw.Start;
            }
            if(!Safe(vector) || vector.IsZero || !Calculate(in model,WaveMotion.Spin(ref vector,-head),out var cmd))return;
            request=cmd.Degrees;
            desired=Adjust(raw.Wheel,request,model.Steer,model.SteerStep,model.SteerStep);
            Available=true;
            if(raw.Speed<=0||raw.Speed>16||desired.Abs()>75)return;
            center=RelTile2f.Zero;
            var radius=Fix32.Zero;
            if(desired.Abs()>=2)
            {
                int curve=(model.Axles/AngleDegrees1f.FromDegrees(desired).Tan()).ToIntRounded();
                center=new RelTile2f(-model.Rear,curve);
                center=WaveMotion.Spin(ref center,head);
                radius=center.Length;
            }
            if(!Advance(in raw,desired,raw.Speed,center,radius,out Pose))return;
            Heading=Pose.Arc?(head+Pose.Angle).Normalized:Pose.Angle;
            GotPose=true;
        }
        private bool Chassis(DrivingEntity v,DrivingData d)=>!d.CanTurnInPlace &&
            d.AxlesDistance.Value==model.Axles && d.NonSteeringAxleOffset.Value==model.Rear &&
            raw.Start==v.Position2f && raw.Heading==v.Direction;
        internal bool CanSteer(DrivingEntity v)
        {
            if(!Available || Current(v).Entity is not RoadEntity road || road.GetType()!=typeof(RoadEntity) ||
                Target(v)!=initial || raw.Goal!=Point(v) || Reverse(v) || road.CenterTile.Xy.CornerTile2f!=origin ||
                road.RoadProto.MaxVehicleSpeedPerTick.Value!=cap)return false;
            var d=v.DrivingData;
            if(!Chassis(v,d)||d.MaxSteeringAngle!=model.Angle||d.MaxForwardsSpeed!=model.Top||
                d.SteeringAxleOffset.Value!=front)return false;
            var shape=Shape(v);
            var c=shape.LaneCenterSamples;var s=shape.SegmentLengthsPrefixSums;
            return ReferenceEquals(lane,Convoy.Words(ref c)) && ReferenceEquals(prefix,Sums(ref s));
        }
        internal bool CanCompare(DrivingEntity v)
        {
            var wheel=Steering(v);
            return wheel.Speed==raw.Wheel&&Max(wheel)==model.Steer&&Back(wheel)==model.Steer&&
                Accel(wheel)==model.SteerStep&&Brake(wheel)==model.SteerStep;
        }
        internal RelTile1f Apply(DrivingEntity v)
        {
            if(initial!=waypoint){Target(v)=waypoint;Point(v)=goal;}
            Steering(v).KeepSpeed(request);
            return new RelTile1f(cap);
        }
        internal bool Check(DrivingEntity v)=>Target(v)==waypoint&&Point(v)==goal&&Steering(v).Speed==desired;
        internal bool CanShift(DrivingEntity v)=>GotPose&&Chassis(v,v.DrivingData)&&
            v.Speed.Value==Pose.Speed && Steering(v).Speed==desired;
    }
}
