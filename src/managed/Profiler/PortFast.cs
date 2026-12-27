using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports.Io;
using Ports = Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.Core.Ports.Io.IoPortData>;

namespace CoISimProfiler;

// Exact assembly pairs only. No cross-call state, receiver bypass or preflight.
internal static class PortFast
{
    private const string Gate="Mafi.Core.Ports.IEntityWithPortsEarlyExit.CouldReceiveFromPortEarlyExit";
    private static readonly FieldInfo Packed=AccessTools.Field(typeof(MixedPile),"m_packed");
    private static readonly FieldInfo Items=AccessTools.Field(typeof(Ports),"m_items");
    private static readonly FieldInfo Value=AccessTools.Field(typeof(Quantity),"Value");
    internal static void Reset() { }

    internal static void Install(Harmony h)
    {
        var methods=new[] {
            AccessTools.DeclaredMethod(typeof(MiniZipper),"SimUpdate"),
            AccessTools.DeclaredMethod(typeof(MiniZipper),"trySendFromSlot"),
            AccessTools.DeclaredMethod(typeof(MiniZipper),Gate),
            AccessTools.DeclaredMethod(typeof(Transport),Gate)
        };
        int[] lengths={268,257,136,89};
        string[] patches={nameof(Update),nameof(Send),nameof(JunctionGate),nameof(BeltGate)};
        Guid core=typeof(MiniZipper).Module.ModuleVersionId, common=typeof(Ports).Module.ModuleVersionId;
        bool classic=core==new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") &&
                     common==new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19");
        bool revised=core==new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") &&
                     common==new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b");
        if (!(classic || revised) ||
            Packed?.FieldType!=typeof(uint) || Items?.FieldType!=typeof(IoPortData[]) || Value?.FieldType!=typeof(int))
            throw new NotSupportedException("Unexpected port layout.");
        for(int i=0;i<methods.Length;++i)
            if (methods[i]?.GetMethodBody()?.GetILAsByteArray()?.Length!=lengths[i] ||
                Harmony.GetPatchInfo(methods[i])?.Transpilers.Count>0)
                throw new NotSupportedException("Unknown or modified port method "+patches[i]);
        foreach(var m in new[]{ AccessTools.PropertyGetter(typeof(MixedPile),"Quantity"),
            AccessTools.PropertyGetter(typeof(MixedPile),"MemberCount"), AccessTools.PropertyGetter(typeof(MixedPile),"IsEmpty"),
            AccessTools.DeclaredMethod(typeof(Ports),"get_Item",new[]{typeof(int)}),
            AccessTools.Method(typeof(Quantity),"op_Subtraction",new[]{typeof(Quantity),typeof(Quantity)}),
            AccessTools.Method(typeof(SimStep),"op_Equality",new[]{typeof(SimStep),typeof(SimStep)}) })
            if (m==null || Harmony.GetPatchInfo(m)?.Owners.Count>0)
                throw new NotSupportedException("Modified port helper.");
        int index=0;
        try
        {
            for(;index<methods.Length;index++)
                h.Patch(methods[index],transpiler:new HarmonyMethod(typeof(PortFast),patches[index]));
        }
        catch
        {
            for(;index>=0;index--)
                h.Unpatch(methods[index],AccessTools.DeclaredMethod(typeof(PortFast),patches[index]));
            throw;
        }
    }

    // Input index is previous + iteration, output index is live cursor + 1.
    // For [0,2*n) at most one subtraction is required. Retain signed rem
    // for stale cursors, negative values and overflow. Both loops require n>0.
    private static void Wrap(List<CodeInstruction> c,int rem,ILGenerator il)
    {
        var length=c[rem-1];
        var done=il.DefineLabel();
        c[rem+1].labels.Add(done);
        c.InsertRange(rem-1,new[] {
            new CodeInstruction(OpCodes.Dup),length.Clone(),new CodeInstruction(OpCodes.Blt_Un,done),
            length.Clone(),new CodeInstruction(OpCodes.Sub),
            new CodeInstruction(OpCodes.Dup),length.Clone(),new CodeInstruction(OpCodes.Blt_Un,done),
            length.Clone(),new CodeInstruction(OpCodes.Add)
        });
    }

