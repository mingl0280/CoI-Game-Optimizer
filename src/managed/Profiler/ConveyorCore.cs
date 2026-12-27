using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities;
using Mafi.Core.Factory;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports;
using Mafi.Core.Ports.Io;
using Item = Mafi.Core.Factory.Transports.TransportedProductMutable;
using Ring = Mafi.Collections.Queueue<Mafi.Core.Factory.Transports.TransportedProductMutable>;

namespace CoISimProfiler;

// Direct entry from the ordered entity scheduler. The scheduler retains a
// slot only for the *same* Transport reference. Every mutation stays visible
// to the next entity, and to arbitrary callbacks in the middle of this tick.
internal static class ConveyorCore
{
    // Dense, in dispatch order. Only the queue reference is readonly on
    // Transport. Cache the receiver's interface classification by identity,
    // never the port token, gate result, product, position or backing array.
    internal struct Slot
    {
        internal Ring? Queue;
        internal IEntityWithPorts? Destination;
        internal MiniZipper? Junction;
        internal IEntityWithPortsEarlyExit? Gate;
    }

    private delegate bool Kernel(Transport belt, ref Slot slot);
    private delegate bool Delivery(Transport belt, ref Item product);
    private static Kernel? step;
    private static Delivery deliver = null!;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryTick(Transport belt, ref Slot slot)
    {
        var run = step;
        return run != null && run(belt, ref slot);
    }

    // Bound once to checked private field addresses in Prepare. Keeping this
    // typed source lets both the compiler and tests check every ref update.
    private static ref T Data<T>(Transport b, string field) => throw new InvalidOperationException();
    private static ref T Data<T>(Ring q, string field) => throw new InvalidOperationException();
    private static void Normalize(Transport b) => throw new InvalidOperationException();

    // The scheduler checks the runtime type before entering. Never return
    // false after writing game state, calling a receiver or checking power.
    private static bool Step(Transport b, ref Slot hot)
    {
        if (Data<bool>(b,"m_pendingEndsRefresh") ||
            Data<ExitedTransportProduct?>(b,"m_recentlyExitedProduct").HasValue ||
            !b.IsEnabled)
            return false;

        var q = hot.Queue;
        if (q == null) hot.Queue = q = Data<Ring>(b,"m_products");
        ref bool moving = ref Data<bool>(b,"<IsMoving>k__BackingField");
        ref var stats = ref Data<ProductivityCounter>(b,"m_productivityCounter");
        moving = false;
        if (Data<int>(q,"m_count") <= 0 || b.IsProductsRemovalInProgress) goto idle;

        ref var power = ref Data<Option<IElectricityConsumer>>(b,"m_electricityConsumer");
        ref bool low = ref Data<bool>(b,"m_powerLow");
        if (power.HasValue)
        {
            ref bool canRun = ref Data<bool>(b,"m_canWorkOnLowPower");
            low = !power.Value.CanConsume(canRun);
            if (low && !canRun)
            {
                stats.ReportCategoryD();
                return true;
            }
        }
        if (b.IsTooLongTransportNotificationOn) goto idle;

        ref int origin = ref Data<int>(b,"<ProductsIndexBase>k__BackingField");
        ref int stop = ref Data<int>(b,"m_endStopIndex");
        // Hold the original head by reference across the gate, even when
        // the receiver reconnects or reenters. Read the ring again after it.
        ref Item front = ref q.GetRefFirst();
        if (origin + front.TrajectoryIndexRelative < stop)
        {
            if (++origin >= 32767) Normalize(b);
        }
        else
        {
            ref var output = ref Data<IoPortData>(b,"m_endOutputPortFast");
            var partner = output.ConnectedTo.ValueOrNull;
            if (!ReferenceEquals(partner, hot.Destination))
            {
                hot.Destination = partner;
                hot.Junction = partner as MiniZipper;
                hot.Gate = partner as IEntityWithPortsEarlyExit;
            }
            bool open = partner != null && (hot.Junction != null
                ? HubCore.CanAccept(hot.Junction, output.ConnectedPortToken)
                : hot.Gate == null || hot.Gate.CouldReceiveFromPortEarlyExit(output.ConnectedPortToken));
            ref int cursor = ref Data<int>(b,"m_firstMovableProduct");
            if (open && deliver(b, ref front))
            {
                q.Dequeue();
                ++Data<int>(b,"<ProductsStateVersion>k__BackingField");
                if (Data<int>(q,"m_count") > 0 && origin + q.GetRefFirst().TrajectoryIndexRelative < stop)
                {
                    if (++origin >= 32767) Normalize(b);
                }
                --cursor;
            }
            else
            {
                ref bool packed = ref Data<bool>(b,"m_allProductsAreImmediatelyBehindFirstProduct");
                if (packed) goto idle;
                int result = CloseGap(b, Data<Item[]>(q,"m_array"), Data<int>(q,"m_head"),
                    Data<int>(q,"m_count"), ref cursor, ref packed);
                if (result == 0) goto idle;
                if (result == 2 && ++origin >= 32767) Normalize(b);
            }
        }
        ++Data<int>(b,"<MovedStepsTotal>k__BackingField");
        moving = true;
        if (!low) power.ValueOrNull?.TryConsume(false);
        stats.ReportCategoryA();
        return true;

    idle:
        stats.ReportCategoryB();
        return true;
    }

