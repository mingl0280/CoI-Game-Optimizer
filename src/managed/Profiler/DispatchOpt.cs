using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi.Core.Entities;

namespace CoISimProfiler;

// Specialize the ordinary entity loop, leaving the game's timed loop, exception
// boundaries and active-enumerator bookkeeping (including removals) intact.
internal static class DispatchOpt
{
    internal static void Install(Harmony owner)
    {
        var method = AccessTools.DeclaredMethod(typeof(EntitiesManager), "simUpdate");
        if (typeof(EntitiesManager).Module.ModuleVersionId != new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe")
            || typeof(Mafi.Event).Module.ModuleVersionId != new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19")
            || Harmony.GetPatchInfo(method)?.Transpilers.Count > 0)
            throw new NotSupportedException("Unknown entity update loop");
        owner.Patch(method, transpiler: new HarmonyMethod(typeof(DispatchOpt), nameof(Rewrite)));
    }

    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        => CursorLoop(instructions, generator, false);

    internal static IEnumerable<CodeInstruction> CursorLoop(IEnumerable<CodeInstruction> instructions, ILGenerator generator, bool prefetch)
    {
        var list = AccessTools.Field(typeof(EntitiesManager), "m_entitiesWithSimUpdate").FieldType;
        var cursor = list.GetNestedType("EnumeratorClass", BindingFlags.NonPublic | BindingFlags.Public)!
            .MakeGenericType(list.GetGenericArguments());
        var index = AccessTools.Field(cursor, "m_index");
        var limit = AccessTools.Field(cursor, "m_maxIndex");
        var parent = AccessTools.Field(cursor, "m_lyst");
        var items = AccessTools.Field(list, "m_items");
        var it = generator.DeclareLocal(cursor);
        var next = generator.DeclareLocal(typeof(int));
        var code = instructions.ToList();
        int from = code.FindLastIndex(i => i.operand is MethodInfo m && m.DeclaringType == list && m.Name == "GetEnumerator");
        if (from < 0 || code[from+1].opcode != OpCodes.Stloc_S ||
            (code[from+4].operand as MethodInfo)?.Name != "get_Current" ||
            (code[from+4].operand as MethodInfo)?.ReturnType != list.GetGenericArguments()[0])
            throw new NotSupportedException("Unexpected iterator");
        int advance = code.FindIndex(from, i => (i.operand as MethodInfo)?.Name == "MoveNext");
        if (advance < 0 || code[advance-1].opcode != OpCodes.Ldloc_S ||
            code[advance+1].opcode != OpCodes.Brtrue || code[from+3].opcode != OpCodes.Ldloc_S)
            throw new NotSupportedException("Unexpected cursor");
        // Preserve the exact m_index and m_maxIndex semantics of the sealed game cursor.
        code[advance-1].opcode = OpCodes.Ldloc;
        code[advance-1].operand = it;
        code[advance] = new CodeInstruction(OpCodes.Dup);
        code.InsertRange(advance+1, new[] {
            new CodeInstruction(OpCodes.Ldfld,index), new CodeInstruction(OpCodes.Ldc_I4_1),
            new CodeInstruction(OpCodes.Add), new CodeInstruction(OpCodes.Dup),
            new CodeInstruction(OpCodes.Stloc,next), new CodeInstruction(OpCodes.Stfld,index),
            new CodeInstruction(OpCodes.Ldloc,next), new CodeInstruction(OpCodes.Ldloc,it),
            new CodeInstruction(OpCodes.Ldfld,limit), new CodeInstruction(OpCodes.Clt)
        });
        code[from+3].opcode = OpCodes.Ldloc;
        code[from+3].operand = it;
        code[from+4] = new CodeInstruction(OpCodes.Ldfld,parent);
        code.InsertRange(from+5, new[] {
            new CodeInstruction(OpCodes.Ldfld,items), new CodeInstruction(OpCodes.Ldloc,it),
            new CodeInstruction(OpCodes.Ldfld,index), new CodeInstruction(OpCodes.Ldelem_Ref)
        });
        if (prefetch)
        {
            // The cursor and array are re-read on every iteration, including after
            // removals or resizing from an entity callback. Never retain game data.
            var after = generator.DefineLabel();
            var pos = generator.DeclareLocal(typeof(int));
            var array = generator.DeclareLocal(items.FieldType);
            var body = new List<CodeInstruction> {
                new CodeInstruction(OpCodes.Ldloc,it).MoveLabelsFrom(code[from+3]),
                new CodeInstruction(OpCodes.Ldfld,parent), new CodeInstruction(OpCodes.Ldfld,items),
                new CodeInstruction(OpCodes.Stloc,array), new CodeInstruction(OpCodes.Ldloc,next),
                new CodeInstruction(OpCodes.Ldc_I4_4), new CodeInstruction(OpCodes.Add),
                new CodeInstruction(OpCodes.Stloc,pos), new CodeInstruction(OpCodes.Ldloc,pos),
                new CodeInstruction(OpCodes.Ldloc,it), new CodeInstruction(OpCodes.Ldfld,limit),
                new CodeInstruction(OpCodes.Bge_Un,after),
                new CodeInstruction(OpCodes.Ldloc,pos), new CodeInstruction(OpCodes.Ldloc,array),
                new CodeInstruction(OpCodes.Ldlen), new CodeInstruction(OpCodes.Conv_I4),
                new CodeInstruction(OpCodes.Bge_Un,after),
                new CodeInstruction(OpCodes.Ldloc,array), new CodeInstruction(OpCodes.Ldloc,pos),
                new CodeInstruction(OpCodes.Ldelem_Ref)
            };
            body.AddRange(FlowPrefetch.Touch(generator,after));
            code[from+3].labels.Add(after);
            code.InsertRange(from+3,body);
        }
        code.InsertRange(from+1, new[] {
            new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Castclass,cursor),
            new CodeInstruction(OpCodes.Stloc,it)
        });
        return code;
    }
}

