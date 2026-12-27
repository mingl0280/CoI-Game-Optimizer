using System;
using HarmonyLib;

namespace CoISimProfiler;

internal sealed partial class WaveExperiment
{
    private readonly Harmony steady=new Harmony("coisimlab.pulse.common");
    private readonly Harmony panels=new Harmony("coisimlab.pulse.boundary");
    private readonly Harmony services=new Harmony("coisimlab.pulse.services");
    private int flow;
    private static bool UseTracks=>ModCompatibility.Tracks;

    private void InstallPulse()
    {
        // Persistent patches only own work common to all measured windows.
        if(control) return;
        DailyLedger.Install(steady);
        GraphWave.Install(steady);
        MaterialWave.Install(steady);
        ServiceSpan.Install(steady);
        MineDispatch.Install(steady);
        EndCompact.Install(steady);
        TerrainBurst.Install(steady);
        SurfaceAtlas.Install(steady);
        LedgerSweep.Install(steady);
        BalanceSlice.InstallRegistry(steady);
        Flux.Hot.Install(steady);
        PathStrip.Install(steady);
        PathRun.Install();
        PathSlice.Install(steady);
        MaterialScatter.Install(steady);
        Plant.Start();
        Flux.Islands.Install(steady);
        FluxInline.Groups.Install(steady);
        FluxInline.Exchange.Install();
        LayerSweep.Install(steady);
        SurfaceBlocks.Install(steady);
        ConnectivityWave.Install(steady);
        DfsStrip.Install(steady);
        DailyStripes.Install(steady);
        // MineFrontier owns updateBitmaps. MaterialIndex only hooks
        // queue clearing and designation lookup when it sees that owner.
        MineFrontier.Install(steady);
        GridRead.Install(steady);
        LayerScatter.Install(steady);
        FluxInline.Mill.Install();
        GridCommit.Install(steady);
        PathGate.Install(steady);
        ModCompatibility.InstallAtd();
        PathAccess.Install(steady);
        LayerNative.Open(UnifiedDispatch.ModPath);
        MaterialIndex.Install(steady);
        RockFlow.Install(steady);
        RockFlow.Native.Install();
        RockFlow.Uphill.Install(steady);
        RockAreas.Install(steady);
        DustRange.Install(steady);
        YardPage.Install(steady);
        ShipLanes.Install(steady);
        HeightServices.Install(steady);
        FluxInline.Columns.Start();
        FluxDocks.Install(steady);
        ForestClaims.Install(steady);
        ClearanceSlab.Install(steady);
        WaveFactory.Install(steady);
        DeviceSchedule.Install(steady);
        FactoryDrive.Install(steady);
        WaveEndpoints.Validate();
        UnifiedMachineInput.Install(steady);
    }

