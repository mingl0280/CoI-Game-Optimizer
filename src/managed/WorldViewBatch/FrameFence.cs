using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Mafi.Core.Simulation;
using Mafi.Unity.InstancedRendering.Products;

namespace CoISimProfiler;

// Timings only. The worker finishes InvokeGameStep, the main thread joins
// it, flushes sync callbacks and dispatches another worker pass. Count
// elapsed time only at the next non-idle worker entry. WaitForFinishWork
// overlaps the measured simulation and is never added to ff_gap.
internal static class FrameFence
{
    private const int Ready=0,Joined=1,Clock=2,Bg=3,Sync=4,Middle=5,End=6,Collect=7,After=8,Launch=9;
    private const int Mb=10,Transport=11,Layout=12,Product=13;
    private static readonly long[] sample=new long[14],accum=new long[14];
    private static long lastFinish,gap,mainWait,tail,join,dispatch;
    private static int available,frames,rejected;
    private static volatile bool active;
    internal static void BeginWindow()
    {
        Array.Clear(accum,0,accum.Length);
        gap=mainWait=tail=join=dispatch=0;
        frames=rejected=0;
        Interlocked.Exchange(ref lastFinish,0);
    }
    internal static void Select(bool enabled)
    {
        active=enabled && (available&1)!=0;
        BeginWindow();
    }
    internal static void Reset()
    {
        Select(false);
        available=0;
    }
    internal static string Report()
    {
        double ms=1000.0/Stopwatch.Frequency;
        return FormattableString.Invariant(
            $"ff_cap={available} ff_n={frames} ff_reject={rejected} ff_gap_ms={gap*ms:F4} ff_main_wait_ms={mainWait*ms:F4} ff_tail_ms={tail*ms:F4} ff_join_ms={join*ms:F4} ff_clock_ms={accum[Clock]*ms:F4} ff_pre_ms={accum[Bg]*ms:F4} ff_bg_ms={accum[Sync]*ms:F4} ff_start_ms={accum[Middle]*ms:F4} ff_sync_ms={accum[End]*ms:F4} ff_end_ms={accum[Collect]*ms:F4} ff_cmd_ms={accum[After]*ms:F4} ff_ready_ms={accum[Launch]*ms:F4} ff_dispatch_ms={dispatch*ms:F4} ff_mb_ms={accum[Mb]*ms:F4} ff_transport_ms={accum[Transport]*ms:F4} ff_layout_ms={accum[Layout]*ms:F4} ff_prod_ms={accum[Product]*ms:F4}");
    }

    private static void Mark(int stage)
    {
        if(!active) return;
        sample[stage]=Stopwatch.GetTimestamp();
        if(stage==Ready) Array.Clear(sample,Mb,4);
        if(stage==Launch) Thread.MemoryBarrier();
    }
    private static void Finish()
    {
        if(active) Interlocked.Exchange(ref lastFinish,Stopwatch.GetTimestamp());
    }
    private static void Start()
    {
        if(!active) return;
        long now=Stopwatch.GetTimestamp();
        long done=Interlocked.Exchange(ref lastFinish,0);
        if(done!=0) Accumulate(sample,done,now);
    }
    internal static void Accumulate(long[] s,long done,long now)
    {
        if(done>s[Joined] || now<s[Launch] || s[Ready]==0) { ++rejected; return; }
        for(int i=Joined;i<=Launch;i++)
            if(s[i]<s[i-1]) { ++rejected; return; }
        ++frames;
        gap+=now-done;
        mainWait+=s[Joined]-s[Ready];
        tail+=Math.Max(0,s[Ready]-done);
        join+=s[Joined]-Math.Max(s[Ready],done);
        dispatch+=now-s[Launch];
        for(int i=Clock;i<=Launch;i++) accum[i]+=s[i]-s[i-1];
        for(int i=Mb;i<=Product;i++) accum[i]+=s[i];
    }

