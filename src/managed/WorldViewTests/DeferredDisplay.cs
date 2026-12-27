using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Mafi.Collections;
using Mafi.Core.Simulation;
using Mafi.Unity.Camera;
using Mafi.Unity.InstancedRendering.Products;

namespace CoISimProfiler;

// Separate optional experiment. Install AFTER CellOpt, BeltVisual, WorldView.
// Only an entire set of visible products may be held. A mandatory full
// refresh follows a bounded number of consecutive 3-step UI callbacks.
internal static partial class DeferredDisplay
{
    private static readonly Type U=typeof(ProductsRenderer);
    private static readonly Type R=U.Assembly.GetType("Mafi.Unity.Factory.Transports.InstancedChunkBasedTransportsRenderer",true)!;
    private static readonly Type E=U.Assembly.GetType("Mafi.Unity.Entities.MbBasedEntitiesRenderer",true)!;
    private static readonly AccessTools.FieldRef<ProductsRenderer,bool> ran=AccessTools.FieldRefAccess<ProductsRenderer,bool>("m_simPassRanSinceSwap");
    private static readonly AccessTools.FieldRef<object,bool> gridDirty=AccessTools.FieldRefAccess<bool>(R,"m_beltGridDirty");
    private static readonly AccessTools.FieldRef<object,bool> changed=AccessTools.FieldRefAccess<bool>(R,"m_transportMbsChanged");
    private static readonly AccessTools.FieldRef<object,bool> wasPaused=AccessTools.FieldRefAccess<bool>(R,"m_prepIsGamePaused");
    private static readonly AccessTools.FieldRef<object,ISimLoopEvents> events=AccessTools.FieldRefAccess<ISimLoopEvents>(R,"m_simLoopEvents");
    private static readonly AccessTools.FieldRef<object,SimCameraState> camera=AccessTools.FieldRefAccess<SimCameraState>(R,"m_simCameraState");
    private static readonly AccessTools.FieldRef<SimCameraState.Snapshot,bool> hasPlanes=AccessTools.FieldRefAccess<SimCameraState.Snapshot,bool>("m_hasPlanes");
    private static readonly Func<ProductsRenderer,bool> pending=BindFrees();
    private static readonly Action<object> clear=BindClear();

    private static object? grid,mb;
    private static ProductsRenderer? products;
    private static ProductMeshTable? meshes;
    private static SimLoopEvents? previous;
    private static bool armed,lastHeld;
    private static int interval,pose,step,swap,topology,generation,streak;
    private static int visualDirty,flushes;
    private static float cull,tight,distance;
    private static int frames,held,cameraMiss,unsafeMiss,topologyMiss,discontinuity,full,skippedCargo,skippedRack,skippedEntry;
    [ThreadStatic] private static bool inFrame,hold,queryAxles;
    [ThreadStatic] private static int seen;

    internal static void Select(int period,bool panels=true,bool dualAxle=false)
    {
        if(period!=1 && period!=3 && period!=5) throw new ArgumentOutOfRangeException(nameof(period));
        ResetCore(false);
        interval=period;
        groupDisplay=period>1 && panels;
        axles=dualAxle;
    }
    internal static void Reset()=>ResetCore(true);
    private static void ResetCore(bool dropPending)
    {
        interval=1;
        axles=queryAxles=false;
        inFrame=hold=armed=lastHeld=false;
        previous=null;
        meshes=null;
        grid=mb=products=null;
        streak=0;
        ClearPanels(dropPending);
        BeginWindow();
    }
    internal static void BeginWindow()
    {
        frames=held=cameraMiss=unsafeMiss=topologyMiss=discontinuity=full=skippedCargo=skippedRack=skippedEntry=0;
        BeginPanels();
        paired=misses=flushes=0;
    }
    internal static string Report()=>FormattableString.Invariant(
        $"dd_period={interval} dd_frames={frames} dd_hold={held} dd_full={full} dd_flush={flushes} dd_camera={cameraMiss} dd_unsafe={unsafeMiss} dd_topo={topologyMiss} dd_jump={discontinuity} dd_cargo={skippedCargo} dd_rack={skippedRack} dd_entry={skippedEntry} dd_axles={(axles?1:0)} dd_pair={paired} dd_pair_miss={misses}")+PanelReport();

