using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace CoISimProfiler;

// Visual-only experiment. Let the original "out of range" path age out a
// whole belt cell only when its union box misses even the wider frustum.
// Keep the last-sync transition, always-processed pipes and all game updates.
internal static class CellOpt
{
    // Keep module triples paired. Cell-only tests load Mafi.Unity by name.
    internal static bool Supported(Guid? unity, Guid? core = null, Guid? mafi = null)
    {
        if (unity == new Guid("bf48bfca-589b-4989-b8a3-d77dd3eeeeac"))
            return (!core.HasValue || core == new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe")) &&
                   (!mafi.HasValue || mafi == new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19"));
        if (unity == new Guid("d6fd86f8-e18d-414c-b2bb-afece8f0d7b3"))
            return (!core.HasValue || core == new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b")) &&
                   (!mafi.HasValue || mafi == new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"));
        return false;
    }

    internal static void Install(Harmony h)
    {
        var type = AccessTools.TypeByName("Mafi.Unity.Factory.Transports.InstancedChunkBasedTransportsRenderer");
        if (type == null || !Supported(type.Module.ModuleVersionId))
            throw new NotSupportedException("Unknown transport renderer.");
        var target = AccessTools.DeclaredMethod(type,"updateSimEnd");
        if (Harmony.GetPatchInfo(target)?.Owners.Any(id => id != h.Id) == true)
            throw new NotSupportedException("Renderer conflict.");
        h.Patch(target, transpiler: new HarmonyMethod(typeof(CellOpt),nameof(Rewrite)));
    }

    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var c = instructions.ToList();
        int i = c.FindIndex(x => (x.operand as MethodInfo)?.Name == "SqrDistanceTo");
        if (i < 5 || c[i-5].opcode != OpCodes.Ldloc_0 ||
            (c[i-3].operand as FieldInfo)?.Name != "m_cellBounds" || c[i-1].opcode != OpCodes.Ldelema ||
            c[i+1].opcode != OpCodes.Ldloc_2 || c[i+2].opcode != OpCodes.Cgt_Un ||
            c[i+4].opcode != OpCodes.Ceq || c[i+5].opcode != OpCodes.Stloc_S)
            throw new NotSupportedException("Unexpected grid loop.");
        var distance = (MethodInfo)c[i].operand;
        var classify = AccessTools.DeclaredMethod(distance.DeclaringType, "Classify",
            new[] { distance.GetParameters()[0].ParameterType });
        if (classify?.ReturnType != typeof(int)) throw new NotSupportedException("Unexpected camera.");
        var done = generator.DefineLabel();
        c[i+5].labels.Add(done);
        c.InsertRange(i+5, new [] {
            new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Brfalse,done),
            new CodeInstruction(OpCodes.Pop),
            c[i-5].Clone(), c[i-4].Clone(), c[i-3].Clone(), c[i-2].Clone(), c[i-1].Clone(),
            new CodeInstruction(OpCodes.Callvirt,classify),
            new CodeInstruction(OpCodes.Ldc_I4_0), new CodeInstruction(OpCodes.Cgt_Un)
        });
        return c;
    }
}
