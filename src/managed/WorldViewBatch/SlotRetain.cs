using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi.Core.Simulation;
using Mafi.Unity.InstancedRendering.Products;

namespace CoISimProfiler;

// Retain only the second grace interval on an already-replaced draw
// stream. The first swap is mandatory. Every owner and slot remains in
// the original queue until the engine's real second successful swap.
internal static class SlotRetain
{
    private static readonly Type renderer=typeof(ProductsRenderer);
    private static int available,mode,checks,queued,reuse,misses;
    private static Func<ProductsRenderer,int,bool> retained=null!;
    internal static void BeginWindow()=>checks=queued=reuse=misses=0;
    internal static void Select(int flags)
    {
        if((uint)flags>1) throw new ArgumentOutOfRangeException(nameof(flags));
        mode=flags&available;
        BeginWindow();
    }
    internal static void Reset(){ available=0; Select(0); }
    internal static string Report()=>FormattableString.Invariant(
        $"sr_cap={available} sr_mode={mode} sr_checks={checks} sr_queued={queued} sr_reuse={reuse} sr_miss={misses}");

    internal static bool Pending(Func<ProductsRenderer,bool> stock,ProductsRenderer r)
    {
        ++checks;
        if(!stock(r)) return false;
        ++queued;
        if(mode==0) return true;
        int swap=WorldViewFrame.Swap(r);
        if(swap<=0 || swap==int.MaxValue || !retained(r,swap-1)) { ++misses; return true; }
        ++reuse;
        return false;
    }
    private static Func<ProductsRenderer,int,bool> Build()
    {
        var f=new DynamicMethod("SlotRetain_Generation",typeof(bool),new[]{renderer,typeof(int)},renderer,true);
        var il=f.GetILGenerator();
        var invalid=il.DefineLabel();
        var n=il.DeclareLocal(typeof(int));
        foreach(string field in new[]{"m_pendingStaticOwnerFrees","m_pendingDynamicOwnerFrees","m_pendingSlotFrees"})
        {
            var list=AccessTools.DeclaredField(renderer,field);
            var get=AccessTools.DeclaredMethod(list.FieldType,"get_Item",new[]{typeof(int)});
            var stamp=AccessTools.DeclaredField(get.ReturnType,"FreedAtSwap");
            var loop=il.DefineLabel();
            var next=il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld,list);
            il.Emit(OpCodes.Callvirt,AccessTools.PropertyGetter(list.FieldType,"Count"));
            il.Emit(OpCodes.Stloc,n);
            il.Emit(OpCodes.Ldloc,n);
            il.Emit(OpCodes.Ldc_I4,64);
            il.Emit(OpCodes.Bgt_Un,invalid);
            il.MarkLabel(loop);
            il.Emit(OpCodes.Ldloc,n);
            il.Emit(OpCodes.Brfalse,next);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld,list);
            il.Emit(OpCodes.Ldloc,n);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc,n);
            il.Emit(OpCodes.Callvirt,get);
            il.Emit(OpCodes.Ldfld,stamp);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Bne_Un,invalid);
            il.Emit(OpCodes.Br,loop);
            il.MarkLabel(next);
        }
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(invalid);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        return (Func<ProductsRenderer,int,bool>)f.CreateDelegate(typeof(Func<ProductsRenderer,int,bool>));
    }
    private static IEnumerable<CodeInstruction> Gate(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        int k=c.FindIndex(i=>(i.operand as FieldInfo)?.Name=="pending");
        if(k<0 || (c[k+1].operand as FieldInfo)?.Name!="products" ||
           (c[k+2].operand as MethodInfo)?.DeclaringType!=typeof(Func<ProductsRenderer,bool>))
            throw new NotSupportedException("Display ownership");
        c[k+2]=CodeInstruction.Call(typeof(SlotRetain),nameof(Pending)).MoveLabelsFrom(c[k+2]);
        return c;
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(SimLoopEvents).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           !CellOpt.Supported(renderer.Module.ModuleVersionId,typeof(SimLoopEvents).Module.ModuleVersionId,
               typeof(Mafi.Fix32).Module.ModuleVersionId)) return;
        foreach(var pair in new[]{("syncUpdateEnd",355),("drainPendingSlotFrees",101),
            ("drainPendingOwnerFrees",76),("FreeDynamicOwner",24),("FreeStaticOwner",24),("FreeTrajectorySlots",132)})
        {
            var method=AccessTools.DeclaredMethod(renderer,pair.Item1);
            if(method==null || method.GetMethodBody()?.GetILAsByteArray()?.Length!=pair.Item2) return;
            var p=Harmony.GetPatchInfo(method);
            if(p!=null && p.Owners.Count!=0 && (pair.Item1!="syncUpdateEnd" ||
               p.Transpilers.Count+p.Finalizers.Count!=0 || p.Prefixes.Concat(p.Postfixes).Any(x=>
               x.PatchMethod.DeclaringType!=typeof(FrameFence) ||
               x.PatchMethod.Name!="Begin" && x.PatchMethod.Name!="Products"))) return;
        }
        retained=Build();
        h.Patch(AccessTools.DeclaredMethod(typeof(DeferredDisplay),"Enter"),
            transpiler:new HarmonyMethod(typeof(SlotRetain),nameof(Gate)));
        available=1;
    }
}
