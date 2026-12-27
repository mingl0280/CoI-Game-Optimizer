using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;

namespace CoISimProfiler;

// Same simulation thread, live state and call order. No speculative gate
// results or copied transport state survive the current operation.
internal static class BeltFast
{
    private static readonly Type Belt = typeof(Transport);
    private static readonly Type Ring = AccessTools.Field(Belt,"m_products").FieldType;
    private static readonly Type Item = Ring.GetGenericArguments().Single();
    private const string TickName = "Mafi.Core.Entities.IEntityWithSimUpdate.SimUpdate";
    private const string GateName = "Mafi.Core.Ports.IEntityWithPortsEarlyExit.CouldReceiveFromPortEarlyExit";

    internal static void Reset() { } // The caller removes this arm's Harmony patches.

    private static void Check(bool ok)
    {
        if(!ok) throw new NotSupportedException("BeltFast requires one of the audited transport builds.");
    }
    private static void Clean(MethodInfo method) => Check(method != null && !(Harmony.GetPatchInfo(method)?.Owners.Count>0));

    internal static void Install(Harmony h)
    {
        Guid core=Belt.Module.ModuleVersionId, common=Ring.Module.ModuleVersionId;
        bool classic=core==new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") &&
                     common==new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19");
        bool revised=core==new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") &&
                     common==new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b");
        Check((classic || revised) && typeof(MiniZipper).IsSealed && !Ring.IsValueType && Item.IsValueType);
        var jobs = new[] {
            (Target:AccessTools.DeclaredMethod(Belt,"trySendToOutput"), Length:298, Patch:nameof(Send)),
            (Target:AccessTools.DeclaredMethod(Belt,"tryMoveProducts"), Length:542, Patch:nameof(Move)),
            // The additional pause branch in the revised tick must remain
            // intact, including its call to ReportNoCategory.
            (Target:AccessTools.DeclaredMethod(Belt,TickName), Length:revised?399:387, Patch:nameof(Tick))
        };
        foreach(var job in jobs)
        {
            Clean(job.Target);
            Check(job.Target.GetMethodBody()?.GetILAsByteArray()?.Length == job.Length);
        }
        try
        {
            foreach(var job in jobs)
                h.Patch(job.Target,transpiler:new HarmonyMethod(typeof(BeltFast),job.Patch));
        }
        catch
        {
            foreach(var job in jobs)
                h.Unpatch(job.Target,HarmonyPatchType.Transpiler,h.Id);
            throw;
        }
    }

    private static CodeInstruction Read(Type t,string name) => CodeInstruction.LoadField(t,name);

