using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Numerics;

namespace CoISimProfiler;

// Only uses the current call's inputs. No simulation state is retained.
internal static class FleetFast
{
    internal static void Reset() { }

    internal static void Install(Harmony h)
    {
        var d = typeof(DrivingEntity);
        var s = typeof(SmoothDriver);
        if (d.Module.ModuleVersionId != new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") ||
            typeof(Fix32).Module.ModuleVersionId != new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19"))
            throw new NotSupportedException("Unrecognized 0.8.8d driving arithmetic.");
        var forward = AccessTools.DeclaredMethod(d, "handleDrivingForwards");
        var steer = AccessTools.DeclaredMethod(d, "getRequiredSteeringAngleFor");
        var braking = AccessTools.DeclaredMethod(s, "ComputeDistanceToFullStop");
        var adjust = AccessTools.DeclaredMethod(s, "KeepSpeed", new[] {typeof(Fix32)});
        var targets = new[] { forward, steer, braking, adjust };
        var extra = new[] { AccessTools.DeclaredMethod(s, "get_Speed"), AccessTools.DeclaredMethod(s, "set_Speed"),
            AccessTools.DeclaredMethod(typeof(Line2f), "Intersect"), AccessTools.DeclaredMethod(typeof(Vector2f), "AngleTo") };
        foreach (var m in targets.Concat(extra))
            if (m == null || Harmony.GetPatchInfo(m)?.Owners.Count > 0)
                throw new NotSupportedException("Missing or modified FleetFast target " + m);
        if (forward.GetMethodBody()?.GetILAsByteArray()?.Length != 827 ||
            steer.GetMethodBody()?.GetILAsByteArray()?.Length != 572 ||
            braking.GetMethodBody()?.GetILAsByteArray()?.Length != 72 ||
            adjust.GetMethodBody()?.GetILAsByteArray()?.Length != 152 ||
            ((AngleDegrees1f)AccessTools.Field(d, "s_goalBehindAngle").GetValue(null)!).Degrees.RawValue < 10240 ||
            ((AngleDegrees1f)AccessTools.Field(d, "MAX_GOAL_ANGLE_BEFORE_STARTING").GetValue(null)!).Degrees.RawValue < 10240)
            throw new NotSupportedException("Unexpected driving thresholds or method layout.");
        var rewrite = new HarmonyMethod(typeof(FleetFast), nameof(Rewrite));
        var installed = new List<MethodInfo>();
        try
        {
            foreach (var m in targets)
            {
                h.Patch(m, transpiler: rewrite);
                installed.Add(m);
            }
        }
        catch
        {
            foreach (var m in installed)
                h.Unpatch(m, AccessTools.DeclaredMethod(typeof(FleetFast), nameof(Rewrite)));
            throw;
        }
    }

    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions,
        MethodBase __originalMethod, ILGenerator generator)
    {
        var c = instructions.ToList();
        CodeInstruction Call(string name) => new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(FleetFast), name));
        if (__originalMethod.DeclaringType == typeof(DrivingEntity))
        {
            bool angle = __originalMethod.Name == "handleDrivingForwards";
            var from = angle ? AccessTools.DeclaredMethod(typeof(Vector2f), "AngleTo")
                : AccessTools.DeclaredMethod(typeof(Line2f), "Intersect");
            var site = c.Single(i => i.opcode == OpCodes.Call && i.Calls(from));
            site.operand = Call(angle ? nameof(GoalTestAngle) : nameof(SteeringIntersection)).operand;
            return c;
        }
        var fallback = generator.DefineLabel();
        c[0].labels.Add(fallback);
        var head = new List<CodeInstruction>();
        if (__originalMethod.Name == "ComputeDistanceToFullStop")
        {
            var raw = generator.DeclareLocal(typeof(Fix32));
            head.Add(new CodeInstruction(OpCodes.Ldarg_0));
            head.Add(new CodeInstruction(OpCodes.Ldarg_1));
            head.Add(new CodeInstruction(OpCodes.Ldloca, raw));
            head.Add(Call(nameof(Stop)));
            head.Add(new CodeInstruction(OpCodes.Brfalse, fallback));
            head.Add(new CodeInstruction(OpCodes.Ldloc, raw));
        }
        else
        {
            void Field(string name, bool address = false)
            {
                head.Add(new CodeInstruction(OpCodes.Ldarg_0));
                head.Add(new CodeInstruction(address ? OpCodes.Ldflda : OpCodes.Ldfld,
                    AccessTools.DeclaredField(typeof(SmoothDriver), name)));
            }
            Field("<Speed>k__BackingField", true);
            head.Add(new CodeInstruction(OpCodes.Ldarg_1));
            Field("m_maxBackwardsSpeed");
            Field("m_maxForwardsSpeed");
            Field("m_maxAcceleration");
            Field("m_maxBraking");
            head.Add(Call(nameof(Adjust)));
            head.Add(new CodeInstruction(OpCodes.Brfalse, fallback));
        }
        head.Add(new CodeInstruction(OpCodes.Ret));
        c.InsertRange(0, head);
        return c;
    }

    // In this caller only, the angle's sole uses are two Abs > threshold
    // comparisons (100 and 10 degrees). For a positive dot and |cross|/dot
    // <= 1/8, atanQ30's final multiplier is between 0 and 1. Including
    // rounding, the game gives < 7.17 degrees. Keep both original tests.
    internal static AngleDegrees1f GoalTestAngle(ref Vector2f heading, Vector2f offset)
    {
        long x = heading.X.RawValue, y = heading.Y.RawValue;
        long u = offset.X.RawValue, v = offset.Y.RawValue;
        if (x >= -1024 && x <= 1024 && y >= -1024 && y <= 1024)
        {
            long dot = x*u + y*v;
            long cross = x*v - y*u;
            if (dot > 0 && dot <= uint.MaxValue && Math.Abs(cross) <= (dot >> 3)) return default;
        }
        return heading.AngleTo(offset);
    }

    // The game's first line is the vertical unit axis through the origin.
    // Its cross product is zero; the second line alone provides the y
    // intercept. Keep Fix64's truncation and ToFix32's signed rounding.
    internal static Vector2f? SteeringIntersection(ref Line2f axis, Line2f line)
    {
        long x = line.P0.X.RawValue, y = line.P0.Y.RawValue;
        long u = line.P1.X.RawValue, v = line.P1.Y.RawValue;
        long dx = x - u;
        if (axis.P0.X.RawValue == 0 && axis.P0.Y.RawValue == 0 &&
            axis.P1.X.RawValue == 0 && axis.P1.Y.RawValue == 1024 &&
            Math.Abs(x) <= 1048576 && Math.Abs(y) <= 1048576 &&
            Math.Abs(u) <= 1048576 && Math.Abs(v) <= 1048576 &&
            !Fix32.FromRaw((int)dx).IsNearZero())
        {
            long quotient = ((x*v - y*u) << 10) / dx;
            long raw = (quotient + (quotient < 0 ? -512 : 512)) / 1024;
            if (raw > int.MinValue && raw <= int.MaxValue)
                return new Vector2f(Fix32.Zero, Fix32.FromRaw((int)raw));
        }
        return axis.Intersect(line);
    }

    // Original formula evaluates the speed/braking ratio in Q10, rounds
    // division by two away from zero, then truncates the final product.
    internal static bool Stop(Fix32 speed, Fix32 braking, out Fix32 result)
    {
        result = default;
        long b = braking.RawValue;
        if (b <= 0) return false;
        long ratio = ((Math.Abs((long)speed.RawValue) << 10) + (b >> 1)) / b;
        if (ratio > 1024 * 1024 || speed.RawValue == int.MinValue) return false;
        long n = ratio >> 10;
        long triangular = ((2*ratio - 1024 - (n << 10))*n + 1) >> 1;
        long raw = (triangular * b) >> 10;
        if (raw > int.MaxValue) return false;
        result = Fix32.FromRaw((int)raw);
        return true;
    }

    // The speed accessor is a field load/store on this build. Bound all
    // inputs before subtraction so overflow diagnostics stay on stock IL.
    internal static bool Adjust(ref Fix32 speed, Fix32 request, Fix32 reverse, Fix32 forward,
        Fix32 acceleration, Fix32 brake)
    {
        int old = speed.RawValue, target = request.RawValue;
        int back = reverse.RawValue, max = forward.RawValue;
        int up = acceleration.RawValue, down = brake.RawValue;
        const int limit = 1 << 28;
        if (old < -limit || old > limit || (uint)back > limit || (uint)max > limit ||
            (uint)up > limit || (uint)down > limit) return false;
        target = target < -back ? -back : target > max ? max : target;
        int delta = target < 0 ? old - target : target - old;
        delta = delta < -down ? -down : delta > up ? up : delta;
        speed = Fix32.FromRaw(target < 0 ? old - delta : old + delta);
        return true;
    }
}