    // A single physical-ring pass, then a split contiguous update of the
    // shorter side. Return 0 for no movement, 1 for a suffix advance and 2
    // for a compensated prefix (also advance the global origin). A newly
    // marked zero gap must leave the packed flag false for one more tick.
    private static int CloseGap(Transport b, Item[] items, int head, int count,
                                ref int cursor, ref bool packed)
    {
        int first = cursor >= 1 && cursor < count ? cursor : 1;
        int at = head + first;
        if (at >= items.Length) at -= items.Length;
        bool all = true;
        for (int i = first; i < count; ++i)
        {
            ref Item p = ref items[at];
            if ((p.QuantityAndData & 128) == 0)
            {
                int prev = at == 0 ? items.Length - 1 : at - 1;
                int gap = items[prev].TrajectoryIndexRelative - p.TrajectoryIndexRelative
                          - b.Trajectory.TransportProto.ProductSpacingWaypoints;
                if (gap > 0)
                {
                    if (gap == 1)
                    {
                        ++p.TrajectoryIndexRelative;
                        p.QuantityAndData |= 128;
                        ++i;
                    }
                    cursor = i;
                    bool prefix = i < (count >> 1);
                    int start = prefix ? head : head + i;
                    if (start >= items.Length) start -= items.Length;
                    int n = prefix ? i : count - i;
                    int delta = prefix ? -1 : 1;
                    int part = Math.Min(items.Length - start, n);
                    for (int k = start; k < start + part; ++k)
                        items[k].TrajectoryIndexRelative += (short)delta;
                    for (int k = 0; k < n - part; ++k)
                        items[k].TrajectoryIndexRelative += (short)delta;
                    return prefix ? 2 : 1;
                }
                if (gap == 0) p.QuantityAndData |= 128;
                all = false;
            }
            if (++at == items.Length) at = 0;
        }
        packed = all;
        return 0;
    }

    internal static void Prepare()
    {
        step = null;
        var t = typeof(Transport);
        var q = typeof(Ring);
        var update = AccessTools.DeclaredMethod(t, "Mafi.Core.Entities.IEntityWithSimUpdate.SimUpdate");
        var move = AccessTools.DeclaredMethod(t, "tryMoveProducts");
        var send = AccessTools.DeclaredMethod(t, "trySendToOutput");
        if (t.Module.ModuleVersionId != new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") ||
            q.Module.ModuleVersionId != new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19") ||
            update?.GetMethodBody()?.GetILAsByteArray()?.Length != 387 ||
            move?.GetMethodBody()?.GetILAsByteArray()?.Length != 542 ||
            send?.GetMethodBody()?.GetILAsByteArray()?.Length != 298 ||
            !AccessTools.Field(t,"m_products").IsInitOnly || !typeof(MiniZipper).IsSealed)
            throw new NotSupportedException("ConveyorCore requires 0.8.8d b633.");
        var quiet = new[] {
            update, move, send, AccessTools.DeclaredMethod(t,"moveAllProducts"),
            AccessTools.PropertyGetter(typeof(Entity),"IsNotEnabled"),
            AccessTools.PropertyGetter(typeof(Entity),"IsEnabled"),
            AccessTools.PropertyGetter(t,"IsTooLongTransportNotificationOn"),
            AccessTools.PropertyGetter(t,"Trajectory"), AccessTools.PropertyGetter(t,"IsMoving"),
            AccessTools.PropertySetter(t,"IsMoving"), AccessTools.PropertyGetter(t,"ProductsIndexBase"),
            AccessTools.PropertySetter(t,"ProductsIndexBase"), AccessTools.PropertyGetter(t,"ProductsStateVersion"),
            AccessTools.PropertySetter(t,"ProductsStateVersion"), AccessTools.PropertyGetter(t,"MovedStepsTotal"),
            AccessTools.PropertySetter(t,"MovedStepsTotal"), AccessTools.PropertyGetter(q,"IsEmpty"),
            AccessTools.PropertyGetter(q,"IsNotEmpty"), AccessTools.PropertyGetter(q,"Count"),
            AccessTools.PropertyGetter(q,"Item"), AccessTools.PropertyGetter(q,"First"),
            AccessTools.Method(q,"GetRefFirst"), AccessTools.Method(q,"GetRefAt"),
            AccessTools.PropertyGetter(typeof(Item),"IsImmediatelyBehindNextProduct"),
            AccessTools.PropertySetter(typeof(Item),"IsImmediatelyBehindNextProduct"),
            AccessTools.PropertyGetter(typeof(IoPortData),"IsConnected")
        };
        foreach (var method in quiet)
            if (method == null || Harmony.GetPatchInfo(method)?.Owners.Count > 0)
                throw new NotSupportedException("ConveyorCore conflicting or missing method: " + method);

        // Use the installed game's own post-gate delivery, including phantom
        // products, mixed piles, partial replies, animation and other mods'
        // downstream callbacks. Only the gate has already been evaluated.
        var dispatch = PatchProcessor.GetOriginalInstructions(send, out ILGenerator _);
        if (dispatch.Count != 95 || dispatch[18].operand is not MethodInfo gate ||
            gate.Name != "CouldReceiveFromPortEarlyExit" || dispatch[21].opcode != OpCodes.Ret ||
            dispatch[22].opcode != OpCodes.Ldarg_0 || dispatch[23].operand is not FieldInfo manager ||
            manager.Name != "m_productsManager")
            throw new NotSupportedException("Unknown delivery boundary.");
        deliver = Bind<Delivery>(send, dispatch.Skip(22), typeof(Transport), typeof(Item).MakeByRefType());
        var source = AccessTools.DeclaredMethod(typeof(ConveyorCore), nameof(Step));
        step = Bind<Kernel>(source, PatchProcessor.GetOriginalInstructions(source, out ILGenerator _),
                            typeof(Transport), typeof(Slot).MakeByRefType());
    }

