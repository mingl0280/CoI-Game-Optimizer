using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Vehicles.Trucks;
using Mafi.Numerics;

namespace CoISimProfiler;

internal static partial class WaveMotion
{
    private const int Turn=360*1024;
    private readonly struct Axis
    {
        internal readonly long Sin,Cos;
        internal readonly Vector2f Direction;
        internal Axis(AngleDegrees1f angle)
        {
            Sin=angle.Sin().RawValue;
            Cos=angle.Cos().RawValue;
            Direction=angle.DirectionVector;
        }
    }
    private static class Axes
    {
        internal static readonly Axis[] Values=Create();
        private static Axis[] Create()
        {
            var table=new Axis[Turn];
            for(int i=0;i<table.Length;++i)
                table[i]=new Axis(AngleDegrees1f.FromDegrees(Fix32.FromRaw(i)));
            return table;
        }
    }

    private struct TurnModel
    {
        internal int Max,Axles,Radius;
    }
    [ThreadStatic] private static TurnModel[]? radii;
    private static readonly Fix32 Reach=0.9.ToFix32();
    private static readonly Fix32 Near=0.05.Tiles().Value;
    private static readonly Percent AdjustNear=120.Percent();
    private static readonly AngleDegrees1f Behind=(AngleDegrees1f)AccessTools.Field(typeof(DrivingEntity),"s_goalBehindAngle").GetValue(null)!;

    private static void VerifyDrive()
    {
        RequireUnmodified(Find(DE,"isTargetUnreachable",Type.EmptyTypes),Find(DE,"isTargetUnreachable",new[]{typeof(Fix32)}),
            Find(DE,"steerTowardsGoal"),Find(DE,"steerTowards",new[]{typeof(Tile2f),typeof(bool)}),
            Find(DE,"getRequiredSteeringAngleFor"),Find(DE,"get_Speed"),Find(DE,"get_DrivingData"),
            Find(typeof(SmoothDriver),"get_AccelerationPercent"),Find(typeof(SmoothDriver),"get_Speed"),
            Find(typeof(Vector2f),"AngleTo"),Find(typeof(Line2f),"Intersect",new[]{typeof(Line2f)}),
            Find(typeof(RelTile2f),"Rotate",new[]{typeof(AngleDegrees1f)}),
            Find(typeof(RelTile2f),"Rotate",new[]{typeof(AngleDegrees1f),typeof(RelTile2f)}),
            Find(typeof(AngleDegrees1f),"get_DirectionVector"),Find(typeof(AngleDegrees1f),"Cos"),
            Find(typeof(AngleDegrees1f),"Sin"),Find(typeof(AngleDegrees1f),"Tan"));
        if(Behind.Degrees.RawValue<10*1024 || typeof(Truck).GetProperty("Speed")?.GetMethod?.DeclaringType!=DE)
            throw new NotSupportedException("Unknown truck speed or heading");
        _=Axes.Values.Length;
    }