    private void SelectPulse(Harmony owner)
    {
        FleetTraffic.Reset();
        FleetSpan.Reset();
        FleetBridge.ResetTimeline();
        WaveMotion.Reset();
        WaveFactory.Clear();
        UnifiedMachineInput.Reset();
        WaveEndpoints.Reset();
        Flux.Ordered.Reset();
        Flux.Reset();
        FastPath.Reset();
        if(control)
        {
            WaveGrid.Enabled=false;
            WorldView.Select(false);
            DeferredDisplay.Select(1,false,false);
            FastPath.Install(owner,6);
            RoadOpt.Install(owner);
            return;
        }
        indexed=ModCompatibility.Atd!=null;
        if(FleetIndex.Mismatches!=0) throw new InvalidOperationException("Truck order mismatch");
        FleetIndex.Reset();
        WaveGrid.Enabled=true;
        WorldView.Select(true);
        FrameCoalescing.Select(1,0);
        TowerIndex.Select(indexed);
        DailyLedger.Select(true);
        GraphWave.Select(1);
        MaterialWave.Select(6);
        int parity=0;
        for(int i=0;i<6;++i) parity^=Bit(mode,i);
        ServiceSpan.Select(1);
        FactoryDrive.Select(true);
        MineDispatch.Select(15);
        NeighborIndex.Select(0);
        EndCompact.Select(3);
        TerrainBurst.Select(1);
        SurfaceAtlas.Select(3);
        LedgerSweep.Select(1);
        BalanceSlice.Select(0);
        FluxDocks.Select(3);
        Plant.Select(0);
        PathStrip.Select(3);
        CartSnapshot.Select(0);
        MaterialScatter.Select(3);
        CartMirror.Select(0);
        SlotRetain.Select(0);
        LayerSweep.Select(0);
        SurfaceBlocks.Select(3);
        ConnectivityWave.Select(1);
        FluxInline.Exchange.Select(8);
        FluxInline.Groups.Select(0);
        FluxInline.DeviceGates.Select(3);
        DfsStrip.Select(3);
        DailyStripes.Select(2);
        MineFrontier.Select(3);
        MaterialIndex.Select(3);
        GridRead.Select(2);
        WaveGrid.FoldSelect(1);
        LayerScatter.Select(2);
        MineGround.Select(1);
        MineRank.Select(2);
        Flux.Resident.Immediate=true;
        PathGate.Select(1);
        GridCommit.Select(3);
        ServiceLanes.Select(7);
        PathSlice.Select(1);
        PathAccess.Select(0);
        LayerNative.Select(0);
        FluxInline.Columns.Select(27);
        FluxInline.Mill.Select(29);
        UnifiedMachineInput.Enabled=true;

        int flags=WaveMotion.Routes|WaveMotion.Drive;
        if(UseTracks) flags|=WaveMotion.Tracks;
        WaveMotion.Install(owner,flags);
        WaveMotion.InstallCorridor(owner);
        flow=mode&7;
        Flux.Resident.Install(owner,true,false,4075);
        FluxInline.Grow.Install(3);
        FluxInline.Kernel.Install(owner);
        FluxInline.Ribbon.Install(owner);
        FluxInline.Ribbon.Select(7);
        FluxInline.Pinned.Install(owner);
        FluxInline.Pinned.SelectPrefix(1135);
        FluxInline.Turn.Install(owner);
        FluxInline.Turn.Atlas.Install(31);
        FluxInline.Turn.Select(143);
        FluxInline.Turn.Current.Install();
        FluxInline.Turn.Orbit.Install();
        if(FluxInline.Turn.Vault.Install())
        {
            FluxInline.Turn.Vault.Observe(steady);
        }
        FluxInline.Turn.Valve.Install();
        if(!FluxInline.Signal.Install(owner,3)) throw new NotSupportedException("Signal install");
        FluxInline.Kernel.Select(0);
        Flux.Islands.Select(64);
        FleetBridge.InstallTimeline(owner,3);
        FleetDispatch.Install(owner,7);
        FleetRoads.Install(owner,3);
        FleetBridge.InstallLedger(owner);
        FleetBridge.InstallRouteOwner(owner);
        FleetBridge.InstallRouteSchedule(owner,true);
        FleetBridge.InstallReadAhead(owner,4);
        FleetBridge.InstallLocality(owner,1,48);
        FleetBridge.InstallFinal(owner);
        FleetBridge.InstallThrough(owner);
        FleetBridge.InstallConnections(owner);
        FleetBridge.InstallTrace(owner,3);
        FleetBridge.InstallBoard(owner);
        FleetBridge.InstallMotor(owner,ResidentLibrary.Require,UseTracks?4:2);
        if(UseTracks) FleetBridge.InstallMotorSwitch(owner);
        FleetBridge.InstallConvoy(owner,4);
        if(UseTracks) FleetBridge.InstallDuplex(owner);
        FleetBridge.InstallHold(owner);
        FleetBridge.InstallStencil(owner,ResidentLibrary.Require);
        FleetBridge.InstallReceipt(owner);
        FleetBridge.InstallAnchor(owner);
        if(UseTracks) FleetBridge.InstallRidge(owner,ResidentLibrary.Require);
        SetWorkWindow(0);
        WorldView.Overlap.Install(owner);
    }

