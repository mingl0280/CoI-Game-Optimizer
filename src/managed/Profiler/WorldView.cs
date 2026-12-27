using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Mafi.Collections;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Simulation;
using Mafi.Unity.InstancedRendering.Products;
using CameraFrame = Mafi.Unity.Camera.SimCameraState.Snapshot;

namespace CoISimProfiler;

// One bounded fan-out and one join inside the existing UpdateEndForUi.
// All selected MBs run once. No terrain or command hooks, deferred ticks,
// stale input frames, object swaps, or Unity scene calls on these workers.
internal static partial class WorldView
{
    private const string RendererName="Mafi.Unity.Factory.Transports.InstancedChunkBasedTransportsRenderer";
    private static bool enabled, capture;
    private static long collectStart, collectTicks, runTicks, joinTicks, publishTicks, prepStart, prepTicks;
    private static int frames, parallel, fallbacks, rebuilt, merged, beltTotal, pipeTotal;
    private static int lastSwap;
    private static ProductsRenderer? primed;
    private static Roster belts=new Roster(true), pipes=new Roster(false);
    private static Lane[] lanes=Array.Empty<Lane>();
    private static int laneCount;
    private static object parent=null!;
    private static float threshold;
    private static int pose;
    private static CameraFrame camera=null!;
    private delegate void UpdateBelt(object renderer, object mb, CameraFrame view,float near,int version);
    private static UpdateBelt update=null!;
    private static WorldViewFrame.FixOffset relocate=null!;
    private static AccessTools.FieldRef<object,ProductsRenderer> products=null!;
    private static AccessTools.FieldRef<object,Transport> entity=null!;
    private static AccessTools.FieldRef<object,bool> rendersProducts=null!;
    private static Func<object,bool> geometry=null!;

    private sealed class ReferenceIdentity : IEqualityComparer<object>
    {
        public new bool Equals(object? a,object? b)=>ReferenceEquals(a,b);
        public int GetHashCode(object a)=>RuntimeHelpers.GetHashCode(a);
    }

    private sealed class Roster
    {
        internal object[] Items=Array.Empty<object>();
        internal int Size;
        private int last;
        private bool changed=true, valid;
        private readonly bool product;
        private ProductsRenderer? owner;
        private readonly HashSet<object> seen=new HashSet<object>(new ReferenceIdentity());
        internal Roster(bool product) { this.product=product; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Add(object item)
        {
            if(Size>=Items.Length) Array.Resize(ref Items,Math.Max(512,2*Size));
            if(!ReferenceEquals(Items[Size],item)) { Items[Size]=item; changed=true; }
            ++Size;
        }

        // TransportMb.Initialize binds the entity, kind and renderer once.
        // When grid membership changes, check for aliases before parallel use.
        // Pipes and product belts have disjoint grid lists by construction.
        internal bool Check(ProductsRenderer renderer)
        {
            if(Size==0) return true;
            if(!changed && Size==last && ReferenceEquals(owner,renderer)) return valid;
            ++rebuilt;
            if(last>Size) Array.Clear(Items,Size,last-Size);
            last=Size; changed=false; owner=renderer; valid=false;
            seen.Clear();
            for(int i=0;i<Size;i++)
            {
                var mb=Items[i];
                if(mb==null || !ReferenceEquals(products(mb),renderer) || rendersProducts(mb)!=product) return false;
                var t=entity(mb);
                if(t==null || t.GetType()!=typeof(Transport) || !seen.Add(t)) return false;
            }
            seen.Clear();
            return valid=true;
        }

        internal void Run(int first,int end)
        {
            for(int i=first;i<end;i++) update(parent,Items[i],camera,threshold,pose);
        }
    }

    private sealed class Lane : IDisposable
    {
        private readonly AutoResetEvent start=new AutoResetEvent(false), finished=new AutoResetEvent(false);
        private readonly Thread thread;
        private bool quit;
        private int first,end,pipeFirst,pipeEnd;
        internal readonly WorldViewFrame Frame=new WorldViewFrame();
        internal Exception? Error;
        internal Action? Task;
        internal Lane(int index)
        {
            thread=new Thread(Loop){IsBackground=true,Name="CSL View "+index};
            thread.Start();
        }
        internal void Prepare(int index,int count,ProductsRenderer owner)
        {
            Frame.Bind(owner);
            first=index*belts.Size/count;
            end=(index+1)*belts.Size/count;
            pipeFirst=index*pipes.Size/count;
            pipeEnd=(index+1)*pipes.Size/count;
            Error=null;
        }
        internal void Start()=>start.Set();
        internal void Wait()=>finished.WaitOne();
        internal int Publish(ProductsRenderer owner)=>Frame.Publish(owner,belts.Items,first,end,relocate);