    // Map this mod's private-field markers to checked ldflda instructions.
    // The source and the small game delivery tail have no exception regions,
    // switch tables or calli. Reject any changed shape instead of guessing.
    private static T Bind<T>(MethodInfo source, IEnumerable<CodeInstruction> ops, params Type[] args)
        where T : Delegate
    {
        var dm = new DynamicMethod("Conveyor_" + source.Name, typeof(bool), args, typeof(ConveyorCore), true);
        var il = dm.GetILGenerator();
        var body = source.GetMethodBody()!;
        var locals = body.LocalVariables.Select(v => il.DeclareLocal(v.LocalType, v.IsPinned)).ToArray();
        var labels = new Dictionary<Label, Label>();
        Label Map(Label old)
        {
            if (!labels.TryGetValue(old, out var label)) labels.Add(old, label = il.DefineLabel());
            return label;
        }
        var code = ops.ToArray();
        for (int i = 0; i < code.Length; ++i)
        {
            var op = code[i];
            if (op.blocks.Count != 0) throw new NotSupportedException("Unexpected conveyor exception block.");
            foreach (var mark in op.labels) il.MarkLabel(Map(mark));
            if (op.opcode == OpCodes.Ldstr && code[i+1].operand is MethodInfo call &&
                call.DeclaringType == typeof(ConveyorCore) && call.Name == nameof(Data))
            {
                var field = AccessTools.Field(call.GetParameters()[0].ParameterType, (string)op.operand);
                if (field == null || field.IsStatic || field.FieldType.MakeByRefType() != call.ReturnType ||
                    code[i+1].labels.Count != 0)
                    throw new NotSupportedException("Invalid conveyor field: " + op.operand);
                il.Emit(OpCodes.Ldflda, field);
                ++i;
                continue;
            }
            var c = op.opcode;
            switch (op.operand)
            {
                case null: il.Emit(c); break;
                case Label target:
                    if (c.OperandType == OperandType.ShortInlineBrTarget)
                        c = (OpCode)typeof(OpCodes).GetFields().Single(f => f.FieldType == typeof(OpCode)
                            && ((OpCode)f.GetValue(null)!).Name == c.Name!.Substring(0,c.Name.Length-2)).GetValue(null)!;
                    il.Emit(c, Map(target)); break;
                case LocalVariableInfo v: il.Emit(c, locals[v.LocalIndex]); break;
                case MethodInfo m:
                    if (m.DeclaringType == typeof(ConveyorCore) && m.Name == nameof(Normalize))
                        m = AccessTools.DeclaredMethod(typeof(Transport),"normalizeProductIndices");
                    if (m.DeclaringType == typeof(ConveyorCore) && m.Name == nameof(Data))
                        throw new NotSupportedException("Unbound conveyor field.");
                    il.Emit(c, m); break;
                case ConstructorInfo ctor: il.Emit(c, ctor); break;
                case FieldInfo f: il.Emit(c, f); break;
                case Type t: il.Emit(c, t); break;
                case string str: il.Emit(c, str); break;
                case int a: il.Emit(c, a); break;
                case sbyte b: il.Emit(c, b); break;
                case byte x: il.Emit(c, x); break;
                default: throw new NotSupportedException("Unknown conveyor operand: " + op);
            }
        }
        return (T)dm.CreateDelegate(typeof(T));
    }
}