    private string PulseReport() => $"pulse=1 flow={flow} "+
        FlowWindow.Report()+" "+
        PathRun.Report()+" "+
        DustRange.Report()+" "+
        WaveGrid.FoldReport()+" "+
        RockFlow.Report()+" "+RockAreas.Report()+" "+HeightServices.Report()+" "+
        YardPage.Report()+" "+
        TileAtlas.Report()+" "+
        WorldView.Overlap.Report()+" "+
        ShipLanes.Report()+" "+
        RockFlow.Uphill.Report()+" "+
        WorldView.ViewJobs.Report()+" "+
        RockFlow.Native.Report()+" "+FleetBridge.HoldReport()+" "+
        FleetBridge.StencilReport()+" "+FleetBridge.ReceiptReport()+" "+FluxInline.Turn.Current.Report()+" "+
        FluxInline.Turn.Valve.Report()+" "+
        FleetBridge.AnchorReport()+" "+FluxInline.Turn.Orbit.Report()+" "+
        FluxInline.Turn.Vault.Report()+" "+
        ClearanceSlab.Report()+" "+
        FleetPairs.Report()+" "+FleetBridge.RidgeReport()+" "+
        ForestClaims.Report()+" "+
        FluxInline.Turn.Atlas.Report()+" "+
        FleetBridge.ConvoyReport()+" "+FleetBridge.DuplexReport()+" "+FluxInline.Turn.Runway.Report()+" "+
        FluxInline.Grow.Report()+" "+FluxInline.DeviceDoors.Report()+" "+
        $"furnace={workMask} prefix_flags={FluxInline.Pinned.PrefixFlags} "+FleetBridge.MotorReport()+" "+FluxInline.Signal.Report()+" "+DeviceSchedule.Report()+" "+
        "res_exp=1 "+Flux.Report()+" "+Flux.Resident.Report()+" "+TowerIndex.Report()+" "+
        "dev_exp=1 corridor=1 "+WaveMotion.CorridorStats()+" "+ServiceSpan.Report()+" "+FrameCoalescing.Report()+" "+
        "circuit=1 "+MineDispatch.Report()+" "+NeighborIndex.Report()+" "+
        Flux.Circuit.Report()+" "+FactoryDrive.Report()+" "+Flux.Stream.Report()+" "+EndCompact.Report()+" "+
        TerrainBurst.Report()+" "+
        "inline=1 "+Flux.Hot.Report()+" "+FrameFence.Report()+" "+SurfaceAtlas.Report()+" "+
        LedgerSweep.Report()+" "+BalanceSlice.Report()+" "+
        FluxDocks.Report()+" "+
        "plant=1 "+Plant.Report()+" "+Flux.Islands.Report()+" "+PathStrip.Report()+" "+MaterialScatter.Report()+" "+
        CartSnapshot.Report()+" "+FleetBridge.ReadAheadReport()+" "+
        "exchange=1 port_limit="+Mafi.Core.Ports.Io.IoPort.MAX_TRANSFER_PER_TICK.Value+" "+FleetBridge.OwnerReport()+" "+
        "foundry=1 "+FluxInline.DeviceGates.Report()+" "+FleetBridge.ThroughReport()+" "+WaveMotion.StampReport()+" "+
        DfsStrip.Report()+" "+DailyStripes.Report()+" "+
        MineFrontier.Report()+" "+MaterialIndex.Report()+" "+
        "rail=1 "+MineGround.Report()+" "+MatchBands.Report()+" "+LayerScatter.Report()+" "+GridRead.Report()+" "+
        "cast=1 "+FluxInline.Pinned.Report()+" "+FluxInline.Ribbon.Report()+" "+FluxInline.Mill.Report()+" "+
        FluxInline.Mill.BookReport()+" "+
        "chain=1 "+FluxInline.Turn.Report()+" "+FleetBridge.RayReport()+" "+FleetBridge.TreadReport()+" "+
        PathSlice.Report()+" "+LayerNative.Report()+" "+
        PathAccess.Report()+" "+
        FleetTraffic.Report()+" "+FleetSpan.Report()+" "+
        GridCommit.Report()+" "+PathGate.Report()+" "+MineRank.Report()+" "+FleetBridge.DrillReport()+" "+
        WaveMotion.BoardReport()+" "+ServiceLanes.Report()+" "+
        FleetBridge.ConnectionReport()+" "+FleetBridge.TraceReport()+" "+FleetBridge.WorldReport()+" "+
        FluxInline.Columns.Report()+" "+
        FluxInline.Exchange.Report()+" "+FluxInline.Groups.Report()+" "+
        FluxInline.Kernel.Report()+" "+FleetBridge.SliceReport()+" "+
        ConnectivityWave.Report()+" "+
        LayerSweep.Report()+" "+SurfaceBlocks.Report()+" "+CartMirror.Report()+" "+SlotRetain.Report()+" "+
        FleetBridge.LocalityReport()+" "+FleetBridge.FinalReport()+" "+
        "relay_mode=0 park_watch=0 "+FleetRoads.Report()+" "+FleetBridge.CarrierReport()+" "+
        FleetBridge.RouteReport()+" "+
        FleetBridge.LedgerReport()+" "+FleetDispatch.Report()+" "+
        DailyLedger.Report()+" "+MaterialWave.Report()+" "+GraphWave.Report()+" "+
        FleetBridge.Report()+" "+
        DeferredDisplay.Report();

