using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Products;

namespace CoISimProfiler;

internal static class MachineOpt
{
    internal static void Install(Harmony harmony)
    {
        if (typeof(Machine).Module.ModuleVersionId != new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") ||
            typeof(Percent).Module.ModuleVersionId != new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19"))
            throw new NotSupportedException("Unsupported machine or product type build.");

        var matches = AccessTools.DeclaredMethod(typeof(ProductType), "Matches", new[] { typeof(ProductType) });
        var update = AccessTools.DeclaredMethod(typeof(Machine), "SimUpdateInternal", Type.EmptyTypes);
        var progress = AccessTools.DeclaredPropertyGetter(typeof(Machine), "ProgressPerc");
        if (matches?.GetMethodBody()?.GetILAsByteArray()?.Length != 238 ||
            update?.GetMethodBody()?.GetILAsByteArray()?.Length != 958 ||
            progress?.GetMethodBody()?.GetILAsByteArray()?.Length != 78 ||
            Harmony.GetPatchInfo(progress)?.Owners.Count > 0 ||
            Harmony.GetPatchInfo(matches)?.Transpilers.Count > 0 ||
            Harmony.GetPatchInfo(update)?.Transpilers.Count > 0)
            throw new NotSupportedException("Machine progress or product type checks changed.");

        harmony.Patch(matches, transpiler: new HarmonyMethod(typeof(MachineOpt), nameof(Match)));
        try { harmony.Patch(update, transpiler: new HarmonyMethod(typeof(MachineOpt), nameof(Progress))); }
        catch { harmony.Unpatch(matches, HarmonyPatchType.Transpiler, harmony.Id); throw; }
    }

    // In this build equal type references always match, including NONE/NONE
    // and both sentinel pairs. All other pairs retain the original checks.
    private static IEnumerable<CodeInstruction> Match(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var type = AccessTools.Field(typeof(ProductType), "m_protoType");
        if (code.Count != 77 || type?.FieldType != typeof(Type) ||
            code[0].opcode != OpCodes.Ldarg_0 || !code[1].LoadsField(type) ||
            code[5].opcode != OpCodes.Ldarg_1 || !code[6].LoadsField(type) ||
            code[27].opcode != OpCodes.Brtrue || code[34].opcode != OpCodes.Ldc_I4_1 ||
            !code[34].labels.Contains((Label)code[27].operand) || code[35].opcode != OpCodes.Ret)
            throw new NotSupportedException("Unexpected ProductType.Matches IL.");
        code.InsertRange(0, new[] { code[0].Clone(), code[1].Clone(), code[5].Clone(), code[6].Clone(),
            new CodeInstruction(OpCodes.Beq, code[27].operand) });
        return code;
    }

    // The animation path reads ProgressPerc twice with only a local percentage
    // test in between. Reuse its first result for 0 < progress < 100%.
    // Zero and saturated values still run the original second getter so that
    // divide-by-zero and overflow diagnostics retain their exact behavior.
    private static IEnumerable<CodeInstruction> Progress(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var code = instructions.ToList();
        var getter = AccessTools.DeclaredPropertyGetter(typeof(Machine), "ProgressPerc");
        var raw = AccessTools.Field(typeof(Percent), "RawValue");
        if (code.Count != 287 || raw?.FieldType != typeof(int) || !code[230].Calls(getter) ||
            code[231].opcode != OpCodes.Stloc_S || code[232].opcode != OpCodes.Ldloca_S ||
            !Equals(code[231].operand, code[232].operand) ||
            !code[233].Calls(AccessTools.DeclaredPropertyGetter(typeof(Percent), "IsNearHundred")) ||
            code[234].opcode != OpCodes.Brtrue || code[235].opcode != OpCodes.Ldarg_0 ||
            !code[236].Calls(getter) || code[237].opcode != OpCodes.Br)
            throw new NotSupportedException("Unexpected Machine.SimUpdateInternal IL.");
        var fallback = generator.DefineLabel();
        code[235].labels.Add(fallback);
        code.InsertRange(235, new[] {
            code[232].Clone(), new CodeInstruction(OpCodes.Ldfld, raw),
            new CodeInstruction(OpCodes.Ldc_I4_1), new CodeInstruction(OpCodes.Sub),
            new CodeInstruction(OpCodes.Ldc_I4, 99999), new CodeInstruction(OpCodes.Bge_Un, fallback),
            new CodeInstruction(OpCodes.Ldloc_S, code[231].operand), new CodeInstruction(OpCodes.Br, code[237].operand)
        });
        return code;
    }
}
