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

internal static class VehicleOpt
{
    private const int Turn = 360 * 1024;
    private static readonly MethodInfo DirectionGetter = AccessTools.PropertyGetter(typeof(AngleDegrees1f), "DirectionVector");

    private static class Lookup
    {
        internal static readonly Vector2f[] Directions = Build();
        private static Vector2f[] Build()
        {
            var entries = new Vector2f[Turn];
            for (int i = 0; i < entries.Length; i++)
                entries[i] = AngleDegrees1f.FromDegrees(Fix32.FromRaw(i)).DirectionVector;
            return entries;
        }
    }

    internal static void Install(Harmony harmony)
    {
        if (typeof(DrivingEntity).Module.ModuleVersionId != new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") ||
            typeof(Fix64).Module.ModuleVersionId != new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19"))
            throw new NotSupportedException("Unknown vehicle math build.");

        var divide = AccessTools.DeclaredMethod(typeof(MafiMath), "TryDiv128To64",
            new[] { typeof(ulong), typeof(ulong), typeof(ulong), typeof(ulong).MakeByRefType() });
        var callers = new[] { "handleDrivingForwardsOnRoad", "TryFindVehicleAheadOnRoad",
            "PerformMoveStep", "performMoveStepOnRoad", "handleDrivingForwards", "handleDrivingBackwards",
            "isTargetUnreachable" }.Select(name => AccessTools.DeclaredMethod(typeof(DrivingEntity), name,
                name == "isTargetUnreachable" ? new[] { typeof(Fix32) } : null)).ToArray();
        foreach (var method in callers.Concat(new[] { divide, DirectionGetter }))
            if (method == null || Harmony.GetPatchInfo(method)?.Owners.Count > 0)
                throw new NotSupportedException($"Missing or modified vehicle math target {method}.");

        // Populate from the unmodified game's exact fixed-point trigonometry.
        // No vehicle state or floating-point approximations enter the table.
        _ = Lookup.Directions.Length;
        var installed = new List<MethodInfo>();
        try
        {
            harmony.Patch(divide, transpiler: new HarmonyMethod(typeof(VehicleOpt), nameof(Division)));
            installed.Add(divide);
            var patch = new HarmonyMethod(typeof(VehicleOpt), nameof(ReplaceDirections));
            foreach (var caller in callers)
            {
                harmony.Patch(caller, transpiler: patch);
                installed.Add(caller);
            }
        }
        catch
        {
            foreach (var method in installed)
                harmony.Unpatch(method, HarmonyPatchType.Transpiler, harmony.Id);
            throw;
        }
    }

    // Road projections reach this shared primitive through Fix64 division.
    // When the high word is zero and the divisor nonzero, the full quotient
    // fits in one word. Keep the game's original zero and overflow handling.
    private static IEnumerable<CodeInstruction> Division(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var c = instructions.ToList();
        if (c.Count != 172 || c[0].opcode != OpCodes.Ldarg_0 || c[1].opcode != OpCodes.Ldarg_2 ||
            c[2].opcode != OpCodes.Blt_Un || c[3].opcode != OpCodes.Ldarg_3)
            throw new NotSupportedException("Unexpected unsigned division IL.");
        var original = generator.DefineLabel();
        c[0].labels.Add(original);
        c.InsertRange(0, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Brtrue, original),
            new CodeInstruction(OpCodes.Ldarg_2), new CodeInstruction(OpCodes.Brfalse, original),
            new CodeInstruction(OpCodes.Ldarg_3), new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Ldarg_2), new CodeInstruction(OpCodes.Div_Un),
            new CodeInstruction(OpCodes.Stind_I8), new CodeInstruction(OpCodes.Ldc_I4_1),
            new CodeInstruction(OpCodes.Ret)
        });
        return c;
    }

    private static IEnumerable<CodeInstruction> ReplaceDirections(IEnumerable<CodeInstruction> instructions)
    {
        var c = instructions.ToList();
        var sites = c.Where(i => i.opcode == OpCodes.Call && i.Calls(DirectionGetter)).ToArray();
        if (sites.Length == 0) throw new NotSupportedException("Missing driver direction read.");
        var fast = AccessTools.DeclaredMethod(typeof(VehicleOpt), nameof(Direction));
        foreach (var site in sites) site.operand = fast;
        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector2f Direction(ref AngleDegrees1f angle)
    {
        int raw = angle.Degrees.RawValue;
        return unchecked((uint)raw) < Turn ? Lookup.Directions[raw] : angle.DirectionVector;
    }
}