    internal static void Enter(SimLoopEvents sim)
    {
        hold=false;
        queryAxles=axles && sim.SimSpeedMult==3 && !sim.IsSimPaused;
        inFrame=interval>1;
        if(!inFrame) return;
        ++frames;
        seen=0;
        int now=Volatile.Read(ref topology);
        bool force=Interlocked.Exchange(ref visualDirty,0)!=0;
        if(!armed || !ReferenceEquals(sim,previous) || sim.IsSimPaused || sim.SimSpeedMult!=3 ||
           (long)sim.CurrentStep.Value-step!=3)
            ++discontinuity;
        else if(force) ++flushes;
        else if(streak+1>=interval) ++full;
        else if(generation!=now || grid==null || gridDirty(grid) || changed(grid) || wasPaused(grid) ||
                products==null || pending(products)) ++topologyMiss;
        else if(!products.IsReady || !ReferenceEquals(meshes,products.MeshTable) || ran(products) ||
                WorldViewFrame.Swap(products)!=(long)swap+(lastHeld?0:1) ||
                products.SimCollector.TouchedBuckets.Count!=0 || products.ReserveCollector.TouchedBuckets.Count!=0 ||
                !ReferenceEquals(events(grid),sim)) ++unsafeMiss;
        else
        {
            var view=products.CameraSnapshot;
            if(view==null || !ReferenceEquals(camera(grid).Current,view) || !hasPlanes(view) ||
               view.PoseVersion!=pose || view.CullMarginMeters!=cull || view.TightMarginMeters!=tight ||
               view.SqrDistanceForPpmWithMargin(1f)!=distance) ++cameraMiss;
            else { hold=true; ++held; }
        }
        previous=sim;
        generation=now;
        armed=false;
    }

    internal static void Leave()
    {
        queryAxles=false;
        if(!inFrame) return;
        inFrame=false;
        lastHeld=hold;
        hold=false;
        streak=lastHeld?streak+1:0;
        if(seen!=15 || previous==null || previous.IsSimPaused || previous.SimSpeedMult!=3 ||
           products==null || grid==null || mb==null || !products.IsReady ||
           !ReferenceEquals(events(grid),previous) || ran(products)==lastHeld) return;
        var view=products.CameraSnapshot;
        if(view==null || !hasPlanes(view) || !ReferenceEquals(camera(grid).Current,view)) return;
        pose=view.PoseVersion;
        cull=view.CullMarginMeters;
        tight=view.TightMarginMeters;
        distance=view.SqrDistanceForPpmWithMargin(1f);
        step=previous.CurrentStep.Value;
        swap=WorldViewFrame.Swap(products);
        meshes=products.MeshTable;
        armed=swap>0 && swap<int.MaxValue && meshes!=null;
    }
    private static void Exit()
    {
        queryAxles=false;
        // An interrupted UpdateEndForUi cannot arm a subsequent held frame.
        if(inFrame) { hold=inFrame=armed=false; }
    }
    private static void Changed()=>Interlocked.Increment(ref topology);
    // Main-thread highlights and overlays can change without a new
    // camera pose. Coalesce those posts, then refresh on the next batch.
    internal static void FlushNext()=>Volatile.Write(ref visualDirty,1);
    private static void Visit(int bit)
    {
        if((seen & bit)!=0) seen|=16;
        seen|=bit;
    }
    private static bool Mark(ProductsRenderer __instance)
    {
        if(!inFrame) return true;
        Visit(1);
        products=__instance;
        return !hold;
    }
    private static bool Compose(ProductsRenderer __instance)
    {
        if(!inFrame) return true;
        Visit(2);
        if(!ReferenceEquals(products,__instance)) seen|=16;
        return !hold;
    }
    private static bool Grid(object __instance)
    {
        if(!inFrame) return true;
        Visit(4);
        grid=__instance;
        if(!hold) return true;
        // SyncUpdate always swaps these two buffers, unlike ProductsRenderer.
        clear(__instance);
        return false;
    }
    private static void Mb(object __instance)
    {
        if(!inFrame) return;
        Visit(8);
        mb=__instance;
        // Preserve every dynamic pose/attachment update and updater. In
        // particular Position3f may materialize a simulation height cache.
    }

    private static bool Cargo() { if(!hold) return true; ++skippedCargo; return false; }
    private static bool Rack() { if(!hold) return true; ++skippedRack; return false; }
    private static bool Entry() { if(!hold) return true; ++skippedEntry; return false; }