    private void StopPulse()
    {
        DustRange.Reset();
        FlowWindow.Reset();
        PathRun.Reset();
        try
        {
            FluxInline.Signal.Reset();
            DeviceSchedule.Reset();
            FleetBridge.ResetMotor();
            RockFlow.Reset();
            RockFlow.Uphill.Reset();
            ShipLanes.Reset();
            RockAreas.Reset();
            YardPage.Reset();
            TileAtlas.Reset();
            HeightServices.Reset();
            FluxInline.Grow.Reset();
            FluxInline.DeviceDoors.Reset();
            FluxInline.Turn.Runway.Select(0);
            FluxInline.Turn.Vault.Reset();
            FluxInline.Turn.Orbit.Reset();
            FluxInline.Turn.Current.Reset();
            FluxInline.Turn.Valve.Reset();
            FluxInline.Turn.Atlas.Reset();
            FleetBridge.ResetTimeline();
            ServiceSpan.Reset();
            MineDispatch.Reset();
            NeighborIndex.Reset();
            EndCompact.Reset();
            TerrainBurst.Reset();
            FrameFence.Reset();
            SurfaceAtlas.Reset();
            BalanceSlice.Reset();
            LedgerSweep.Reset();
            FluxInline.Exchange.Stop();
            FluxInline.Kernel.Select(0);
            FluxInline.Groups.Stop();
            FluxInline.Ribbon.Select(0);
            ServiceLanes.Reset();
            FluxInline.Turn.Select(0);
            FleetTraffic.Reset();
            FleetSpan.Reset();
            PathSlice.Reset();
            PathAccess.Reset();
            LayerNative.Reset();
            FluxInline.Pinned.Select(0);
            FluxInline.Mill.Select(0);
            GridCommit.Reset();
            PathGate.Reset();
            MineRank.Reset();
            GridRead.Reset();
            MatchBands.Reset();
            LayerScatter.Reset();
            MineGround.Reset();
            DfsStrip.Reset();
            DailyStripes.Reset();
            MineFrontier.Reset();
            MaterialIndex.Reset();
            FluxInline.Columns.Stop();
            FluxInline.DeviceGates.Select(0);
            SurfaceBlocks.Reset();
            ConnectivityWave.Reset();
            LayerSweep.Reset();
            CartMirror.Reset();
            SlotRetain.Reset();
            CartSnapshot.Reset();
            MaterialScatter.Reset();
            PathStrip.Reset();
            Plant.Stop();
            Flux.Islands.Stop();
            FluxDocks.Reset();
            FactoryDrive.Select(false);
            Flux.Stream.Stop();
            FrameCoalescing.Reset();
            TowerIndex.Select(false);
            GraphWave.Reset();
            DailyLedger.Reset();
            MaterialWave.Reset();
            Flux.Reset();
            ClearanceSlab.Reset();
            FleetPairs.Reset();
            ForestClaims.Reset();
            Flux.Ordered.Reset();
            WaveEndpoints.Reset();
        }
        finally
        {
            try
            {
                services.UnpatchAll(services.Id);
            }
            finally
            {
                try { panels.UnpatchAll(panels.Id); DeferredDisplay.Reset(); }
                finally { steady.UnpatchAll(steady.Id); }
            }
        }
    }
}
