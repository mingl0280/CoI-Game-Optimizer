using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;

namespace CoISimProfiler;

internal static class RoadOpt
{
    internal static void Install(Harmony harmony)
    {
        var method = AccessTools.DeclaredMethod(typeof(DrivingEntity), "FindClosestPointOnRoad",
            new[] { typeof(Tile2f), typeof(RelTile1f) });
        var core = typeof(DrivingEntity).Module.ModuleVersionId;
        var math = typeof(Fix64).Module.ModuleVersionId;
        bool supported = (core == new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") &&
                          math == new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19")) ||
                         (core == new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") &&
                          math == new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"));
        if (!supported || method?.GetMethodBody()?.GetILAsByteArray()?.Length != 670 ||
            Harmony.GetPatchInfo(method)?.Owners.Count > 0)
            throw new NotSupportedException("RoadOpt requires a tested game build and unmodified road projection.");
        harmony.Patch(method, transpiler: new HarmonyMethod(typeof(RoadOpt), nameof(Rewrite)));
    }

    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var c = instructions.ToList();
        if (c.Count != 227 || c[107].opcode != OpCodes.Stloc_S ||
            (c[130].operand as MethodInfo)?.Name != "Dot" ||
            (c[132].operand as MethodInfo)?.Name != "op_Division" ||
            (c[205].operand as FieldInfo)?.Name != "MAX_DISTANCE_TO_ROAD_NODE_SQUARED" ||
            c[185].opcode != OpCodes.Ldc_I4_1)
            throw new NotSupportedException("Unexpected road projection IL.");

        // Keep the game's exact traversal, projection, strict ties and fallback.
        var next = generator.DefineLabel();
        c[184].labels.Add(next);
        c.InsertRange(108, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_1), c[109].Clone(), c[108].Clone(),
            c[155].Clone(), c[158].Clone(), c[205].Clone(),
            new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(RoadOpt), nameof(Skip))),
            new CodeInstruction(OpCodes.Brtrue, next)
        });
        return c;
    }

    // Interpolation uses a + (((b-a)*t) >> 10) with t clamped to [0,1024].
    // Each coordinate therefore stays within the inclusive endpoint interval.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool Skip(Tile2f point, Tile3f a, Tile3f b, bool found, Fix64 best, Fix64 cutoff)
    {
        long ax = (long)a.X.RawValue - point.X.RawValue, bx = (long)b.X.RawValue - point.X.RawValue;
        long ay = (long)a.Y.RawValue - point.Y.RawValue, by = (long)b.Y.RawValue - point.Y.RawValue;
        // Bound both subtractions and the original dot product, squared lengths
        // and quotient. A nonzero segment has length >= 1 raw unit, so the
        // projection ratio here is <= sqrt(2)*2^19 and fits Fix32. Outside
        // this range keep the original arithmetic and overflow diagnostics.
        const long limit = 1L << 19;
        if (unchecked((ulong)(ax + limit)) > 2 * limit || unchecked((ulong)(bx + limit)) > 2 * limit ||
            unchecked((ulong)(ay + limit)) > 2 * limit || unchecked((ulong)(by + limit)) > 2 * limit)
            return false;
        long dx = ax > 0 && bx > 0 ? Math.Min(ax, bx) : ax < 0 && bx < 0 ? Math.Max(ax, bx) : 0;
        long dy = ay > 0 && by > 0 ? Math.Min(ay, by) : ay < 0 && by < 0 ? Math.Max(ay, by) : 0;
        long threshold = found ? Math.Min(best.RawValue, cutoff.RawValue) : cutoff.RawValue;
        return dx * dx + dy * dy >= threshold;
    }
}
