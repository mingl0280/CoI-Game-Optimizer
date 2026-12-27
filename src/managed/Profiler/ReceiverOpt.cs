using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;

namespace CoISimProfiler;

internal static class ReceiverOpt
{
    private const string Gate = "Mafi.Core.Ports.IEntityWithPortsEarlyExit.CouldReceiveFromPortEarlyExit";

    internal static void Install(Harmony harmony)
    {
        var belt = AccessTools.DeclaredMethod(typeof(Transport), Gate);
        var sender = AccessTools.DeclaredMethod(typeof(MiniZipper), "trySendFromSlot", new[] { typeof(int) });
        if (typeof(Transport).Module.ModuleVersionId != new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") ||
            AccessTools.Field(typeof(Transport), "m_products")?.FieldType.Module.ModuleVersionId != new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19") ||
            belt?.GetMethodBody()?.GetILAsByteArray()?.Length != 89 ||
            sender?.GetMethodBody()?.GetILAsByteArray()?.Length != 257 ||
            Harmony.GetPatchInfo(belt)?.Transpilers.Count > 0 ||
            Harmony.GetPatchInfo(sender)?.Transpilers.Count > 0)
            throw new NotSupportedException("Unexpected transport or mini-zipper implementation.");

        harmony.Patch(belt, transpiler: new HarmonyMethod(typeof(ReceiverOpt), nameof(Belt)));
        try { harmony.Patch(sender, transpiler: new HarmonyMethod(typeof(ReceiverOpt), nameof(SingleOutput))); }
        catch { harmony.Unpatch(belt, HarmonyPatchType.Transpiler, harmony.Id); throw; }
    }

