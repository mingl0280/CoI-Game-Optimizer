using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Entities;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Products;
using Mafi.Core.Prototypes;
using Input = Mafi.Core.Factory.Machines.Machine.MachineInputBuffer;

namespace CoISimProfiler;

// A read-only short circuit at the receiving end. The return value of
// ReceiveAsMuchAsFromPort is the unaccepted remainder. Never retain a result,
// product mapping or buffer reference between offers, even in the same step.
internal static class UnifiedMachineInput
{
    private static readonly AccessTools.FieldRef<Input,bool> Registered =
        AccessTools.FieldRefAccess<Input,bool>("m_isRegisteredToLogistics");
    private static long calls,full,unused,absent,registered;
    internal static bool Enabled;

    internal static void Reset()
    {
        Enabled=false;
        calls=full=unused=absent=registered=0;
    }

    internal static string Report()
    {
        long refused=full+unused+absent;
        return $"input_calls={calls} input_reject={refused} input_full={full} input_unused={unused} input_absent={absent} input_auto={registered} input_fallback={calls-refused}";
    }

    internal static void Install(Harmony h)
    {
        var receive=Validate();
        h.Patch(receive,prefix:new HarmonyMethod(typeof(UnifiedMachineInput),nameof(Receive)));
    }

    internal static MethodInfo Validate()
    {
        var type=typeof(Machine);
        var module=type.Module;
        var receive=AccessTools.DeclaredMethod(type,"Mafi.Core.Ports.IEntityWithPorts.ReceiveAsMuchAsFromPort");
        bool b640=module.ModuleVersionId==new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b");
        if (!b640 && module.ModuleVersionId!=new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") ||
            typeof(LystStruct<Input>).Module.ModuleVersionId!=new Guid(b640?"a4be5082-9eed-4128-bbc6-9c972a78470b":"2c132948-f4e2-4192-b4d6-d42c4bb52b19") ||
            receive?.MetadataToken!=(b640?0x060088eb:0x06007ecc) || receive.GetMethodBody()?.GetILAsByteArray()?.Length!=164)
            throw new NotSupportedException("Unsupported machine input");

        // A hook on an otherwise inert path could observe even a zero store.
        // Check the pinned entry, original lookup, equality, validation,
        // unregister, capacity and store methods and their direct calls.
        void Clean(MethodBase method)
        {
            if (Harmony.GetPatchInfo(method)?.Owners.Count>0)
                throw new NotSupportedException("Modified machine input dependency "+method);
        }
        foreach (int token in b640?new[]{0x060088eb,0x060088ea,0x06006498,0x06008927,0x0600892b,
            0x06006191,0x06006192,0x0600618f,0x060061a5,0x06009365,0x06001b94,0x06001d5e,
            0x06009367,0x06009364,0x06009353}:
            new[]{0x06007ecc,0x06007ecb,0x06005bed,0x06007f06,0x06007f0a,
            0x060058f0,0x060058f1,0x060058ee,0x06005904,0x06008900,0x06001b4e,
            0x06001d18,0x06008902,0x060088ff,0x060088ee})
        {
            var method=module.ResolveMethod(token)!;
            Clean(method);
            foreach(var callee in PatchProcessor.GetOriginalInstructions(method)
                .Select(c=>c.operand).OfType<MethodBase>())
            {
                // Invalid, duplicate and mixed products are always sent to
                // stock. Logging in those branches remains fully observable.
                if(callee.DeclaringType==typeof(Log)) continue;
                Clean(callee);
            }
        }
        Clean(AccessTools.PropertyGetter(typeof(LystStruct<Input>),"Count"));
        Clean(AccessTools.DeclaredMethod(typeof(LystStruct<Input>),"GetBackingArray"));
        Clean(AccessTools.PropertyGetter(typeof(Option<MixedMaterialCategory>),"HasValue"));
        return receive;
    }

    private static bool Receive(Machine __instance,ProductQuantity __0,
        ref LystStruct<Input> ___m_inputBuffers,ref Quantity __result)
    {
        if (!Enabled) return true;
        ++calls;
        var product=__0.Product;
        // Invalid products may be destroyed and reported. A mixed member
        // can be stored through a distinct placeholder and update a breakdown.
        if (__instance.GetType()!=typeof(Machine) || !__instance.IsEnabled || __0.Quantity.Value<=0 ||
            product is null || product is MixedMemberProductProto || product.IsPhantom ||
            product.MixedCategory.HasValue || product.MixedMember.HasValue ||
            !ReferenceEquals(product.PlaceholderOrSelf,product)) return true;
        int n=___m_inputBuffers.Count;
        var items=___m_inputBuffers.GetBackingArray();
        if (items==null || (uint)n>(uint)items.Length) return true;
        for (int i=0;i<n;++i)
        {
            var b=items[i];
            if (b==null) return true;
            var p=b.Product;
            if (!ReferenceEquals(p,product))
            {
                // Proto.Equals logs duplicate IDs and still treats them as
                // equal. Leave that comparison and its side effect to stock.
                if (p is null || ((Proto)p).Id.Equals(((Proto)product).Id)) return true;
                continue;
            }
            if (b.IsDestroyed) return true;
            // The first matching buffer wins, including an unused recipe.
            if (b.MinCapacity.Value==0) ++unused;
            else
            {
                // Auto unregisters *before* attempting to store, even when
                // full. This can change capacity and notify the truck registry.
                if (__instance.LogisticsInputMode==EntityLogisticsMode.Auto && Registered(b))
                {
                    ++registered;
                    return true;
                }
                int capacity=b.Capacity.Value;
                if (b.MinCapacity.Value<0 || capacity<0 || b.Quantity.Value<capacity) return true;
                ++full;
            }
            __result=__0.Quantity;
            return false;
        }
        ++absent;
        __result=__0.Quantity;
        return false;
    }
}