    private static IEnumerable<CodeInstruction> Controller(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        if(c.Count!=254 || c[97].opcode!=OpCodes.Brfalse || !c[109].labels.Contains((Label)c[97].operand) ||
            c[181].opcode!=OpCodes.Brfalse || !c[184].labels.Contains((Label)c[181].operand) ||
            (c[103].operand as FieldInfo)?.Name!="m_steeringDriver" ||
            (c[125].operand as FieldInfo)?.Name!="m_driveBackwards" || c[93].opcode!=OpCodes.Ldloca_S ||
            (c[198].operand as MethodInfo)?.Name!="canDriveForwards")
            throw new NotSupportedException("Unexpected forward controller");
        // Enter only after the road, reverse speed and distance gates.
        // Only the successful path writes steering. Keep the game's live
        // obstacle query, speed/braking calculation, movement and callbacks.
        var block=new[]{new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[109]),
            new CodeInstruction(OpCodes.Ldloc_2),c[124].Clone(),c[125].Clone(),c[102].Clone(),c[103].Clone(),
            Helper(nameof(Aim)),new CodeInstruction(OpCodes.Brtrue,c[181].operand)};
        c.InsertRange(109,block);
        return c;
    }

    private static IEnumerable<CodeInstruction> Movement(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        int replaced=0;
        foreach(var op in c)
        {
            if(op.opcode!=OpCodes.Call || !(op.operand is MethodInfo m))continue;
            if(m.DeclaringType==typeof(AngleDegrees1f) && m.Name=="get_DirectionVector")
                op.operand=Find(typeof(WaveMotion),nameof(Direction));
            else if(m.DeclaringType==typeof(RelTile2f) && m.Name=="Rotate" && m.GetParameters()[0].ParameterType==typeof(AngleDegrees1f))
                op.operand=Find(typeof(WaveMotion),m.GetParameters().Length==1 ? nameof(Spin) : nameof(Pivot));
            else continue;
            ++replaced;
        }
        if(replaced==0)throw new NotSupportedException("Missing heading transformation");
        return c;
    }

    private static Vector2f Direction(ref AngleDegrees1f angle)
    {
        int h=angle.Degrees.RawValue;
        return (uint)h<Turn ? Axes.Values[h].Direction : angle.DirectionVector;
    }

    internal static RelTile2f Pivot(ref RelTile2f point,AngleDegrees1f angle,RelTile2f pivot)
    {
        var delta=point-pivot;
        return Spin(ref delta,angle)+pivot;
    }

    internal static RelTile2f Spin(ref RelTile2f point,AngleDegrees1f angle)
    {
        int h=angle.Degrees.RawValue;
        if(h<0)h+=Turn;
        if((uint)h>=Turn || !Within(point.X.RawValue,1<<26) || !Within(point.Y.RawValue,1<<26))
            return point.Rotate(angle);
        ref var axis=ref Axes.Values[h];
        Rotate(point.X.RawValue,point.Y.RawValue,in axis,out int x,out int y);
        return new RelTile2f(Fix32.FromRaw(x),Fix32.FromRaw(y));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Within(int value,int bound)=>value>=-bound && value<=bound;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Round(long q20)=>(int)((q20+(q20<0 ? -512 : 512))/1024);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Sqr(int x,int y)=>(long)x*x+(long)y*y;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Rotate(int x,int y,in Axis axis,out int u,out int v)
    {
        // Fix32 * Fix64 truncates each product towards zero before addition.
        // The final Fix64 -> Fix32 conversion rounds ties away from zero.
        u=Round(x*axis.Cos/1024-y*axis.Sin/1024);
        v=Round(x*axis.Sin/1024+y*axis.Cos/1024);
    }

    private static int Radius(AngleDegrees1f angle,int axles)
    {
        var table=radii??(radii=new TurnModel[32]);
        int max=angle.Degrees.RawValue;
        ref var entry=ref table[((max>>10)^axles^(axles>>9))&31];
        if(entry.Max!=max || entry.Axles!=axles)
        {
            int r=(Fix32.FromRaw(axles)/(Reach*angle).Tan().ToFix32()).RawValue;
            entry=new TurnModel{Max=max,Axles=axles,Radius=r};
        }
        return entry.Radius;
    }

    private static bool Aim(DrivingEntity truck,RelTile2f delta,bool reverse,SmoothDriver wheel)
    {
        driveSeen++;
        if(reverse || truck.GetType()!=typeof(Truck) || truck.Speed.Value.RawValue<=0)return false;
        var data=truck.DrivingData;
        int h=truck.Direction.Degrees.RawValue,axles=data.AxlesDistance.Value.RawValue,
            rear=data.NonSteeringAxleOffset.Value.RawValue,limit=data.MaxSteeringAngle.Degrees.RawValue;
        int x=delta.X.RawValue,y=delta.Y.RawValue;
        if(data.CanTurnInPlace || (uint)h>=Turn || axles<=0 || axles>65536 || rear<0 || rear>axles ||
            limit<5120 || limit>75*1024 || !Within(x,65536) || !Within(y,65536) || (x|y)==0 ||
            !Within(truck.Position2f.X.RawValue,1<<27) || !Within(truck.Position2f.Y.RawValue,1<<27))
            return false;
        ref var axis=ref Axes.Values[h];
        long vx=axis.Direction.X.RawValue,vy=axis.Direction.Y.RawValue;
        long dot=vx*x+vy*y,cross=vx*y-vy*x;
        // A positive dot with |cross| <= dot/8 is inside the 10 degree
        // cone. Preserve the original angle test outside that bound.
        if((dot<=0 || Math.Abs(cross)>(dot>>3)) && axis.Direction.AngleTo(delta.Vector2f).Abs>Behind)
            return false;
        int radius=Radius(data.MaxSteeringAngle,axles);
        if((uint)radius>1<<21)return false;
        long r2=Sqr(rear,radius);
        Rotate(-rear,radius,in axis,out int leftX,out int leftY);
        if(Sqr(x-leftX,y-leftY)<=r2)return false;
        Rotate(-rear,-radius,in axis,out int rightX,out int rightY);
        if(Sqr(x-rightX,y-rightY)<=r2)return false;
        Rotate(x,y,in Axes.Values[h==0 ? 0 : Turn-h],out int u,out int v);
        var local=new RelTile2f(Fix32.FromRaw(u),Fix32.FromRaw(v));
        var request=local.Angle;
        if(request.Abs<data.MaxSteeringAngle)
        {
            if(Math.Abs(v)<Near.RawValue)request=request.ScaledBy(AdjustNear);
            else
            {
                // The wheel axis is vertical. The perpendicular bisector's
                // y-intercept alone determines the request. The midpoint must
                // be rounded before computing the determinant.
                int k=u+rear;
                if(Math.Abs(k)<Near.RawValue || Fix32.FromRaw(v).IsNearZero())return false;
                long mx=(k+(k<0?-1:1))/2,my=(v+(v<0?-1:1))/2;
                long quotient=((mx*k+my*v)<<10)/v;
                if(Math.Abs(quotient)>1L<<36)return false;
                int intercept=Round(quotient);
                if(intercept==0 || Math.Abs(Sqr(k,v)-2L*intercept*v)>=(1<<20))return false;
                var radians=(Fix32.FromRaw(axles)/Fix32.FromRaw(intercept)).Atan();
                if(!radians.IsZero && radians.Sign()!=Math.Sign(intercept))return false;
                request=radians.IsZero ? AngleDegrees1f.Zero :
                    AngleDegrees1f.FromRadians(radians*(1+(Fix32.FromRaw(rear)/Fix32.FromRaw(k)).Min(1)));
            }
        }
        wheel.KeepSpeed(request.Degrees);
        drivePassed++;
        return true;
    }
}
