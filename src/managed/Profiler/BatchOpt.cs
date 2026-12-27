using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi.Core.Simulation;

namespace CoISimProfiler;

// Same budget as the game's Uncapped mode, only at 3x. Keep the controller's
// accounting, commands for every step, and all simulation and UI callbacks.
internal static class BatchOpt
{
    internal static void Install(Harmony owner)
    {
        var module = typeof(SimLoopEvents).Module;
        if ((module.ModuleVersionId != new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") &&
             module.ModuleVersionId != new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b")))
            throw new NotSupportedException("Unknown adaptive speed controller.");
        var type = module.GetType("Mafi.Core.Simulation.AdaptiveSimSpeedController", true);
        var method = AccessTools.DeclaredMethod(type, "ComputeMaxSteps");
        if (Harmony.GetPatchInfo(method)?.Owners.Count > 0)
            throw new NotSupportedException("Existing speed controller patch.");
        owner.Patch(method, transpiler: new HarmonyMethod(typeof(BatchOpt), nameof(Rewrite)));
    }

    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        int i = code.FindIndex(c => c.opcode == OpCodes.Brtrue);
        if (i < 1 || !(code[i-1].operand is System.Reflection.FieldInfo f) || f.Name != "m_mode" ||
            code[i+1].opcode != OpCodes.Ldarg_1 || !code[i+2].LoadsConstant(1))
            throw new NotSupportedException("Unexpected mode branch.");
        code.InsertRange(i+1, new [] {
            new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldc_I4_3),
            new CodeInstruction(OpCodes.Beq, code[i].operand)
        });
        return code;
    }
}
