using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi.Collections.ReadonlyCollections;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Vehicles;

namespace CoISimProfiler;

internal static class DriveOpt
{
    internal static void Install(Harmony harmony)
    {
        var atd = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "AutoTerrainDesignations");
        var mine = atd.GetType("AutoTerrainDesignations.AutoDepthDesignation+DefaultMine", true)!;
        if (mine.Module.ModuleVersionId != new Guid("fba548df-91b9-4ebd-9ba0-9b48c722c232") ||
            typeof(Vehicle).Module.ModuleVersionId != new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe"))
            throw new NotSupportedException("DriveOpt requires ATD 0.14.1 and game 0.8.8d.");

        var idle = AccessTools.DeclaredMethod(typeof(PathFindingEntity), "get_IsEngineIdle");
        var monitor = AccessTools.DeclaredMethod(typeof(Vehicle), "SkipNoMovementMonitoring");
        var mask = AccessTools.DeclaredMethod(mine, "ResolveMask", new[] { typeof(int[]) });
        foreach (var method in new[] { idle, monitor, mask })
            if (method == null || Harmony.GetPatchInfo(method)?.Owners.Count > 0)
                throw new NotSupportedException($"Missing or modified DriveOpt target {method}.");
        try
        {
            harmony.Patch(idle, transpiler: new HarmonyMethod(typeof(DriveOpt), nameof(Idle)));
            harmony.Patch(monitor, transpiler: new HarmonyMethod(typeof(DriveOpt), nameof(Monitor)));
            harmony.Patch(mask, transpiler: new HarmonyMethod(typeof(DriveOpt), nameof(Mask)));
        }
        catch
        {
            foreach (var method in new[] { idle, monitor, mask })
                harmony.Unpatch(method, HarmonyPatchType.Transpiler, harmony.Id);
            throw;
        }
    }

    // Moving vehicles cannot be idle. Only traverse the job queue at zero speed.
    private static IEnumerable<CodeInstruction> Idle(IEnumerable<CodeInstruction> instructions)
    {
        var c = instructions.ToList();
        if (c.Count != 11 || (c[1].operand as MethodInfo)?.Name != "get_HasTrueJob" ||
            (c[4].operand as MethodInfo)?.Name != "get_Speed" || (c[7].operand as MethodInfo)?.Name != "get_IsZero" ||
            c[2].opcode != OpCodes.Brtrue)
            throw new NotSupportedException("Unexpected engine idle IL.");
        return new[] { c[3], c[4], c[5], c[6], c[7], new CodeInstruction(OpCodes.Brfalse, c[2].operand),
            c[0], c[1], new CodeInstruction(OpCodes.Ldc_I4_0), new CodeInstruction(OpCodes.Ceq), c[8], c[9], c[10] };
    }

    // The original final OR term makes state 8 unconditional. Check it before
    // walking every remaining road segment on a stopped road vehicle.
    private static IEnumerable<CodeInstruction> Monitor(IEnumerable<CodeInstruction> instructions)
    {
        var c = instructions.ToList();
        if (c.Count != 58 || (c[52].operand as MethodInfo)?.Name != "get_DrivingState" ||
            c[53].opcode != OpCodes.Ldc_I4_8 || c[50].opcode != OpCodes.Beq ||
            (c[30].operand as MethodInfo)?.Name != "get_CurrentJob" ||
            (c[37].operand as MethodInfo)?.Name != "get_CurrentJob" || c[31].opcode != OpCodes.Stloc_3)
            throw new NotSupportedException("Unexpected movement monitor IL.");
        var state = c.GetRange(51, 3);
        state.Add(new CodeInstruction(OpCodes.Beq, c[50].operand));
        c.RemoveRange(51, 4);
        c.Insert(51, new CodeInstruction(OpCodes.Ldc_I4_0));
        // Reuse the same Option checked for IsNone immediately above.
        c.RemoveRange(35, 3);
        c.Insert(35, new CodeInstruction(OpCodes.Ldloc_3));
        c.InsertRange(0, state);
        return c;
    }

    private static IEnumerable<CodeInstruction> Mask(IEnumerable<CodeInstruction> instructions)
    {
        var c = instructions.ToList();
        if (c.Count != 27 || (c[3].operand as MethodInfo)?.Name != "get_AllZones" ||
            (c[24].operand as FieldInfo)?.Name != "DEFAULT_ZONE_MASK" ||
            (c[25].operand as MethodInfo)?.DeclaringType?.Name != "DefaultMineZoneSnapshot")
            throw new NotSupportedException("Unexpected ATD zone mask IL.");
        return new[] { c[0], c[1], c[2], c[3], c[24],
            new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(DriveOpt), nameof(Resolve))), c[26] };
    }

    // ATD captures zone IDs, never bit positions. Read the current zones and
    // their masks on every query, including after zone deletion or bit reuse.
    internal static ulong Resolve(int[] ids, IIndexable<LogisticsZone> zones, ulong fallback)
    {
        if (ids.Length == 0) return fallback;
        ulong mask = 0;
        for (int i = 0; i < zones.Count; i++)
        {
            var zone = zones[i];
            if (zone.IsDefaultZone || zone.IsDestroyed) continue;
            for (int j = 0; j < ids.Length; j++)
                if (ids[j] == zone.Id.Value)
                {
                    mask |= zone.Mask;
                    break;
                }
        }
        return mask == 0 ? fallback : mask;
    }
}