        private void Loop()
        {
            while(true)
            {
                start.WaitOne();
                if(quit) return;
                try
                {
                    if(Task!=null) { Task(); continue; }
                    WorldViewFrame.Local=Frame.Collector;
                    pipes.Run(pipeFirst,pipeEnd);
                    belts.Run(first,end);
                }
                catch(Exception ex){ Error=ex; }
                finally { WorldViewFrame.Local=null; finished.Set(); }
            }
        }
        public void Dispose()
        {
            quit=true;
            start.Set();
            thread.Join();
            start.Dispose();
            finished.Dispose();
        }
    }

    private static void Start(object instance,ISimLoopEvents sim,CameraFrame snapshot,float near,int version)
    {
        capture=enabled && sim is SimLoopEvents && !sim.IsSimPaused && sim.SimSpeedMult==3;
        if(!capture) return;
        Overlap.GridSource(sim,instance);
        collectStart=Stopwatch.GetTimestamp();
        parent=instance;
        camera=snapshot;
        threshold=near;
        pose=version;
        belts.Size=pipes.Size=0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void QueueBelt(object mb)=>belts.Add(mb);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void QueuePipe(object mb)=>pipes.Add(mb);

    private static bool Prepare(ProductsRenderer owner)
    {
        int swap=WorldViewFrame.Swap(owner);
        bool fresh=ReferenceEquals(primed,owner) && swap==unchecked(lastSwap+1) && swap>0 && swap<int.MaxValue;
        primed=owner;
        lastSwap=swap;
        if(!fresh || belts.Size+pipes.Size<256 || !belts.Check(owner) || !pipes.Check(owner)) return false;
        var a=owner.SimCollector;
        var b=owner.ReserveCollector;
        if(a==null || b==null || owner.MeshTable==null || WorldViewFrame.Draw(owner)==null ||
            WorldViewFrame.Previous(owner)==null || a.BucketCount!=b.BucketCount ||
            a.BucketCount<=0 || a.BucketCount%6!=0 || ReferenceEquals(a,b)) return false;
        // Waypoints is lazy. A missing geometry must be initialized by
        // the normal simulation-thread path, not by our rendering workers.
        for(int i=0;i<belts.Size;i++) if(!geometry(belts.Items[i])) return false;
        if(lanes.Length==0)
        {
            var next=new List<Lane>();
            try
            {
                for(int i=1;i<laneCount;i++) next.Add(new Lane(i));
                lanes=next.ToArray();
            }
            catch
            {
                foreach(var item in next) item.Dispose();
                throw;
            }
        }
        for(int i=0;i<lanes.Length;i++) lanes[i].Prepare(i+1,laneCount,owner);
        return true;
    }

    private static void Dispatch()
    {
        ++frames;
        if(capture)
        {
            capture=false;
            beltTotal+=belts.Size;
            pipeTotal+=pipes.Size;
            var head=belts.Size>0?belts.Items[0]:pipes.Size>0?pipes.Items[0]:null;
            var owner=head==null?null:products(head);
            bool ready=owner!=null && laneCount>1 && Prepare(owner);
            long now=Stopwatch.GetTimestamp();
            collectTicks+=now-collectStart;
            if(!ready)
            {
                ++fallbacks;
                pipes.Run(0,pipes.Size);
                belts.Run(0,belts.Size);
                runTicks+=Stopwatch.GetTimestamp()-now;
            }
            else
            {
                ++parallel;
                if(Overlap.Submit(owner!,now)) return;
                ParallelFrame(owner!,now);
            }
            parent=null!;
            camera=null!;
        }
        prepStart=Stopwatch.GetTimestamp();
    }
    private static void EndPrep()=>prepTicks+=Stopwatch.GetTimestamp()-prepStart;

    private static void ParallelFrame(ProductsRenderer owner,long now)
    {
        int started=0;
        try
        {
            foreach(var lane in lanes) { lane.Start(); ++started; }
            pipes.Run(0,pipes.Size/laneCount);
            belts.Run(0,belts.Size/laneCount);
        }
        finally
        {
            long joining=Stopwatch.GetTimestamp();
            for(int i=0;i<started;i++) lanes[i].Wait();
            joinTicks+=Stopwatch.GetTimestamp()-joining;
        }
        long commit=Stopwatch.GetTimestamp();
        runTicks+=commit-now;
        // MB animation and product cursors have advanced. Never retry.
        foreach(var lane in lanes)
            if(lane.Error!=null) throw new InvalidOperationException("Visual worker failed",lane.Error);
        foreach(var lane in lanes) merged+=lane.Publish(owner);
        publishTicks+=Stopwatch.GetTimestamp()-commit;
    }

    private static IEnumerable<CodeInstruction> Grid(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var c=instructions.ToList();
        int poseAt=c.FindIndex(i=>(i.operand as MethodInfo)?.Name=="get_PoseVersion");
        var calls=c.Select((i,k)=>(i,k)).Where(x=>(x.i.operand as MethodInfo)?.Name=="updateBeltSimEnd")
            .Select(x=>x.k).ToArray();
        if(calls.Length!=2 || poseAt<0 || c[poseAt+1].opcode!=OpCodes.Stloc_3 ||
           (c[c.Count-2].operand as MethodInfo)?.Name!="prepareTransportUpdates" ||
           c[c.Count-3].opcode!=OpCodes.Ldarg_0) throw new NotSupportedException("Unknown collector grid");
        var renderer=((MethodInfo)c[calls[0]].operand).DeclaringType!;
        var self=typeof(WorldView);
        c.Insert(c.Count-1,CodeInstruction.Call(self,nameof(EndPrep)));
        c.Insert(c.Count-4,CodeInstruction.Call(self,nameof(Dispatch)).MoveLabelsFrom(c[c.Count-4]));
        var submitted=generator.DefineLabel();
        c[c.Count-1].labels.Add(submitted);
        c.InsertRange(c.Count-4,new[]{CodeInstruction.Call(typeof(Overlap),nameof(Overlap.Pending)),
            new CodeInstruction(OpCodes.Brtrue,submitted)});
        for(int kind=1;kind>=0;kind--)
        {
            int end=calls[kind], start=end-5;
            if(c[start].opcode!=OpCodes.Ldarg_0 || c[start+1].opcode!=OpCodes.Ldloc_S ||
               c[end-3].opcode!=OpCodes.Ldloc_0 || c[end-2].opcode!=OpCodes.Ldloc_1 || c[end-1].opcode!=OpCodes.Ldloc_3)
                throw new NotSupportedException("Unknown belt invocation");
            var route=generator.DefineLabel();
            var skip=generator.DefineLabel();
            c[end+1].labels.Add(skip);
            var test=CodeInstruction.LoadField(self,nameof(capture)).MoveLabelsFrom(c[start]);
            c[start].labels.Add(route);
            c.InsertRange(start,new[]{
                test,new CodeInstruction(OpCodes.Brfalse,route),
                c[start+1].Clone(),CodeInstruction.Call(self,kind==0?nameof(QueuePipe):nameof(QueueBelt)),
                new CodeInstruction(OpCodes.Br,skip)
            });
        }
        c.InsertRange(poseAt+2,new[]{
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldarg_0),
            CodeInstruction.LoadField(renderer,"m_simLoopEvents"),new CodeInstruction(OpCodes.Ldloc_0),
            new CodeInstruction(OpCodes.Ldloc_1),new CodeInstruction(OpCodes.Ldloc_3),
            CodeInstruction.Call(self,nameof(Start))
        });
        return c;
    }

