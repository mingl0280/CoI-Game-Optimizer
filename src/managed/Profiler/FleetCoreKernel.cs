using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Numerics;

namespace CoISimProfiler;

// A worker never receives a world, entity, prototype, controller or path provider.
// Every operation here is over snapshot values in the game's fixed point formats.
internal static partial class FleetCore
{
    internal struct Input
    {
        internal Tile2f Position, Target;
        internal AngleDegrees1f Heading, MaxTurn;
        internal Fix32 Speed, Steering, Axles, Rear, TurnStep, Brake, Safety, Accel, DriveMax;
        internal RelTile1f MaxSpeed, Limit;
        internal Percent TurnFactor;
        internal bool Terminal;
    }

    internal struct Output
    {
        internal bool Valid;
        internal Fix32 Steering, Open, Blocked;
        internal RelTile1f Stop;
    }

    private static bool Within(int value, int bound) => value >= -bound && value <= bound;

    // Specialize for positive-speed, conventional non-pivot vehicles. The
    // high-curvature, unreachable and singular cases go to the stock method.
    internal static Output Predict(in Input q)
    {
        if (q.Speed.RawValue <= 0 || q.Speed.RawValue > 16384 ||
            q.Brake.RawValue < 1 || q.Brake.RawValue > 16384 ||
            q.Speed.RawValue / q.Brake.RawValue > 256 ||
            q.Safety.RawValue < 1024 || q.Safety.RawValue > 10240 ||
            q.Axles.RawValue <= 0 || q.Axles.RawValue > 65536 ||
            q.Rear.RawValue < 0 || q.Rear > q.Axles || !Within(q.Heading.Degrees.RawValue,360*1024) ||
            q.MaxTurn.Degrees.RawValue < 5*1024 || q.MaxTurn.Degrees.RawValue > 75*1024 ||
            q.TurnStep.RawValue <= 0 || q.TurnStep.RawValue > 180*1024 ||
            !Within(q.Steering.RawValue,q.MaxTurn.Degrees.RawValue) ||
            !(q.MaxSpeed > RelTile1f.Zero) || q.MaxSpeed.Value.RawValue > 16384 ||
            q.Accel.RawValue < 0 || q.Accel.RawValue > 16384 ||
            q.DriveMax.RawValue <= 0 || q.DriveMax.RawValue > 16384 ||
            q.TurnFactor < Percent.Zero || q.TurnFactor > Percent.Hundred ||
            !Within(q.Position.X.RawValue,1<<27) || !Within(q.Position.Y.RawValue,1<<27) ||
            !Within(q.Target.X.RawValue,1<<27) || !Within(q.Target.Y.RawValue,1<<27))
            return default;

        var offset = q.Target - q.Position;
        if (!Within(offset.X.RawValue,1<<16) || !Within(offset.Y.RawValue,1<<16) ||
            offset.IsZero || offset.LengthSqr < StopThreshold ||
            q.Heading.DirectionVector.AngleTo(offset.Vector2f).Abs > Behind) return default;
        var radius = q.Axles / (ReachFactor * q.MaxTurn).Tan().ToFix32();
        var turn = new RelTile2f(-q.Rear, radius);
        if ((offset - turn.Rotate(q.Heading)).LengthSqr <= turn.LengthSqr ||
            (offset - turn.SetY(-radius).Rotate(q.Heading)).LengthSqr <= turn.LengthSqr)
            return default;

        var local = offset.Rotate(-q.Heading);
        var request = local.Angle;
        if (request.Abs < q.MaxTurn && !TrySteering(local, q.Rear, q.Axles, out request))
            return default;
        var stop = SmoothDriver.ComputeDistanceToFullStop(q.Speed, q.Brake);
        Fix32 angle = q.MaxTurn.Degrees;
        Fix32 steering = Adjust(q.Steering, request.Degrees, -angle, angle, q.TurnStep, q.TurnStep);

        // Both outcomes are computed speculatively. The pathability result is
        // read once, at the original vehicle's turn, after steering is applied.
        var fraction = Percent.FromRatio(steering.Abs(), angle, false);
        var max = q.MaxSpeed;
        var turnCap = max.Lerp(max.ScaledBy(q.TurnFactor), fraction);
        var cap = q.Limit.IsPositive ? turnCap.Min(q.Limit).Min(max) : turnCap.Min(max);
        var distance = offset.Length;
        if (!q.Terminal) distance = distance.Times2Fast;
        var brakeCap = distance;
        if (distance >= q.Brake)
        {
            var b = q.Brake / q.Safety;
            brakeCap = (b + b.MultAsFix64(8 * distance + b).SqrtToFix32()) / 2;
        }
        var open = cap.Value.Min(brakeCap);
        var blocked = open.Min((max / 4).Value);
        return new Output {
            Valid = true, Steering = steering, Stop = new RelTile1f(stop),
            Open = Adjust(q.Speed, open, Fix32.Zero, q.DriveMax, q.Accel, q.Brake),
            Blocked = Adjust(q.Speed, blocked, Fix32.Zero, q.DriveMax, q.Accel, q.Brake)
        };
    }

    private static Fix32 Adjust(Fix32 old, Fix32 request, Fix32 lo, Fix32 hi, Fix32 up, Fix32 down)
    {
        var target = request.Clamp(lo, hi);
        var delta = (target < 0 ? old - target : target - old).Clamp(-down, up);
        return target < 0 ? old - delta : old + delta;
    }

    private static bool TrySteering(RelTile2f local, Fix32 rear, Fix32 axles, out AngleDegrees1f request)
    {
        request = default;
        if (local.Y.Abs() < Close)
        {
            request = local.Angle.ScaledBy(Scale);
            return true;
        }
        var laden = local.AddX(rear);
        // The vertical axis makes the intersection determinant +/- local.Y.
        // Exclude singular or excessive inputs before taking the quotient:
        // (192^2 + 128^2) / (2 * 0.049) fits the Q10 coordinate range.
        // Thus neither the zero-divisor nor the overflow logger is needed.
        if (laden.X.Abs() < Close || local.Y.IsNearZero() ||
            !Within(laden.X.RawValue,192*1024) || !Within(laden.Y.RawValue,128*1024)) return false;
        var mid = laden / (Fix32)2;
        var normal = new Line2f(mid.Vector2f,(mid + laden.RightOrthogonalVector).Vector2f);
        var axis = new Line2f(new Vector2f(0,0),new Vector2f(0,1));
        var intersection = axis.Intersect(normal);
        if (!intersection.HasValue) return false;
        var point = intersection.Value;
        // Retain the original diagnostics near singularities. The numerator
        // of either Q10 division is <= 2^16 and each denominator non-zero.
        if (point.X != Fix32.Zero || point.Y.IsZero || !Within(point.Y.RawValue,1<<26) ||
            (point.DistanceSqrTo(laden.Vector2f) - point.LengthSqr).Abs() >= Fix64.One)
            return false;
        var radians = (axles / point.Y).Atan();
        if (radians.IsZero) return true;
        if (radians.Sign() != point.Y.Sign()) return false;
        request = AngleDegrees1f.FromRadians(radians * (1 + (rear / laden.X).Min(1)));
        return true;
    }
}
