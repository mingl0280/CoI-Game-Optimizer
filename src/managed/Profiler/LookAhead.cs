using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi.Core.Entities;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;

namespace CoISimProfiler;

// Experimental managed loads, not hardware prefetch instructions. No future
// entity is updated, classified or retained outside the current invocation.
internal static class LookAhead
{
    private const int Distance = 8;

    internal static void Install(Harmony owner)
    {
        var method = AccessTools.DeclaredMethod(typeof(EntitiesManager), "simUpdate");
        if (typeof(EntitiesManager).Module.ModuleVersionId != new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe")
            || typeof(Mafi.Event).Module.ModuleVersionId != new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19")
            || Harmony.GetPatchInfo(method)?.Transpilers.Count > 0)
            throw new NotSupportedException("Unknown or modified entity update loop.");
        owner.Patch(method, transpiler: new HarmonyMethod(typeof(LookAhead), nameof(Rewrite)));
    }

    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var list = AccessTools.Field(typeof(EntitiesManager), "m_entitiesWithSimUpdate").FieldType;
        var cursor = list.GetNestedType("EnumeratorClass", BindingFlags.NonPublic | BindingFlags.Public)!
            .MakeGenericType(list.GetGenericArguments());
        var code = instructions.ToList();
        int from = code.FindLastIndex(i => i.operand is MethodInfo m && m.DeclaringType == list && m.Name == "GetEnumerator");
        if (from < 0 || code[from + 1].opcode != OpCodes.Stloc_S || code[from + 3].opcode != OpCodes.Ldloc_S
            || (code[from + 4].operand as MethodInfo)?.Name != "get_Current" ||
            code[from + 3].labels.Count == 0 || code[from + 3].blocks.Count != 0)
            throw new NotSupportedException("Unexpected ordinary entity loop.");

        // All branches exit with an empty evaluation stack at the original
        // get_Current receiver. Re-read the backing array after every callback.
        var read = new List<CodeInstruction>();
        void Emit(OpCode op, object? arg = null) => read.Add(new CodeInstruction(op, arg));
        FieldInfo Field(Type t, string name) => AccessTools.Field(t, name) ?? throw new MissingFieldException(name);
        void Touch(Type type, string field)
        {
            Emit(OpCodes.Volatile);
            Emit(OpCodes.Ldfld, Field(type, field));
            Emit(OpCodes.Pop);
        }
        var resume = generator.DefineLabel();
        var other = generator.DefineLabel();
        var it = generator.DeclareLocal(cursor);
        var pos = generator.DeclareLocal(typeof(int));
        LocalBuilder StoreChecked(Type type, Label fail)
        {
            var temp = generator.DeclareLocal(type);
            Emit(OpCodes.Stloc, temp);
            Emit(OpCodes.Ldloc, temp);
            Emit(OpCodes.Brfalse, fail);
            return temp;
        }
        void LoadElement(LocalBuilder array, LocalBuilder index)
        {
            Emit(OpCodes.Ldloc, index);
            Emit(OpCodes.Ldloc, array);
            Emit(OpCodes.Ldlen);
            Emit(OpCodes.Conv_I4);
            Emit(OpCodes.Bge_Un, resume);
            Emit(OpCodes.Ldloc, array);
            Emit(OpCodes.Ldloc, index);
        }
        Emit(OpCodes.Ldloc, it);
        Emit(OpCodes.Brfalse, resume);
        Emit(OpCodes.Ldloc, it);
        Emit(OpCodes.Ldfld, Field(cursor, "m_index"));
        Emit(OpCodes.Ldc_I4, Distance);
        Emit(OpCodes.Add);
        Emit(OpCodes.Stloc, pos);
        Emit(OpCodes.Ldloc, pos);
        Emit(OpCodes.Ldloc, it);
        Emit(OpCodes.Ldfld, Field(cursor, "m_maxIndex"));
        Emit(OpCodes.Bge_Un, resume);
        Emit(OpCodes.Ldloc, it);
        Emit(OpCodes.Ldfld, Field(cursor, "m_lyst"));
        var parent = StoreChecked(list, resume);
        Emit(OpCodes.Ldloc, parent);
        var items = Field(list, "m_items");
        Emit(OpCodes.Ldfld, items);
        var entities = StoreChecked(items.FieldType, resume);
        LoadElement(entities, pos);
        Emit(OpCodes.Ldelem_Ref);
        Emit(OpCodes.Isinst, typeof(Entity));
        var entity = StoreChecked(typeof(Entity), resume);
        Emit(OpCodes.Ldloc, entity);
        Touch(typeof(Entity), "<IsEnabled>k__BackingField");

        Emit(OpCodes.Ldloc, entity);
        Emit(OpCodes.Isinst, typeof(Transport));
        var belt = StoreChecked(typeof(Transport), other);
        Emit(OpCodes.Ldloc, belt);
        var products = Field(typeof(Transport), "m_products");
        Emit(OpCodes.Ldfld, products);
        var queue = StoreChecked(products.FieldType, resume);
        Emit(OpCodes.Ldloc, queue);
        Touch(queue.LocalType, "m_count");
        Emit(OpCodes.Ldloc, queue);
        Emit(OpCodes.Ldfld, Field(queue.LocalType, "m_head"));
        Emit(OpCodes.Stloc, pos);
        Emit(OpCodes.Ldloc, queue);
        var data = Field(queue.LocalType, "m_array");
        Emit(OpCodes.Ldfld, data);
        var cargo = StoreChecked(data.FieldType, resume);
        LoadElement(cargo, pos);
        var product = data.FieldType.GetElementType()!;
        Emit(OpCodes.Ldelema, product);
        Touch(product, "TrajectoryIndexRelative");
        Emit(OpCodes.Br, resume);

        read.Add(new CodeInstruction(OpCodes.Ldloc, entity).WithLabels(other));
        Emit(OpCodes.Isinst, typeof(MiniZipper));
        var zipper = StoreChecked(typeof(MiniZipper), resume);
        Emit(OpCodes.Ldloc, zipper);
        var amount = Field(typeof(MiniZipper), "m_quantityInInputBuffer");
        Emit(OpCodes.Ldflda, amount);
        Touch(amount.FieldType, "Value");
        Emit(OpCodes.Ldloc, zipper);
        var input = Field(typeof(MiniZipper), "m_inputBuffer");
        Emit(OpCodes.Ldfld, input);
        var buffer = StoreChecked(input.FieldType, resume);
        Emit(OpCodes.Ldc_I4_0);
        Emit(OpCodes.Stloc, pos);
        LoadElement(buffer, pos);
        var pile = input.FieldType.GetElementType()!;
        Emit(OpCodes.Ldelema, pile);
        Touch(pile, "m_packed");

        read[0].MoveLabelsFrom(code[from + 3]);
        code[from + 3].labels.Add(resume);
        code.InsertRange(from + 3, read);
        code.InsertRange(from + 1, new[] {
            new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Isinst, cursor),
            new CodeInstruction(OpCodes.Stloc, it)
        });
        return code;
    }
}