    private static void Bind(Type renderer,Type mb,MethodInfo belt)
    {
        products=AccessTools.FieldRefAccess<ProductsRenderer>(mb,"m_productsRenderer");
        entity=AccessTools.FieldRefAccess<Transport>(mb,"m_transportEntity");
        rendersProducts=AccessTools.FieldRefAccess<bool>(mb,"m_renderProducts");
        relocate=WorldViewFrame.BindRelocation(mb);
        var dm=new DynamicMethod("CSL_ViewUpdate",null,new[]{typeof(object),typeof(object),typeof(CameraFrame),typeof(float),typeof(int)},renderer,true);
        var il=dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass,renderer);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Castclass,mb);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Ldarg_S,(byte)4);
        il.Emit(OpCodes.Call,belt);
        il.Emit(OpCodes.Ret);
        update=(UpdateBelt)dm.CreateDelegate(typeof(UpdateBelt));
        var check=new DynamicMethod("CSL_ViewGeometry",typeof(bool),new[]{typeof(object)},mb,true);
        il=check.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass,mb);
        il.Emit(OpCodes.Ldfld,AccessTools.Field(mb,"m_transportEntity"));
        il.Emit(OpCodes.Ldfld,AccessTools.Field(typeof(Transport),"m_trajectory"));
        il.Emit(OpCodes.Dup);
        var done=il.DefineLabel();
        il.Emit(OpCodes.Brfalse,done);
        il.Emit(OpCodes.Ldfld,AccessTools.Field(typeof(TransportTrajectory),"m_geometry"));
        il.MarkLabel(done);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Cgt_Un);
        il.Emit(OpCodes.Ret);
        geometry=(Func<object,bool>)check.CreateDelegate(typeof(Func<object,bool>));
    }

    internal static void Install(Harmony h)
    {
        var u=typeof(ProductsRenderer).Assembly;
        if(!CellOpt.Supported(typeof(ProductsRenderer).Module.ModuleVersionId,
               typeof(Transport).Module.ModuleVersionId,typeof(LystStruct<int>).Module.ModuleVersionId))
            throw new NotSupportedException("Unsupported view module");
        var renderer=u.GetType(RendererName,true)!;
        var root=AccessTools.DeclaredMethod(renderer,"updateSimEnd");
        var belt=AccessTools.DeclaredMethod(renderer,"updateBeltSimEnd");
        var mb=belt.GetParameters()[0].ParameterType;
        var emit=AccessTools.DeclaredMethod(mb,"SimUpdateEnd");
        var existing=Harmony.GetPatchInfo(root);
        if(root.GetMethodBody()?.GetILAsByteArray()?.Length!=312 || emit.GetMethodBody()?.GetILAsByteArray()?.Length!=2178 ||
           (existing!=null && (existing.Prefixes.Count+existing.Postfixes.Count+existing.Finalizers.Count!=0 ||
            existing.Transpilers.Any(p=>p.PatchMethod.DeclaringType!=typeof(CellOpt) && p.PatchMethod.DeclaringType!=typeof(BeltVisual)))))
            throw new NotSupportedException("Changed view grid");
        foreach(var m in new[]{belt,emit,AccessTools.DeclaredMethod(mb,"addReserveEntries"),
            AccessTools.DeclaredMethod(renderer,"addBeltToGrid"),AccessTools.DeclaredMethod(mb,"updateFlowIndicators"),
            AccessTools.DeclaredMethod(mb,"updatePipeColor"),AccessTools.DeclaredMethod(mb,"getFlowAtPositions"),
            AccessTools.DeclaredMethod(typeof(ProductsRenderer),"BeginRecordEmit"),
            AccessTools.DeclaredMethod(typeof(ProductsRenderer),"TryReplayEmit"),
            AccessTools.DeclaredMethod(typeof(ProductsRenderer),"TryReplayStaleEmit"),
            AccessTools.DeclaredMethod(typeof(ProductsRenderer),"AddReserveEntries")})
            if(m==null || Harmony.GetPatchInfo(m)?.Owners.Count>0)
                throw new NotSupportedException("Changed view callback "+m);
        Reset();
        laneCount=Math.Min(6,Math.Max(1,Environment.ProcessorCount-1));
        Bind(renderer,mb,belt);
        ViewJobs.Install(h,renderer);
        h.Patch(emit,transpiler:new HarmonyMethod(typeof(WorldViewFrame),nameof(WorldViewFrame.Collect)));
        h.Patch(root,transpiler:new HarmonyMethod(typeof(WorldView),nameof(Grid)){priority=Priority.Last});
    }

    internal static void Select(bool active)
    {
        enabled=active;
        capture=false;
        primed=null;
        BeginWindow();
    }
    internal static void BeginWindow()
    {
        Overlap.Begin();
        frames=parallel=fallbacks=rebuilt=merged=beltTotal=pipeTotal=0;
        collectTicks=runTicks=joinTicks=publishTicks=prepTicks=0;
        ClearDetail();
        ViewJobs.BeginWindow();
    }
    internal static string Report()
    {
        double ms=1000d/Stopwatch.Frequency;
        return FormattableString.Invariant($"wv_on={(enabled?1:0)} wv_lanes={laneCount} wv_frames={frames} wv_par={parallel} wv_serial={fallbacks} wv_rebuild={rebuilt} wv_belt={beltTotal} wv_pipe={pipeTotal} wv_merged={merged} wv_gather_ms={collectTicks*ms:F4} wv_run_ms={runTicks*ms:F4} wv_wait_ms={joinTicks*ms:F4} wv_commit_ms={publishTicks*ms:F4} wv_prep_ms={prepTicks*ms:F4}")+DetailReport(ms);
    }
    internal static void Reset()
    {
        Overlap.Reset();
        enabled=capture=false;
        foreach(var lane in lanes) lane.Dispose();
        lanes=Array.Empty<Lane>();
        ViewJobs.Reset();
        parent=null!;
        camera=null!;
        primed=null;
        belts=new Roster(true);
        pipes=new Roster(false);
        BeginWindow();
    }
}