    private static Action<object> BindClear()
    {
        var prep=AccessTools.Field(R,"m_prep");
        var d=new DynamicMethod("CSL_DD_Clear",null,new[]{typeof(object)},R,true);
        var il=d.GetILGenerator();
        foreach(string name in new[]{"MovementIndices","ColorIndices","FlowIndices"})
        {
            var list=AccessTools.Field(prep.FieldType,name);
            if(list.FieldType!=typeof(LystStruct<int>)) throw new NotSupportedException(name);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass,R);
            il.Emit(OpCodes.Ldfld,prep);
            il.Emit(OpCodes.Ldflda,list);
            il.Emit(OpCodes.Call,AccessTools.DeclaredMethod(list.FieldType,"Clear"));
        }
        il.Emit(OpCodes.Ret);
        return (Action<object>)d.CreateDelegate(typeof(Action<object>));
    }
    private static Func<ProductsRenderer,bool> BindFrees()
    {
        var d=new DynamicMethod("CSL_DD_Pending",typeof(bool),new[]{U},U,true);
        var il=d.GetILGenerator();
        var dirty=il.DefineLabel();
        foreach(string name in new[]{"m_pendingDynamicOwnerFrees","m_pendingStaticOwnerFrees","m_pendingSlotFrees"})
        {
            var list=AccessTools.Field(U,name);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld,list);
            il.Emit(OpCodes.Callvirt,AccessTools.PropertyGetter(list.FieldType,"Count"));
            il.Emit(OpCodes.Brtrue,dirty);
        }
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(dirty);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        return (Func<ProductsRenderer,bool>)d.CreateDelegate(typeof(Func<ProductsRenderer,bool>));
    }

    private static IEnumerable<CodeInstruction> Boundary(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        int start=0,end=0;
        for(int i=c.Count-3;i>=1;i--)
        {
            if(!(c[i].operand is FieldInfo f) || f.DeclaringType!=typeof(SimLoopEvents) ||
                (f.Name!="m_updateEndForUi" && f.Name!="m_updateEndForUiEnd")) continue;
            if(c[i-1].opcode!=OpCodes.Ldarg_0 || c[i+1].opcode!=OpCodes.Ldstr ||
               (c[i+2].operand as MethodInfo)?.Name!="InvokeTraced")
                throw new NotSupportedException("Unexpected UI events");
            if(f.Name=="m_updateEndForUi")
            {
                ++start;
                c.InsertRange(i-1,new[]{new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[i-1]),
                    CodeInstruction.Call(typeof(DeferredDisplay),nameof(Enter))});
            }
            else { ++end; c.Insert(i+3,CodeInstruction.Call(typeof(DeferredDisplay),nameof(Leave))); }
        }
        if(start!=2 || end!=2) throw new NotSupportedException("Missing UI events");
        return c;
    }

    internal static void Install(Harmony h)
    {
        if(!CellOpt.Supported(U.Module.ModuleVersionId,typeof(SimLoopEvents).Module.ModuleVersionId,
            typeof(LystStruct<int>).Module.ModuleVersionId)) throw new NotSupportedException("Unknown display modules");
        Reset();
        var storage=U.Assembly.GetType("Mafi.Unity.Entities.Static.UnitStorageMb",true)!;
        var hooks=new (Type type,string method,string prefix,int length)[]{
            (U,"markSimPassRan",nameof(Mark),8),(U,"composeLiveStream",nameof(Compose),253),
            (U,"EmitVehicleCargo",nameof(Cargo),345),(U,"AddReserveEntry",nameof(Entry),34),
            (storage,"emitProducts",nameof(Rack),251),
            (R,"updateSimEnd",nameof(Grid),312),(E,"updateSimEnd",nameof(Mb),108),
            (R,"AddEntityOnSync",nameof(Changed),0),(R,"RemoveEntityOnSync",nameof(Changed),0),
            (E,"AddEntityOnSync",nameof(Changed),0),(E,"RemoveEntityOnSync",nameof(Changed),0)
        };
        foreach(var item in hooks)
        {
            var m=AccessTools.DeclaredMethod(item.type,item.method);
            if(m==null || (item.length>0 && m.GetMethodBody()?.GetILAsByteArray()?.Length!=item.length))
                throw new NotSupportedException(item.method);
            var info=Harmony.GetPatchInfo(m);
            if(info!=null && (info.Prefixes.Count+info.Postfixes.Count+info.Finalizers.Count!=0 ||
               info.Transpilers.Any(p=>p.PatchMethod.DeclaringType!=typeof(WorldView) &&
               p.PatchMethod.DeclaringType!=typeof(CellOpt) && p.PatchMethod.DeclaringType!=typeof(BeltVisual))))
                throw new NotSupportedException("Unsupported display patches "+m);
        }
        foreach(var item in hooks)
            h.Patch(AccessTools.DeclaredMethod(item.type,item.method),
                prefix:new HarmonyMethod(typeof(DeferredDisplay),item.prefix));
        InstallPanels(h);
        InstallAxles(h);
        var layoutType=U.Assembly.GetType("Mafi.Unity.Entities.Static.InstancedChunkBasedLayoutEntitiesRenderer",true)!;
        foreach(var t in new[]{R,E,layoutType})
            foreach(string name in new[]{"AddHighlight","RemoveHighlight","SetInfoOverlayColor"})
                h.Patch(AccessTools.DeclaredMethod(t,name),prefix:new HarmonyMethod(typeof(DeferredDisplay),nameof(FlushNext)));
        h.Patch(AccessTools.DeclaredMethod(typeof(SimLoopEvents),"InvokeGameStep"),
            transpiler:new HarmonyMethod(typeof(DeferredDisplay),nameof(Boundary)),
            finalizer:new HarmonyMethod(typeof(DeferredDisplay),nameof(Exit)));
    }
}
