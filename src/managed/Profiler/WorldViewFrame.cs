using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using HarmonyLib;
using Mafi.Collections;
using Mafi.Unity.InstancedRendering.Products;
using Frame = Mafi.Unity.InstancedRendering.Products.ProductsRenderer.FrameBuilder;

namespace CoISimProfiler;

// A lane owns only the two append-only instance streams. The previous
// front buffer and mesh catalog are read-only until SyncUpdateEnd. The
// original MB, the main-thread renderer pointer on it, and the two whole
// arrays currently being drawn are never exchanged by the worker.
internal sealed class WorldViewFrame
{
    internal static readonly AccessTools.FieldRef<ProductsRenderer,int> Swap =
        AccessTools.FieldRefAccess<ProductsRenderer,int>("m_simSwapCount");
    internal static readonly AccessTools.FieldRef<ProductsRenderer,Frame> Prep =
        AccessTools.FieldRefAccess<ProductsRenderer,Frame>("m_prep");
    internal static readonly AccessTools.FieldRef<ProductsRenderer,Frame> Spare =
        AccessTools.FieldRefAccess<ProductsRenderer,Frame>("m_reservePrep");
    internal static readonly AccessTools.FieldRef<ProductsRenderer,Frame> Draw =
        AccessTools.FieldRefAccess<ProductsRenderer,Frame>("m_draw");
    internal static readonly AccessTools.FieldRef<ProductsRenderer,Frame> Previous =
        AccessTools.FieldRefAccess<ProductsRenderer,Frame>("m_reserveDraw");
    internal static readonly AccessTools.FieldRef<ProductsRenderer,ProductMeshTable> Catalog =
        AccessTools.FieldRefAccess<ProductsRenderer,ProductMeshTable>("m_meshTable");
    internal delegate void FixOffset(object mb, int swap, Frame normal, Frame reserve);

    // The thin receiver is only used by the pinned replay and recording
    // methods. No Unity resources, event subscriptions or render methods.
    internal readonly ProductsRenderer Collector=(ProductsRenderer)FormatterServices.GetUninitializedObject(typeof(ProductsRenderer));
    [ThreadStatic] internal static ProductsRenderer? Local;

    internal void Bind(ProductsRenderer source)
    {
        var c=Collector;
        int count=source.SimCollector.BucketCount;
        if(c.SimCollector==null || c.SimCollector.BucketCount!=count)
        {
            Prep(c)=new Frame(count/6);
            Spare(c)=new Frame(count/6);
        }
        else
        {
            c.SimCollector.Reset();
            c.ReserveCollector.Reset();
        }
        Swap(c)=Swap(source);
        Draw(c)=Draw(source);
        Previous(c)=Previous(source);
        Catalog(c)=Catalog(source);
    }

    private static int Append(Frame source, Frame dest)
    {
        int result=0;
        // Preserve first-touch bucket order in addition to instance order.
        var touched=source.TouchedBuckets.GetBackingArray();
        for(int i=0,n=source.TouchedBuckets.Count;i<n;i++)
        {
            int index=touched[i];
            ref var bucket=ref source.Buckets[index];
            dest.EmitInstances(index,bucket.GetBackingArray(),0,bucket.Count);
            result+=bucket.Count;
        }
        return result;
    }

    // Called once per worker in original contiguous belt order. Its memo
    // offsets have to be translated BEFORE appending that lane. The next
    // frame can replay either stream, including after uninstalling the mod.
    internal int Publish(ProductsRenderer dest, object[] grid, int first, int end, FixOffset relocate)
    {
        int swap=Swap(dest);
        var normal=dest.SimCollector;
        var reserve=dest.ReserveCollector;
        for(int i=first;i<end;i++) relocate(grid[i],swap,normal,reserve);
        return Append(Collector.SimCollector,normal)+Append(Collector.ReserveCollector,reserve);
    }