    // The tail can fill in place, even without a version change. Read the
    // current ring and the live position and quantity on every query.
    private static IEnumerable<CodeInstruction> Belt(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var c = instructions.ToList();
        var queue = AccessTools.Field(typeof(Transport), "m_products").FieldType;
        var product = queue.GetGenericArguments().Single();
        var array = AccessTools.Field(queue, "m_array");
        var tail = AccessTools.Field(queue, "m_tail");
        var packed = AccessTools.Field(product, "QuantityAndData");
        if (c.Count != 32 || queue.IsValueType || array?.FieldType != product.MakeArrayType() ||
            tail?.FieldType != typeof(int) || packed?.FieldType != typeof(byte) ||
            !c[2].Calls(AccessTools.PropertyGetter(queue, "IsEmpty")) ||
            !c[8].Calls(AccessTools.PropertyGetter(queue, "Last")) ||
            !c[11].LoadsField(AccessTools.Field(product, "TrajectoryIndexRelative")) ||
            !c[16].Calls(AccessTools.DeclaredPropertyGetter(typeof(Transport), "Prototype")) ||
            !c[24].Calls(AccessTools.PropertyGetter(product, "Quantity")) ||
            !c[27].LoadsField(AccessTools.Field(typeof(TransportProto), "MaxQuantityPerTransportedProduct")) ||
            c.Any(i => i.operand is MethodInfo m && Harmony.GetPatchInfo(m)?.Owners.Count > 0))
            throw new NotSupportedException("Unexpected or instrumented transport gate.");

        var ring = generator.DeclareLocal(queue);
        var slot = generator.DeclareLocal(product.MakeByRefType());
        var proto = generator.DeclareLocal(typeof(TransportProto));
        var decrement = generator.DefineLabel();
        var result = new List<CodeInstruction>
        {
            c[0], c[1], new CodeInstruction(OpCodes.Stloc, ring),
            new CodeInstruction(OpCodes.Ldloc, ring), c[2], c[3], c[4], c[5],
            // The non-empty ring's last element is immediately before the
            // next insertion position. Tail zero wraps even when full.
            new CodeInstruction(OpCodes.Ldloc, ring).MoveLabelsFrom(c[6]),
            new CodeInstruction(OpCodes.Ldfld, array), new CodeInstruction(OpCodes.Ldloc, ring),
            new CodeInstruction(OpCodes.Ldfld, tail), new CodeInstruction(OpCodes.Dup),
            new CodeInstruction(OpCodes.Brtrue, decrement), new CodeInstruction(OpCodes.Pop),
            new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Ldlen), new CodeInstruction(OpCodes.Conv_I4),
            new CodeInstruction(OpCodes.Ldc_I4_1).WithLabels(decrement), new CodeInstruction(OpCodes.Sub),
            new CodeInstruction(OpCodes.Ldelema, product), new CodeInstruction(OpCodes.Stloc, slot),
            new CodeInstruction(OpCodes.Ldloc, slot), c[11], c[12], c[13], c[14],
            c[15], c[16], new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, proto),
            c[17], c[18], c[21], c[22],
            // Quantity occupies just the low two bits. Keep signed comparison
            // and the original unchecked add/subtract for the spacing boundary.
            new CodeInstruction(OpCodes.Ldloc, slot), new CodeInstruction(OpCodes.Ldfld, packed),
            new CodeInstruction(OpCodes.Ldc_I4_3), new CodeInstruction(OpCodes.And),
            new CodeInstruction(OpCodes.Ldloc, proto), new CodeInstruction(OpCodes.Ldflda, c[27].operand),
            new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(typeof(Quantity), "Value")),
            new CodeInstruction(OpCodes.Clt), c[29], c[30], c[31]
        };
        return result;
    }

    // On a single output the cursor always advances to zero. The original
    // gate is still called once and observes the advanced cursor. Capture the
    // pile and port before calling it, including for a reentrant receiver.
    private static IEnumerable<CodeInstruction> SingleOutput(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var c = instructions.ToList();
        if (c.Count != 91 || !c[6].Calls(AccessTools.PropertyGetter(typeof(MixedPile), "Quantity")) ||
            c[10].opcode != OpCodes.Stloc_2 || c[19].opcode != OpCodes.Br ||
            c[25].opcode != OpCodes.Rem || c[40].opcode != OpCodes.Brfalse ||
            (c[44].operand as MethodInfo)?.Name != "CouldReceiveFromPortEarlyExit" ||
            c[45].opcode != OpCodes.Brfalse || c[46].labels.Count == 0 ||
            (c[51].operand as MethodInfo)?.Name != "SendAsMuchAs" ||
            Harmony.GetPatchInfo((MethodInfo)c[6].operand)?.Owners.Count > 0 ||
            Harmony.GetPatchInfo(AccessTools.PropertyGetter(typeof(MixedPile), "MemberCount"))?.Owners.Count > 0 ||
            Harmony.GetPatchInfo((MethodInfo)c[17].operand)?.Owners.Count > 0 ||
            Harmony.GetPatchInfo((MethodInfo)c[65].operand)?.Owners.Count > 0)
            throw new NotSupportedException("Unexpected mini-zipper send loop.");

        var slow = generator.DefineLabel();
        var allowed = generator.DefineLabel();
        var fast = new List<CodeInstruction>
        {
            c[24].Clone(), new CodeInstruction(OpCodes.Ldc_I4_1), new CodeInstruction(OpCodes.Bne_Un, slow),
            c[27].Clone(), new CodeInstruction(OpCodes.Ldc_I4_0), c[29].Clone(),
            c[30].Clone(), new CodeInstruction(OpCodes.Ldc_I4_0), c[32].Clone(), c[33].Clone()
        };
        fast.AddRange(c.Skip(34).Take(6).Select(x => x.Clone()));
        fast.Add(new CodeInstruction(OpCodes.Brfalse, allowed));
        fast.AddRange(c.Skip(41).Take(4).Select(x => x.Clone()));
        fast.Add(new CodeInstruction(OpCodes.Brtrue, allowed));
        // No actual transfer occurred. No quantity conversion, subtraction
        // or commit is needed for a veto, even for a mixed pile.
        fast.Add(new CodeInstruction(OpCodes.Ldc_I4_0));
        fast.Add(new CodeInstruction(OpCodes.Ret));
        fast.Add(c[47].Clone().WithLabels(allowed));
        fast.Add(c[6].Clone());
        fast.Add(c[7].Clone());
        fast.Add(new CodeInstruction(OpCodes.Br, c[40].operand));
        fast.Add(c[5].Clone().WithLabels(slow));
        fast.Add(c[6].Clone());
        fast.Add(c[7].Clone());
        c.InsertRange(19, fast);
        c.RemoveRange(5, 3);
        return c;
    }
}