    // IoPortData.IsConnected tests ConnectedTo.Value != null. Load that
    // reference once. The sealed zipper implements the exact same interface
    // slot for all instances. Always invoke the real method, including its
    // Harmony patches. Unknown targets retain the original interface dispatch.
    private static IEnumerable<CodeInstruction> Send(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var code=instructions.ToList();
        var port=AccessTools.Field(Belt,"m_endOutputPortFast");
        var connected=AccessTools.Field(port.FieldType,"ConnectedTo");
        var value=AccessTools.Field(connected.FieldType,"Value");
        var token=AccessTools.Field(port.FieldType,"ConnectedPortToken");
        var gate=(MethodInfo)code.Single(i=>i.operand is MethodInfo m && m.Name=="CouldReceiveFromPortEarlyExit").operand;
        var concrete=AccessTools.DeclaredMethod(typeof(MiniZipper),GateName);
        var iface=gate.DeclaringType!;
        var map=typeof(MiniZipper).GetInterfaceMap(iface);
        Check(!value.FieldType.IsValueType && map.TargetMethods[Array.IndexOf(map.InterfaceMethods,gate)]==concrete);
        var cut=code.FindIndex(i=>i.operand is FieldInfo f && f.Name=="m_productsManager")-1;
        Check(cut>0 && code[cut].opcode==OpCodes.Ldarg_0 && code[cut-1].opcode==OpCodes.Ret &&
              code.Take(cut).All(i=>i.blocks.Count==0));
        foreach(var op in code.Take(cut))
            if(op.operand is MethodInfo m && m!=gate) Clean(m);
        var peer=generator.DeclareLocal(value.FieldType);
        var zipper=generator.DeclareLocal(typeof(MiniZipper));
        var fallback=generator.DefineLabel();
        var reject=generator.DefineLabel();
        var proceed=generator.DefineLabel();
        code[cut].labels.Add(proceed);
        yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[0]);
        yield return new CodeInstruction(OpCodes.Ldflda,port);
        yield return new CodeInstruction(OpCodes.Ldflda,connected);
        yield return new CodeInstruction(OpCodes.Ldfld,value);
        yield return new CodeInstruction(OpCodes.Stloc,peer);
        yield return new CodeInstruction(OpCodes.Ldloc,peer);
        yield return new CodeInstruction(OpCodes.Brfalse,reject);
        yield return new CodeInstruction(OpCodes.Ldloc,peer);
        yield return new CodeInstruction(OpCodes.Isinst,typeof(MiniZipper));
        yield return new CodeInstruction(OpCodes.Stloc,zipper);
        yield return new CodeInstruction(OpCodes.Ldloc,zipper);
        yield return new CodeInstruction(OpCodes.Brfalse,fallback);
        yield return new CodeInstruction(OpCodes.Ldloc,zipper);
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Ldflda,port);
        yield return new CodeInstruction(OpCodes.Ldfld,token);
        yield return new CodeInstruction(OpCodes.Call,concrete);
        yield return new CodeInstruction(OpCodes.Brtrue,proceed);
        yield return new CodeInstruction(OpCodes.Br,reject);
        yield return new CodeInstruction(OpCodes.Ldloc,peer).WithLabels(fallback);
        yield return new CodeInstruction(OpCodes.Isinst,iface);
        yield return new CodeInstruction(OpCodes.Stloc_0);
        yield return new CodeInstruction(OpCodes.Ldloc_0);
        yield return new CodeInstruction(OpCodes.Brfalse,proceed);
        yield return new CodeInstruction(OpCodes.Ldloc_0);
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Ldflda,port);
        yield return new CodeInstruction(OpCodes.Ldfld,token);
        yield return new CodeInstruction(OpCodes.Callvirt,gate);
        yield return new CodeInstruction(OpCodes.Brtrue,proceed);
        yield return new CodeInstruction(OpCodes.Ldc_I4_0).WithLabels(reject);
        yield return new CodeInstruction(OpCodes.Ret);
        foreach(var op in code.Skip(cut)) yield return op;
    }

    private static IEnumerable<CodeInstruction> Tick(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var code=instructions.ToList();
        var empty=AccessTools.PropertyGetter(Ring,"IsEmpty");
        var removing=AccessTools.PropertyGetter(Belt,"IsProductsRemovalInProgress");
        var entity=typeof(Mafi.Core.Entities.Entity);
        var disabled=AccessTools.PropertyGetter(entity,"IsNotEnabled");
        var clearing=AccessTools.Field(Belt,"m_clearingBuffers");
        var power=AccessTools.Field(Belt,"m_electricityConsumer").FieldType;
        var enabled=AccessTools.Field(Belt,"<IsEnabled>k__BackingField");
        Clean(empty); Clean(removing); Clean(disabled);
        Clean(AccessTools.PropertyGetter(entity,"IsEnabled"));
        Clean(AccessTools.PropertyGetter(clearing.FieldType,"HasValue"));
        Clean(AccessTools.PropertyGetter(power,"HasValue"));
        Clean(AccessTools.PropertyGetter(power,"ValueOrNull"));
        int sites=0;
        for(int k=0;k<code.Count;++k)
        {
            var op=code[k];
            if(op.Calls(disabled))
            {
                Check(code[k+1].opcode==OpCodes.Brfalse);
                code[k+1].opcode=OpCodes.Brtrue;
                yield return new CodeInstruction(OpCodes.Ldfld,enabled).MoveLabelsFrom(op);
                ++sites;
            }
            else if(op.Calls(empty))
            {
                Check(code[k+1].opcode==OpCodes.Brtrue);
                code[k+1].opcode=OpCodes.Ble;
                yield return Read(Ring,"m_count").MoveLabelsFrom(op);
                yield return new CodeInstruction(OpCodes.Ldc_I4_0);
                ++sites;
            }
            else if(op.Calls(removing))
            {
                // Most belts have no clearing buffers. Preserve the original
                // property on the infrequent non-null list path.
                var none=generator.DefineLabel();
                var done=generator.DefineLabel();
                yield return new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(op);
                yield return new CodeInstruction(OpCodes.Ldflda,clearing);
                yield return Read(clearing.FieldType,"Value");
                yield return new CodeInstruction(OpCodes.Brfalse,none);
                yield return op;
                yield return new CodeInstruction(OpCodes.Br,done);
                yield return new CodeInstruction(OpCodes.Pop).WithLabels(none);
                yield return new CodeInstruction(OpCodes.Ldc_I4_0);
                yield return new CodeInstruction(OpCodes.Nop).WithLabels(done);
                ++sites;
            }
            else if(op.operand is MethodInfo p && p.DeclaringType==power &&
                    (p.Name=="get_HasValue" || p.Name=="get_ValueOrNull"))
            {
                if(p.Name=="get_HasValue") Check(code[k+1].opcode==OpCodes.Brfalse);
                yield return Read(power,"Value").MoveLabelsFrom(op);
                ++sites;
            }
            else yield return op;
        }
        if(sites!=5) throw new NotSupportedException("Unexpected belt update sites: "+sites);
    }

    private static IEnumerable<CodeInstruction> Move(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var first=AccessTools.DeclaredMethod(Ring,"GetRefFirst");
        var get=AccessTools.PropertyGetter(Ring,"Item");
        var at=AccessTools.DeclaredMethod(Ring,"GetRefAt");
        var array=AccessTools.Field(Ring,"m_array");
        var head=AccessTools.Field(Ring,"m_head");
        var count=AccessTools.Field(Ring,"m_count");
        Clean(first); Clean(get); Clean(at);
        Check(array.FieldType==Item.MakeArrayType() && at.ReturnType==Item.MakeByRefType());
        var offset=generator.DeclareLocal(typeof(int));
        var code=instructions.ToList();
        int sites=0;
        for(int k=0;k<code.Count;++k)
        {
            var op=code[k];
            if(op.Calls(first))
            {
                // Keep the original assertion path even for direct callers
                // invoking tryMoveProducts on an invalid empty queue.
                var slow=generator.DefineLabel();
                var done=generator.DefineLabel();
                yield return new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(op);
                yield return new CodeInstruction(OpCodes.Ldfld,count);
                yield return new CodeInstruction(OpCodes.Ldc_I4_0);
                yield return new CodeInstruction(OpCodes.Ble,slow);
                yield return new CodeInstruction(OpCodes.Ldfld,array);
                yield return new CodeInstruction(OpCodes.Ldloc_0);
                yield return new CodeInstruction(OpCodes.Ldfld,head);
                yield return new CodeInstruction(OpCodes.Ldelema,Item);
                yield return new CodeInstruction(OpCodes.Br,done);
                yield return op.WithLabels(slow);
                yield return new CodeInstruction(OpCodes.Nop).WithLabels(done);
                ++sites;
            }
            else if(op.Calls(get) || op.Calls(at))
            {
                // The original loop bounds guard logical i and i-1. No
                // callbacks or ring mutations occur inside these loops.
                // As head and i are each below capacity, wrap at most once.
                var fits=generator.DefineLabel();
                yield return new CodeInstruction(OpCodes.Stloc,offset).MoveLabelsFrom(op);
                yield return new CodeInstruction(OpCodes.Ldfld,array);
                yield return new CodeInstruction(OpCodes.Ldloc_0);
                yield return new CodeInstruction(OpCodes.Ldfld,head);
                yield return new CodeInstruction(OpCodes.Ldloc,offset);
                yield return new CodeInstruction(OpCodes.Add);
                yield return new CodeInstruction(OpCodes.Stloc,offset);
                yield return new CodeInstruction(OpCodes.Ldloc,offset);
                yield return new CodeInstruction(OpCodes.Ldloc_0);
                yield return new CodeInstruction(OpCodes.Ldfld,array);
                yield return new CodeInstruction(OpCodes.Ldlen);
                yield return new CodeInstruction(OpCodes.Conv_I4);
                yield return new CodeInstruction(OpCodes.Blt,fits);
                yield return new CodeInstruction(OpCodes.Dup);
                yield return new CodeInstruction(OpCodes.Ldlen);
                yield return new CodeInstruction(OpCodes.Conv_I4);
                yield return new CodeInstruction(OpCodes.Neg);
                yield return new CodeInstruction(OpCodes.Ldloc,offset);
                yield return new CodeInstruction(OpCodes.Add);
                yield return new CodeInstruction(OpCodes.Stloc,offset);
                yield return new CodeInstruction(OpCodes.Ldloc,offset).WithLabels(fits);
                yield return new CodeInstruction(op.Calls(get)?OpCodes.Ldelem:OpCodes.Ldelema,Item);
                ++sites;
            }
            else yield return op;
        }
        Check(sites==8);
    }
}
