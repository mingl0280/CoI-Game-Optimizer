using System;
using System.IO;
using System.Linq;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Entities;

namespace CoISimProfiler;

// 2^6 complete factorial. Within each 8-window block all six main effects
// are balanced and orthogonal. A second same-step run is a fixed control.
internal sealed partial class WaveExperiment
{
    private const string Alphabet="ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-";
    private readonly Harmony grid=new Harmony("coisimlab.wave.grid");
    private readonly Harmony display=new Harmony("coisimlab.wave.ui");
    private readonly Harmony pipes=new Harmony("coisimlab.wave.pipe");
    private readonly bool b640=typeof(EntitiesManager).Module.ModuleVersionId==new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b");
    internal readonly string Order;
    private readonly bool control;
    private bool ready;
    private int mode;
    private bool indexed;
    // Installation runs on the world loading thread. Bind caches on the
    // first actual entity tick, even in the absence of a timing session.
    private static bool bound;
    private static int boundThread;
    private static void BindServices()
    {
        // Initial synchronous simulation of a new world can run on the
        // loader before subsequent steps move to the simulation worker.
        int thread=Environment.CurrentManagedThreadId;
        if(bound && boundThread==thread) return;
        SurfaceAtlas.BeginWindow();
        SurfaceBlocks.BeginWindow();
        ClearanceSlab.BeginWindow();
        ConnectivityWave.BeginWindow();
        PathRun.Begin();
        MaterialIndex.BeginWindow();
        RockFlow.Begin();
        RockAreas.Begin();
        DustRange.Begin();
        YardPage.Begin();
        TileAtlas.Begin();
        ShipLanes.Begin();
        RockFlow.Uphill.Begin();
        MineDispatch.BeginWindow();
        boundThread=thread;
        bound=true;
    }
    private static int Bit(int value,int at)=>(value>>at)&1;
    private int workMask;
    internal void SetWorkWindow(int window)
    {
        // Fixed Station configuration. Prepare the current display update
        // concurrently without dropping or reusing a prior frame.
        WorldView.ViewJobs.Select(3);
        WorldView.Overlap.Select(true);
        // Fixed Release and its independent paired run. Keep the original
        // registry matcher and parked-vehicle transitions.
        workMask=59;
        // Keep transport, existing factory and steering algorithms constant.
        // The seventh orthogonal column separates four dispatch strategies.
        FluxInline.Mill.WorkMode(true);
        FluxInline.Mill.ResumeSelect(1);
        if(UseTracks) FleetBridge.SelectMotor(4);
        if(!FluxInline.Signal.Select(3)) throw new NotSupportedException("Signal configuration");
        DeviceSchedule.Select(7);
        FluxInline.Pinned.PrefixWindow(1135);
        FluxInline.DeviceDoors.Select(3);
        FluxInline.Grow.Select(3);
        RockFlow.Select(3);
        RockFlow.Native.Select(1);
        RockFlow.Native.Extend(true);
        RockAreas.Select(1);
        RockAreas.Claims.Select(true);
        RockAreas.PageSelect(false);
        ShipLanes.Select(true);
        RockFlow.Uphill.Select(true);
        TileAtlas.Select(true);
        YardPage.Select(true);
        DustRange.Select(true);
        FlowWindow.Select(true);
        PathRun.Select(true);
        FluxInline.Turn.Valve.Select(Bit(workMask,1));
        HeightServices.Select(15);
        HeightServices.Slices.Select(true,62);
        FleetBridge.SelectConvoy(0);
        if(UseTracks) FleetBridge.SelectDuplex(0);
        FleetBridge.SelectHold(3);
        FleetBridge.SelectStencil(0);
        FleetBridge.SelectReceipt(1);
        FluxInline.Turn.Runway.Select(15);
        FluxInline.Turn.Atlas.Select(31);
        FluxInline.Turn.Current.Select(0);
        FluxInline.Turn.Orbit.Select(81);
        FluxInline.Mill.BookSelect(31);
        FluxInline.Turn.Vault.Select(98787);
        LayerCycle.Select(13*Bit(workMask,0));
        FleetPairs.Select(7*Bit(workMask,2));
        ClearanceSlab.Select(31*Bit(workMask,3));
        ForestClaims.Select(3*Bit(workMask,4));
        if(UseTracks) FleetBridge.SelectRidge(2*Bit(workMask,5));
        int parking=0;
        FleetBridge.SelectAnchor(3*parking);
    }
    private static int Mask(int block,int position)
    {
        int u=Bit(position,0),v=Bit(position,1),w=Bit(position,2);
        return u | (v<<1) | (w<<2) | ((u^v^Bit(block,0))<<3) |
            ((u^w^Bit(block,1))<<4) | ((v^w^Bit(block,2))<<5);
    }

    internal WaveExperiment()
    {
        Order="A";
        control=false;
    }

    private readonly Harmony live=new Harmony("coisimlab.live.fixed");
    private bool started;
    internal void StartLive()
    {
        if(started || !b640) throw new InvalidOperationException("Invalid simulation session");
        started=true;
        try { Select('A',live); }
        catch { StopLive(); throw; }
    }
    internal void StopLive()
    {
        if(!started) return;
        started=false;
        try { live.UnpatchAll(live.Id); }
        finally { Stop(); }
    }
    internal void Select(char arm,Harmony owner)
    {
        if(!ready)
        {
            bound=false;
            owner.Patch(AccessTools.DeclaredMethod(typeof(EntitiesManager),"simUpdate"),
                prefix:new HarmonyMethod(typeof(WaveExperiment),nameof(BindServices)){priority=Priority.First});
            WaveGrid.Install(grid,UnifiedDispatch.ModPath);
            BeltVisual.Install(pipes);
            WorldView.Install(display);
            FlowWindow.Install(display);
            if(!b640) throw new NotSupportedException("Pulse requires b640");
            InstallPulse();
            ready=true;
            Log.Info($"[CSL] wave order={Order} control={control} grid=True view=True");
        }
        mode=Alphabet.IndexOf(arm);
        if(mode<0) throw new InvalidDataException("Wave arm");
        SelectPulse(owner);
    }
    internal void BeginWindow()
    {
        FlowWindow.Begin();
        PathRun.Begin();
        DustRange.Begin();
    }
    internal string Report()=>
        $"fixed=1 bound={(bound?1:0)} "+
        $"wave={mode} control={(control?1:0)} build={(b640?640:633)} "+WaveGrid.Report()+" "+
        WaveFactory.Report()+" "+UnifiedMachineInput.Report()+" "+WaveMotion.Stats()+" "+
        PulseReport()+" "+
        $"mine={(indexed?1:0)} mine_hits={FleetIndex.Hits} mine_builds={FleetIndex.Builds} mine_checks={FleetIndex.Checks} mine_mismatch={FleetIndex.Mismatches} "+WorldView.Report();
    internal void Stop()
    {
        bound=false;
        boundThread=0;
        if (b640) FleetIndex.Reset();
        try
        {
            StopPulse();
            WaveMotion.Reset();
            WaveFactory.Clear();
            UnifiedMachineInput.Reset();
            Flux.Reset();
            display.UnpatchAll(display.Id);
        }
        finally
        {
            try { WorldView.Reset(); pipes.UnpatchAll(pipes.Id); BeltVisual.Reset(); }
            finally { grid.UnpatchAll(grid.Id); WaveGrid.Reset(); }
        }
        ready=false;
    }
}
