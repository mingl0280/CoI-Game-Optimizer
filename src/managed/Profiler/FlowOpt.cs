using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi.Core.Factory.Transports;

namespace CoISimProfiler
{
    internal static class FlowOpt
    {
        private const string Update = "Mafi.Core.Entities.IEntityWithSimUpdate.SimUpdate";
        private const string Gate = "Mafi.Core.Ports.IEntityWithPortsEarlyExit.CouldReceiveFromPortEarlyExit";

        internal static void Install(Harmony harmony)
        {
            var t = typeof(Transport);
            if (t.Module.ModuleVersionId != new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") ||
                AccessTools.Field(t, "m_products")?.FieldType.Module.ModuleVersionId != new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19"))
                throw new NotSupportedException("Flow optimization requires the tested 0.8.8d assemblies.");
            var update = AccessTools.DeclaredMethod(t, Update);
            var gate = AccessTools.DeclaredMethod(t, Gate);
            if (update == null || gate == null || Harmony.GetPatchInfo(gate)?.Transpilers.Count > 0 ||
                Harmony.GetPatchInfo(update)?.Transpilers.Count > 0)
                throw new InvalidOperationException("Unexpected transport methods.");
            harmony.Patch(update, transpiler: new HarmonyMethod(typeof(FlowOpt), nameof(InlineCounters)));
            try { harmony.Patch(gate, transpiler: new HarmonyMethod(typeof(FlowOpt), nameof(Tail))); }
            catch
            {
                harmony.Unpatch(update, HarmonyPatchType.Transpiler, harmony.Id);
                throw;
            }
        }

        // Inline only these three parameterless counter methods. Keep their
        // original IL, including monthly rollover and the history callback.
        private static IEnumerable<CodeInstruction> InlineCounters(IEnumerable<CodeInstruction> instructions,
            ILGenerator generator)
        {
            var counter = AccessTools.Field(typeof(Transport), "m_productivityCounter").FieldType;
            var receiver = generator.DeclareLocal(counter.MakeByRefType());
            int sites = 0;
            foreach (var op in instructions)
            {
                if (op.opcode != OpCodes.Call || !(op.operand is MethodInfo m) || m.DeclaringType != counter ||
                    (m.Name != "ReportCategoryA" && m.Name != "ReportCategoryB" && m.Name != "ReportCategoryD"))
                {
                    yield return op;
                    continue;
                }
                if (Harmony.GetPatchInfo(m)?.Owners.Count > 0 || op.blocks.Count != 0 ||
                    m.GetMethodBody()!.LocalVariables.Count != 0)
                    throw new InvalidOperationException("Unexpected counter implementation.");
                ++sites;
                yield return new CodeInstruction(OpCodes.Stloc, receiver).MoveLabelsFrom(op);
                var body = PatchProcessor.GetOriginalInstructions(m, generator);
                if (body.Last().opcode != OpCodes.Ret || body.Count(i => i.opcode == OpCodes.Ret) != 1)
                    throw new InvalidOperationException("Unexpected counter return.");
                foreach (var i in body)
                {
                    if (i.opcode == OpCodes.Ldarg_0)
                    {
                        i.opcode = OpCodes.Ldloc;
                        i.operand = receiver;
                    }
                    else if (i.opcode == OpCodes.Ret) i.opcode = OpCodes.Nop;
                    yield return i;
                }
            }
            if (sites != 5) throw new InvalidOperationException("Unexpected transport accounting sites.");
        }

        // The original IsEmpty branch dominates get_Last. The gate reads
        // trajectory and quantity without mutating the product or calling any
        // transfer code. Keep that decision live on every single invocation.
        private static IEnumerable<CodeInstruction> Tail(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var queue = AccessTools.Field(typeof(Transport), "m_products").FieldType;
            var product = queue.GetGenericArguments().Single();
            var getter = AccessTools.PropertyGetter(queue, "Last");
            var code = instructions.ToList();
            int at = code.FindIndex(i => i.Calls(getter));
            int addr = code.FindIndex(i => i.opcode == OpCodes.Ldloca_S);
            if (at < 1 || addr <= at + 2 || code[at + 1].opcode != OpCodes.Stloc_0 ||
                code[at + 2].opcode != OpCodes.Ldloc_0 || code.Count(i => i.Calls(getter)) != 1 ||
                code.Count(i => i.opcode == OpCodes.Ldloca_S) != 1 ||
                !code.Take(at).Any(i => i.Calls(AccessTools.PropertyGetter(queue, "IsEmpty"))) ||
                code.Any(i => i.operand is MethodInfo method && Harmony.GetPatchInfo(method)?.Owners.Count > 0))
                throw new InvalidOperationException("Unexpected or modified transport gate.");
            var ring = generator.DeclareLocal(queue);
            var item = generator.DeclareLocal(product.MakeByRefType());
            var decrement = generator.DefineLabel();
            // As in Mafi.Queueue.PeekLast, slot before m_tail wraps at zero.
            code[at].opcode = OpCodes.Stloc;
            code[at].operand = ring;
            code[at + 1].opcode = OpCodes.Stloc;
            code[at + 1].operand = item;
            foreach (int index in new[] { at + 2, addr })
            {
                code[index].opcode = OpCodes.Ldloc;
                code[index].operand = item;
            }
            code.InsertRange(at + 1, new[]
            {
                new CodeInstruction(OpCodes.Ldloc, ring),
                CodeInstruction.LoadField(queue, "m_array"),
                new CodeInstruction(OpCodes.Ldloc, ring),
                CodeInstruction.LoadField(queue, "m_tail"),
                new CodeInstruction(OpCodes.Dup),
                new CodeInstruction(OpCodes.Brtrue, decrement),
                new CodeInstruction(OpCodes.Pop),
                new CodeInstruction(OpCodes.Dup),
                new CodeInstruction(OpCodes.Ldlen),
                new CodeInstruction(OpCodes.Conv_I4),
                new CodeInstruction(OpCodes.Ldc_I4_1).WithLabels(decrement),
                new CodeInstruction(OpCodes.Sub),
                new CodeInstruction(OpCodes.Ldelema, product),
            });
            return code;
        }
    }
}