    // The concrete Run type is internal. Generate a typed ref loop from the
    // MVID-checked fields, without depending on binary offsets or boxing.
    // Run.Start += destination.Buckets[Run.Bucket].Count for each emitted run.
    // Only m_reserveMemo owns spatial entries. Build those on the original
    // renderer in original MB order, retaining its exact bounds union order.
    internal static FixOffset BindRelocation(Type mb)
    {
        var memo=typeof(ProductEmitMemo);
        var runs=AccessTools.Field(memo,"m_runs");
        var list=runs.FieldType;
        var run=list.GetGenericArguments()[0];
        var wasEmitted=AccessTools.DeclaredMethod(memo,"WasEmittedAtSwap");
        var dst=AccessTools.Field(typeof(Frame),"Buckets");
        var bucket=AccessTools.Field(run,"Bucket");
        var start=AccessTools.Field(run,"Start");
        if(bucket.FieldType!=typeof(int) || start.FieldType!=typeof(int) ||
           dst.FieldType!=typeof(LystStruct<ProductInstance>[])) throw new NotSupportedException("Unexpected frame layout");
        var dm=new DynamicMethod("CSL_MergeBeltRuns",null,new[]{typeof(object),typeof(int),typeof(Frame),typeof(Frame)},mb,true);
        var il=dm.GetILGenerator();
        var data=il.DeclareLocal(run.MakeArrayType());
        var count=il.DeclareLocal(typeof(int));
        var idx=il.DeclareLocal(typeof(int));
        var self=il.DeclareLocal(mb);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass,mb);
        il.Emit(OpCodes.Stloc,self);
        void Relocate(bool reserve)
        {
            var field=AccessTools.Field(mb,reserve?"m_reserveMemo":"m_emitMemo");
            var done=il.DefineLabel();
            var loop=il.DefineLabel();
            il.Emit(OpCodes.Ldloc,self);
            il.Emit(OpCodes.Ldflda,field);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call,wasEmitted);
            il.Emit(OpCodes.Brfalse,done);
            il.Emit(OpCodes.Ldloc,self);
            il.Emit(OpCodes.Ldflda,field);
            il.Emit(OpCodes.Ldflda,runs);
            il.Emit(OpCodes.Call,AccessTools.PropertyGetter(list,"Count"));
            il.Emit(OpCodes.Stloc,count);
            il.Emit(OpCodes.Ldloc,count);
            il.Emit(OpCodes.Brfalse,done);
            il.Emit(OpCodes.Ldloc,self);
            il.Emit(OpCodes.Ldflda,field);
            il.Emit(OpCodes.Ldflda,runs);
            il.Emit(OpCodes.Call,AccessTools.DeclaredMethod(list,"GetBackingArray"));
            il.Emit(OpCodes.Stloc,data);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc,idx);
            il.MarkLabel(loop);
            il.Emit(OpCodes.Ldloc,data);
            il.Emit(OpCodes.Ldloc,idx);
            il.Emit(OpCodes.Ldelema,run);
            il.Emit(OpCodes.Ldflda,start);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldind_I4);
            il.Emit(reserve?OpCodes.Ldarg_3:OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldfld,dst);
            il.Emit(OpCodes.Ldloc,data);
            il.Emit(OpCodes.Ldloc,idx);
            il.Emit(OpCodes.Ldelema,run);
            il.Emit(OpCodes.Ldfld,bucket);
            il.Emit(OpCodes.Ldelema,typeof(LystStruct<ProductInstance>));
            il.Emit(OpCodes.Call,AccessTools.PropertyGetter(typeof(LystStruct<ProductInstance>),"Count"));
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldloc,idx);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc,idx);
            il.Emit(OpCodes.Ldloc,count);
            il.Emit(OpCodes.Blt,loop);
            if(reserve)
            {
                il.Emit(OpCodes.Ldloc,self);
                il.Emit(OpCodes.Call,AccessTools.DeclaredMethod(mb,"addReserveEntries"));
            }
            il.MarkLabel(done);
        }
        Relocate(false);
        Relocate(true);
        il.Emit(OpCodes.Ret);
        return (FixOffset)dm.CreateDelegate(typeof(FixOffset));
    }

    // In workers the local receiver provides the original simulation pass
    // number, previous frame and mesh data, plus two independent collectors.
    // Patched only on this one pinned method. Main-thread and control calls
    // retain the actual receiver and the spatial registration callback.
    internal static IEnumerable<CodeInstruction> Collect(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase __originalMethod)
    {
        var mb=__originalMethod.DeclaringType!;
        var renderer=AccessTools.Field(mb,"m_productsRenderer");
        var register=AccessTools.DeclaredMethod(mb,"addReserveEntries");
        var c=instructions.ToList();
        var active=generator.DeclareLocal(typeof(ProductsRenderer));
        var local=AccessTools.Field(typeof(WorldViewFrame),nameof(Local));
        int loads=0, adds=0;
        // First access is on the product path, after all pipe, empty and
        // non-visible early returns. Resolve one thread local per such MB.
        for(int i=0;i<c.Count;i++)
        {
            var op=c[i];
            if(op.opcode==OpCodes.Ldarg_0 && i+1<c.Count && c[i+1].LoadsField(renderer))
            {
                if(++loads==1)
                {
                    var found=generator.DefineLabel();
                    yield return new CodeInstruction(OpCodes.Ldsfld,local).MoveLabelsFrom(op);
                    yield return new CodeInstruction(OpCodes.Dup);
                    yield return new CodeInstruction(OpCodes.Brtrue,found);
                    yield return new CodeInstruction(OpCodes.Pop);
                    yield return op;
                    yield return c[++i];
                    yield return new CodeInstruction(OpCodes.Dup).WithLabels(found);
                    yield return new CodeInstruction(OpCodes.Stloc,active);
                }
                else
                {
                    yield return new CodeInstruction(OpCodes.Ldloc,active).MoveLabelsFrom(op);
                    ++i;
                }
                continue;
            }
            if(op.opcode==OpCodes.Ldarg_0 && i+1<c.Count && c[i+1].Calls(register))
            {
                ++adds;
                var deferred=generator.DefineLabel();
                yield return new CodeInstruction(OpCodes.Ldsfld,local).MoveLabelsFrom(op);
                yield return new CodeInstruction(OpCodes.Brtrue,deferred);
                yield return op;
                yield return c[++i];
                yield return new CodeInstruction(OpCodes.Nop).WithLabels(deferred);
                continue;
            }
            yield return op;
        }
        if(loads!=18 || adds!=4) throw new NotSupportedException("Unexpected belt collector layout");
    }
}