    // Main-thread totals nested within the sync interval, never counted
    // twice. No terrain callback is modified or singled out by this probe.
    private static void Begin(out long __state)=>__state=active?Stopwatch.GetTimestamp():0;
    private static void Close(long t,int index)
    {
        if(t!=0 && active) sample[index]+=Stopwatch.GetTimestamp()-t;
    }
    private static void Dynamic(long __state)=>Close(__state,Mb);
    private static void Belts(long __state)=>Close(__state,Transport);
    private static void Layouts(long __state)=>Close(__state,Layout);
    private static void Products(long __state)=>Close(__state,Product);

    private static IEnumerable<CodeInstruction> TraceMain(IEnumerable<CodeInstruction> instructions,MethodBase __originalMethod)
    {
        var c=instructions.ToList();
        bool outer=__originalMethod.Name=="performSyncAndStartSim";
        if(c.Count!=(outer?134:37)) throw new NotSupportedException("Frame fence");
        var targets=outer ?
            new[]{ (23,Ready),(26,Joined),(101,Clock),(104,Bg),(107,Sync),(109,Collect),(112,After),(128,Launch) } :
            new[]{ (5,Middle),(10,End) };
        for(int i=targets.Length-1;i>=0;--i)
        {
            var (pos,stage)=targets[i];
            if(c[pos].blocks.Count!=0) throw new NotSupportedException("Sync boundary");
            c.InsertRange(pos,new[]{new CodeInstruction(OpCodes.Ldc_I4,stage).MoveLabelsFrom(c[pos]),
                CodeInstruction.Call(typeof(FrameFence),nameof(Mark))});
        }
        return c;
    }
    private static IEnumerable<CodeInstruction> Worker(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        if(c.Count!=13 || (c[11].operand as MethodInfo)?.Name!="InvokeGameStep" || c[12].opcode!=OpCodes.Ret)
            throw new NotSupportedException("Worker boundary");
        c.Insert(12,CodeInstruction.Call(typeof(FrameFence),nameof(Finish)));
        c.Insert(7,CodeInstruction.Call(typeof(FrameFence),nameof(Start)).MoveLabelsFrom(c[7]));
        return c;
    }

    internal static void Install(Harmony h)
    {
        Reset();
        var core=typeof(SimLoopEvents).Assembly;
        if(core.ManifestModule.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b")) return;
        var runner=core.GetType("Mafi.Core.GameLoop.GameRunner",true)!;
        var worker=core.GetType("Mafi.Core.Simulation.SimulationBackgroundTask",true)!;
        var outer=AccessTools.DeclaredMethod(runner,"performSyncAndStartSim");
        var inner=AccessTools.DeclaredMethod(runner,"performSyncUpdate");
        var task=AccessTools.DeclaredMethod(worker,"PerformWork");
        if(new[]{outer,inner,task}.Any(m=>Harmony.GetPatchInfo(m)?.Transpilers.Count>0)) return;
        var self=typeof(FrameFence);
        h.Patch(outer,transpiler:new HarmonyMethod(self,nameof(TraceMain)));
        h.Patch(inner,transpiler:new HarmonyMethod(self,nameof(TraceMain)));
        h.Patch(task,transpiler:new HarmonyMethod(self,nameof(Worker)));
        available=1;
        var u=typeof(ProductsRenderer).Module;
        if(u.ModuleVersionId==new Guid("d6fd86f8-e18d-414c-b2bb-afece8f0d7b3"))
            foreach(var (token,postfix,bit) in new[]{(0x060075cf,nameof(Dynamic),2),(0x060074b3,nameof(Belts),4),
                (0x060076bc,nameof(Layouts),8),(0x06006d5f,nameof(Products),16)})
            {
                var m=u.ResolveMethod(token);
                if(m==null || m.Name!=(bit==16?"syncUpdateEnd":"SyncUpdate")) continue;
                h.Patch(m,new HarmonyMethod(self,nameof(Begin)),new HarmonyMethod(self,postfix));
                available|=bit;
            }
        Select(true);
    }
}