    private static IEnumerable<CodeInstruction> Update(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if (c.Count!=97 || c[31].opcode!=OpCodes.Rem || c[36].opcode!=OpCodes.Call ||
            c[43].opcode!=OpCodes.Call || c[45].opcode!=OpCodes.Brfalse)
            throw new NotSupportedException("Unexpected MiniZipper update loop.");
        // Either a nonzero member count (bits 24..25) or a nonzero plain
        // quantity suffices. The high six bits alone are not a quantity.
        c[43]=new CodeInstruction(OpCodes.Ldfld,Packed);
        c[44]=new CodeInstruction(OpCodes.Ldc_I4,0x03ffffff);
        c.Insert(45,new CodeInstruction(OpCodes.And));
        // Read the byte directly without copying an entire IoPortData.
        c[36]=new CodeInstruction(OpCodes.Ldelema,typeof(IoPortData));
        c.Insert(35,new CodeInstruction(OpCodes.Ldfld,Items));
        Wrap(c,31,generator);
        return c;
    }

    private static IEnumerable<CodeInstruction> Send(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if (c.Count!=91 || c[25].opcode!=OpCodes.Rem || c[32].opcode!=OpCodes.Call ||
            c[62].opcode!=OpCodes.Ldloc_1 || c[69].opcode!=OpCodes.Brfalse ||
            c[70].opcode!=OpCodes.Ldc_I4_0 || c[71].opcode!=OpCodes.Ret)
            throw new NotSupportedException("Unexpected MiniZipper send loop.");
        // Preserve the original value snapshot across arbitrary receiver
        // callbacks. Never compare with the live slot after a reentrant send.
        // Unchanged packed data necessarily has unchanged quantity. On a
        // change the original mixed/partial subtraction and commit still run.
        var before=generator.DeclareLocal(typeof(uint));
        var unchanged=generator.DefineLabel();
        c[70].labels.Add(unchanged);
        var end=new List<CodeInstruction> {
            c[63].Clone().MoveLabelsFrom(c[62]), new CodeInstruction(OpCodes.Ldfld,Packed),
            new CodeInstruction(OpCodes.Ldloc,before), new CodeInstruction(OpCodes.Beq,unchanged)
        };
        // Decode the initial quantity only if something changed.
        var members=generator.DefineLabel();
        end.AddRange(new[] {
            new CodeInstruction(OpCodes.Ldloc,before),new CodeInstruction(OpCodes.Ldc_I4_S,(sbyte)24),
            new CodeInstruction(OpCodes.Shr_Un),new CodeInstruction(OpCodes.Ldc_I4_3),new CodeInstruction(OpCodes.And),
            new CodeInstruction(OpCodes.Dup),new CodeInstruction(OpCodes.Brtrue,members),new CodeInstruction(OpCodes.Pop),
            new CodeInstruction(OpCodes.Ldloc,before),new CodeInstruction(OpCodes.Ldc_I4,0x00ffffff),
            new CodeInstruction(OpCodes.And),
            new CodeInstruction(OpCodes.Newobj,AccessTools.Constructor(typeof(Quantity),new[]{typeof(int)})).WithLabels(members)
        });
        c.RemoveAt(62);
        c.InsertRange(62,end);
        // Keep a by-value port snapshot before any gate or transfer.
        c[32]=new CodeInstruction(OpCodes.Ldelem,typeof(IoPortData));
        c.Insert(31,new CodeInstruction(OpCodes.Ldfld,Items));
        Wrap(c,25,generator);
        c[6]=new CodeInstruction(OpCodes.Ldfld,Packed);
        c[7]=new CodeInstruction(OpCodes.Stloc,before);
        return c;
    }