// Managed lookahead on the simulation thread only. Read a small number of
// future fields to bring cache lines closer. Earlier entities may invalidate
// every one of these values, so they must never enter a simulation decision.
internal static class FlowPrefetch
{
    // Observable private store prevents the JIT from discarding pure loads.
    internal static int Hint = 0;

    internal static void Install(Harmony owner)
    {
        var m=AccessTools.DeclaredMethod(typeof(EntitiesManager),"simUpdate");
        if (m.Module.ModuleVersionId!=new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") ||
            typeof(Mafi.Event).Module.ModuleVersionId!=new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19") ||
            m.GetMethodBody()?.GetILAsByteArray().Length!=773 || Harmony.GetPatchInfo(m)?.Transpilers.Count>0)
            throw new NotSupportedException("Unknown entity loop for lookahead.");
        owner.Patch(m,transpiler:new HarmonyMethod(typeof(FlowPrefetch),nameof(Rewrite)));
    }

    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
        => DispatchOpt.CursorLoop(instructions,generator,true);

    internal static IEnumerable<CodeInstruction> Touch(ILGenerator il,Label end)
    {
        var t=typeof(Mafi.Core.Factory.Transports.Transport);
        var z=typeof(Mafi.Core.Factory.Zippers.MiniZipper);
        var m=typeof(Mafi.Core.Factory.Machines.Machine);
        var q=AccessTools.Field(t,"m_products").FieldType;
        var entry=il.DeclareLocal(typeof(IEntityWithSimUpdate));
        var belt=il.DeclareLocal(t);
        var queue=il.DeclareLocal(q);
        var port=il.DeclareLocal(z);
        var machine=il.DeclareLocal(m);
        var isPort=il.DefineLabel();
        var isMachine=il.DefineLabel();
        var consume=il.DefineLabel();
        return new [] {
            new CodeInstruction(OpCodes.Stloc,entry),
            new CodeInstruction(OpCodes.Ldloc,entry),new CodeInstruction(OpCodes.Isinst,t),
            new CodeInstruction(OpCodes.Stloc,belt),new CodeInstruction(OpCodes.Ldloc,belt),
            new CodeInstruction(OpCodes.Brfalse,isPort),
            new CodeInstruction(OpCodes.Ldloc,belt),CodeInstruction.LoadField(t,"m_products"),
            new CodeInstruction(OpCodes.Stloc,queue),new CodeInstruction(OpCodes.Ldloc,queue),
            new CodeInstruction(OpCodes.Brfalse,end),
            new CodeInstruction(OpCodes.Ldloc,queue),CodeInstruction.LoadField(q,"m_count"),
            new CodeInstruction(OpCodes.Ldloc,belt),CodeInstruction.LoadField(t,"<ProductsIndexBase>k__BackingField"),
            new CodeInstruction(OpCodes.Xor),new CodeInstruction(OpCodes.Br,consume),
            new CodeInstruction(OpCodes.Ldloc,entry).WithLabels(isPort),new CodeInstruction(OpCodes.Isinst,z),
            new CodeInstruction(OpCodes.Stloc,port),new CodeInstruction(OpCodes.Ldloc,port),
            new CodeInstruction(OpCodes.Brfalse,isMachine),
            new CodeInstruction(OpCodes.Ldloc,port),CodeInstruction.LoadField(z,"m_lastUsedOutputPortIndex"),
            new CodeInstruction(OpCodes.Ldloc,port),CodeInstruction.LoadField(z,"m_lastUsedInputPortIndex"),
            new CodeInstruction(OpCodes.Xor),new CodeInstruction(OpCodes.Br,consume),
            new CodeInstruction(OpCodes.Ldloc,entry).WithLabels(isMachine),new CodeInstruction(OpCodes.Isinst,m),
            new CodeInstruction(OpCodes.Stloc,machine),new CodeInstruction(OpCodes.Ldloc,machine),
            new CodeInstruction(OpCodes.Brfalse,end),
            new CodeInstruction(OpCodes.Ldloc,machine),CodeInstruction.LoadField(m,"m_assignedRecipesCount"),
            new CodeInstruction(OpCodes.Stsfld,AccessTools.Field(typeof(FlowPrefetch),nameof(Hint))).WithLabels(consume)
        };
    }
}