    private static IEnumerable<CodeInstruction> JunctionGate(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        if(c.Count!=48 || c[10].opcode!=OpCodes.Brfalse || c[30].opcode!=OpCodes.Brtrue)
            throw new NotSupportedException("Unexpected MiniZipper receiver.");
        // Keep CurrentStep and CanStackMore at their original call sites.
        // IsEmpty uses the entire packed word, unlike the input quantity test.
        c[9]=new CodeInstruction(OpCodes.Ldfld,Packed);
        c[10].opcode=OpCodes.Brtrue;
        c[29]=new CodeInstruction(OpCodes.Ldfld,Packed);
        c[30].opcode=OpCodes.Brfalse;
        var ticks=AccessTools.Field(typeof(SimStep),"Value");
        c[36].opcode=OpCodes.Ldflda;
        c[20].opcode=OpCodes.Ldelema;
        foreach(int at in new[]{37,21})
        {
            var branch=c[at+2].operand;
            c.RemoveRange(at,3);
            c.InsertRange(at,new[]{
                new CodeInstruction(OpCodes.Ldfld,ticks), new CodeInstruction(OpCodes.Ldloca_S,(byte)2),
                new CodeInstruction(OpCodes.Ldfld,ticks),new CodeInstruction(OpCodes.Bne_Un,branch)
            });
        }
        return c;
    }

    private static IEnumerable<CodeInstruction> BeltGate(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if (c.Count!=32 || c[22].opcode!=OpCodes.Bge || c[30].opcode!=OpCodes.Ldc_I4_1 ||
            c.Any(op=>op.operand is MethodInfo m && Harmony.GetPatchInfo(m)?.Owners.Count>0))
            throw new NotSupportedException("Unexpected or modified transport receiver.");
        var queue=AccessTools.Field(typeof(Transport),"m_products").FieldType;
        var product=queue.GetGenericArguments().Single();
        var ring=generator.DeclareLocal(queue);
        var slot=generator.DeclareLocal(product.MakeByRefType());
        var proto=generator.DeclareLocal(typeof(TransportProto));
        var decrement=generator.DefineLabel();
        // A full ring can have tail==0. Read the slot immediately preceding
        // the live insertion index, never a remembered tail or item count.
        // Preserve unchecked add/subtract order and signed spacing test.
        return new[] {
            c[0],c[1],new CodeInstruction(OpCodes.Dup),new CodeInstruction(OpCodes.Stloc,ring),
            new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(queue,"m_count")),
            new CodeInstruction(OpCodes.Ldc_I4_0),new CodeInstruction(OpCodes.Ble,c[22].operand),
            new CodeInstruction(OpCodes.Ldloc,ring),new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(queue,"m_array")),
            new CodeInstruction(OpCodes.Ldloc,ring),new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(queue,"m_tail")),
            new CodeInstruction(OpCodes.Dup),new CodeInstruction(OpCodes.Brtrue,decrement),new CodeInstruction(OpCodes.Pop),
            new CodeInstruction(OpCodes.Dup),new CodeInstruction(OpCodes.Ldlen),new CodeInstruction(OpCodes.Conv_I4),
            new CodeInstruction(OpCodes.Ldc_I4_1).WithLabels(decrement),new CodeInstruction(OpCodes.Sub),
            new CodeInstruction(OpCodes.Ldelema,product),new CodeInstruction(OpCodes.Stloc,slot),
            new CodeInstruction(OpCodes.Ldloc,slot),c[11],c[12],c[13],c[14],
            c[15],c[16],new CodeInstruction(OpCodes.Dup),new CodeInstruction(OpCodes.Stloc,proto),c[17],c[18],c[21],c[22],
            new CodeInstruction(OpCodes.Ldloc,slot),new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(product,"QuantityAndData")),
            new CodeInstruction(OpCodes.Ldc_I4_3),new CodeInstruction(OpCodes.And),
            new CodeInstruction(OpCodes.Ldloc,proto),new CodeInstruction(OpCodes.Ldflda,c[27].operand),
            new CodeInstruction(OpCodes.Ldfld,Value),new CodeInstruction(OpCodes.Clt),c[29],c[30],c[31]
        };
    }
}
