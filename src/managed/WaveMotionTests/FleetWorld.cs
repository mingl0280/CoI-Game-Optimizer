using System;
using System.Diagnostics;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Buildings.Farms;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Entities.Static;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Sorters;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.PathFinding.Goals;
using Mafi.Core.Roads;
using Mafi.Core.Vehicles;
using Mafi.Core.Vehicles.Excavators;
using Mafi.Core.Vehicles.TreeHarvesters;
using Mafi.Core.Vehicles.TreePlanters;
using Mafi.Core.Vehicles.Trucks;
using Roster=Mafi.Collections.LystMutableDuringIter<Mafi.Core.Entities.IEntityWithSimUpdate>;
using Dock=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Entities.Dynamic.Vehicle>;
using Line=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Vehicles.Trucks.Truck>;
using Berth=Mafi.Core.Vehicles.VehicleQueue<Mafi.Core.Entities.Dynamic.Vehicle,Mafi.Core.Entities.Static.IStaticEntity>;
using LaneArray=Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.RelTile3f>;

// Complement the ordered transport, machine and storage columns. Lane 1
// follows the rolling vehicle index. Lane 2 follows the world ordinal,
// scanning only sparse non-column entities. Neither lane computes a result
// that can be consumed by gameplay. Stale references are never used for
// writes, callbacks, virtual getters or unbounded array access.
internal sealed partial class FleetBridge
{
    private sealed class Detail
    {
        internal int Mode,Span,Begin,Limit,Frames,Scans;
        internal int Trucks,Roads,Dock,Dig,Tree,Zip,Farms,Behind,Timeout;
        internal IEntityWithSimUpdate[]? Items;
        internal Func<int>? Position;
        internal int[] Sparse=Array.Empty<int>();
        internal int Size;
        internal volatile int Unused;
    }
    private Detail? detail;
    internal static string WorldReport()
    {
        var q=timeline?.detail;
        return q==null?"vw_mode=0":$"vw_mode={q.Mode} vw_frames={q.Frames} vw_scans={q.Scans} vw_trucks={q.Trucks} "+
            $"vw_roads={q.Roads} vw_dock={q.Dock} vw_exc={q.Dig} vw_tree={q.Tree} vw_zip={q.Zip} vw_farm={q.Farms} "+
            $"vw_behind={q.Behind} vw_timeout={q.Timeout}";
    }
    internal static void InstallWorld(Harmony h,int flags=3,int span=64)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline first");
        if(b.runner!=0 || b.detail!=null || b.locality?.Mode!=1 || b.preload==null ||
           !b.preload.Parallel || !b.preload.All || flags<1 || flags>3 || span<4 || span>512)
            throw new NotSupportedException("World needs Locality 1 and parallel ReadAhead");
        var d=b.detail=new Detail{Mode=flags,Span=span};
        TerrainRead.Build();
        if((flags&1)!=0)
        {
            FreightRead.Build();
            h.Patch(RouteMethod(RouteB,nameof(TouchCache)),postfix:new HarmonyMethod(RouteB,nameof(WarmFreight)));
        }
        if((flags&2)!=0)
        {
            ExtraRead.Build();
            var plant=RouteB.Assembly.GetType("CoISimProfiler.Plant",true)!;
            var f=RouteField(plant,"pos");
            if(!f.IsStatic || f.FieldType!=typeof(int))throw new NotSupportedException("Changed Plant cursor");
            var dm=new DynamicMethod("CSL_WorldOrdinal",typeof(int),Type.EmptyTypes,RouteB,true);
            var il=dm.GetILGenerator();
            il.Emit(OpCodes.Volatile);il.Emit(OpCodes.Ldsfld,f);il.Emit(OpCodes.Ret);
            d.Position=(Func<int>)dm.CreateDelegate(typeof(Func<int>));
            h.Patch(RouteMethod(typeof(EntitiesManager),"simUpdate"),
                prefix:new HarmonyMethod(RouteB,nameof(SetWorld)){priority=Priority.First});
            h.Patch(RouteMethod(typeof(CurrentFleet),"Range"),postfix:new HarmonyMethod(RouteB,nameof(WarmWorld)));
        }
    }
    private static class TerrainRead
    {
        internal static readonly AccessTools.FieldRef<DynamicGroundEntity,Tile2i> Last=Field<DynamicGroundEntity,Tile2i>("LastDisruptedTile");
        internal static readonly Func<Vehicle,int> Drive=CompileReads<Vehicle>(
            "<IsEnabled>k__BackingField","<IsSpawned>k__BackingField","<IsDriving>k__BackingField","m_pathCheckTile/X",
            "m_targetTolerance/Value/RawValue","m_speedDriver/<Speed>k__BackingField/RawValue",
            "m_steeringDriver/<Speed>k__BackingField/RawValue","m_skipMoveStep","m_zeroSpeedOnRoadTicks",
            "m_stateHashSameCounter","m_currentTerrainPathSegment/Value/PathRawReversed/<Count>k__BackingField",
            "m_fuelTank/Value/m_partialFuelConsumptionBuffer/RawValue","<Jobs>k__BackingField/m_jobs/m_count",
            "<PfTask>k__BackingField/<IsFinished>k__BackingField");
        internal static void Build(){if(Drive==null || Last==null)throw new NotSupportedException("Vehicle fields");}
    }
    private static int FootprintRead(DynamicGroundEntity v,CacheWalk w,bool wide)
    {
        var cells=w.Tiles;
        if(cells==null)return 0;
        var p=TerrainRead.Last(v);
        int offset=unchecked(w.Width*p.Y+p.X);
        int hash=0;
        int n=wide?2:1;
        for(int y=-n;y<=n;++y)
        {
            int pos=unchecked(offset+y*w.Width);
            int left=unchecked(pos-n),right=unchecked(pos+n);
            if((uint)left<(uint)cells.Length)hash^=cells[left].Count;
            if((uint)right<(uint)cells.Length)hash^=cells[right].Count;
            if(wide && (uint)pos<(uint)cells.Length)hash^=cells[pos].Count;
        }
        return hash;
    }
    private static class FreightRead
    {
        internal static readonly Func<Truck,int> Cab=CompileReads<Truck>(
            "m_cargoBuffer/Value/<Quantity>k__BackingField/Value","<Capacity>k__BackingField/Value",
            "m_navigationFailedStepsSinceLast","<IsOnWayToDepotForReplacement>k__BackingField",
            "<Direction>k__BackingField/Degrees/RawValue","<IsEnabled>k__BackingField",
            "m_currentRoadTrajIndex","m_currentRoadSegment/LaneIndex","DrivingTarget/X/RawValue",
            "m_steeringDriver/<Speed>k__BackingField/RawValue","m_speedDriver/<Speed>k__BackingField/RawValue");
        internal static readonly Func<Berth,int> Wait=CompileReads<Berth>("WaitingVehicleJobs/m_count","<IsEnabled>k__BackingField");
        internal static readonly Func<TruckQueue,int> LineWait=CompileReads<TruckQueue>("WaitingVehicleJobs/m_count","<IsEnabled>k__BackingField");
        internal static readonly Func<StaticEntity,int> Place=CompileReads<StaticEntity>("<CenterTile>k__BackingField/X","<IsDestroyed>k__BackingField");
        internal static readonly AccessTools.FieldRef<Dock,IVehicleQueueFriend<Vehicle>> DQ=Field<Dock,IVehicleQueueFriend<Vehicle>>("m_queue");
        internal static readonly AccessTools.FieldRef<Line,IVehicleQueueFriend<Truck>> LQ=Field<Line,IVehicleQueueFriend<Truck>>("m_queue");
        internal static readonly AccessTools.FieldRef<DrivingEntity,int> At=Field<DrivingEntity,int>("m_currentRoadTrajIndex");
        internal static readonly AccessTools.FieldRef<DrivingEntity,RoadLaneTrajectory> Road=Field<DrivingEntity,RoadLaneTrajectory>("m_currentRoadTraj");
        internal static readonly AccessTools.StructFieldRef<LaneArray,RelTile3f[]> Points=AccessTools.StructFieldRefAccess<LaneArray,RelTile3f[]>("m_items");
        internal static void Build()
        {
            if(Cab==null || Wait==null || LineWait==null || Place==null || DQ==null || LQ==null || At==null ||
               Road==null || Points==null)throw new NotSupportedException("Freight fields");
        }
    }
    private static int RoadTouch(ref LaneArray a,int at)
    {
        var points=Volatile.Read(ref FreightRead.Points(ref a));
        if(points==null || (uint)at>=(uint)points.Length)return 0;
        int x=points[at].X.RawValue;
        if(at+1<points.Length)x^=points[at+1].Y.RawValue;
        return x;
    }
    private static void WarmFreight(Truck truck,CacheWalk w,ref int __result)
    {
        var d=timeline?.detail;
        if(truck==null || d==null)return;
        ++d.Trucks;
        int x=FreightRead.Cab(truck)^FootprintRead(truck,w,false);
        if(RawCache.Goal(truck).Value is StaticEntityVehicleGoal goal &&
           RawCache.Owner(goal).Value is StaticEntity t)x^=FreightRead.Place(t);
        int at=Volatile.Read(ref FreightRead.At(truck));
        if(at>=0)
        {
            var lane=FreightRead.Road(truck);
            var a=lane.LaneCenterSamples;var b=lane.LaneDirectionSamples;
            if(Volatile.Read(ref FreightRead.Points(ref a))!=null)
            {
                x^=RoadTouch(ref a,at)^RoadTouch(ref b,at);++d.Roads;
            }
        }
        var seq=Volatile.Read(ref RouteJobs(truck));
        if(seq!=null)
        {
            var q=Volatile.Read(ref RouteQueue(seq));
            if(q!=null)
            {
                var jobs=Volatile.Read(ref RawCache.Array(q));
                int i=Volatile.Read(ref RawCache.Head(q));
                if(jobs!=null && (uint)i<(uint)jobs.Length)
                {
                    var j=Volatile.Read(ref jobs[i]);
                    if(j is Dock dock && Volatile.Read(ref FreightRead.DQ(dock)) is Berth berth)
                    {x^=FreightRead.Wait(berth);++d.Dock;}
                    if(j is Line line && Volatile.Read(ref FreightRead.LQ(line)) is TruckQueue tq)
                    {x^=FreightRead.LineWait(tq);++d.Dock;}
                }
            }
        }
        __result^=x;
    }

    private static class ExtraRead
    {
        internal static readonly Func<Excavator,int> Dig=CompileReads<Excavator>(
            "m_state","<ShovelState>k__BackingField","m_timer/<Ticks>k__BackingField/Ticks",
            "m_shovelTransitionTimer/<Ticks>k__BackingField/Ticks","m_truckQueueEnabledDuration/Ticks",
            "<TruckQueue>k__BackingField/WaitingVehicleJobs/m_count","m_cargoBufferConcrete/Value/<Quantity>k__BackingField/Value",
            "m_cabinDriver/m_cabinRotationDriver/<Speed>k__BackingField/RawValue","m_productivityCounter/m_lastMonthCounter");
        internal static readonly Func<TreeHarvester,int> Cut=CompileReads<TreeHarvester>(
            "m_state","<Cargo>k__BackingField/Quantity/Value","<TruckQueue>k__BackingField/WaitingVehicleJobs/m_count",
            "m_cabinDriver/m_cabinRotationDriver/<Speed>k__BackingField/RawValue","m_productivityCounter/m_lastMonthCounter");
        internal static readonly Func<TreePlanter,int> Sow=CompileReads<TreePlanter>(
            "m_state","m_cargoConcrete/<Quantity>k__BackingField/Value","m_cabinDriver/m_cabinRotationDriver/<Speed>k__BackingField/RawValue",
            "m_productivityCounter/m_lastMonthCounter");
        internal static readonly Func<Farm,int> Crop=CompileReads<Farm>(
            "<CurrentState>k__BackingField","m_hasWorkers","<Fertility>k__BackingField/RawValue",
            "m_importedWaterBuffer/<Quantity>k__BackingField/Value","m_soilWaterBufferConcrete/<Quantity>k__BackingField/Value");
        internal static readonly Func<Zipper,int> Split=CompileReads<Zipper>(
            "m_previousPriorityInputPortIndex","m_previousNonPriorityOutputPortIndexCache","m_outputBuffer/m_count",
            "<QuantityInInputBuffer>k__BackingField/Value","<QuantityInOutputBuffer>k__BackingField/Value",
            "m_consumePowerFor/Ticks","m_allPorts/<Count>k__BackingField");
        internal static readonly Func<Sorter,int> Sort=CompileReads<Sorter>(
            "m_ticksLeft","m_outputBuffer/m_count","<QuantityInOutputBuffer>k__BackingField/Value","m_consumePowerFor/Ticks");
        internal static readonly Func<ElectricityConsumer,int> Power=CompileReads<ElectricityConsumer>(
            "<PowerCharged>k__BackingField/Value","m_consumedInBucket");
        internal static readonly AccessTools.FieldRef<Zipper,IElectricityConsumer> Z=Field<Zipper,IElectricityConsumer>("m_electricityConsumer");
        internal static readonly AccessTools.FieldRef<Sorter,IElectricityConsumer> S=Field<Sorter,IElectricityConsumer>("m_electricityConsumer");
        internal static void Build()
        {
            if(Dig==null || Cut==null || Sow==null || Crop==null || Split==null || Sort==null || Power==null ||
               Z==null || S==null || ReadRoster.Items==null)throw new NotSupportedException("World fields");
        }
    }
    private static void SetWorld(Roster ___m_entitiesWithSimUpdate)
    {
        var b=timeline;
        var d=b?.detail;
        if(b==null || d==null || b.runner!=0 || d.Position==null)return;
        var a=ReadRoster.Items(___m_entitiesWithSimUpdate);
        int n=Math.Min(___m_entitiesWithSimUpdate.Count,a?.Length??0);
        ++d.Frames;
        if(d.Limit!=n || !ReferenceEquals(d.Items,a) || (d.Frames&63)==1)d.Size=-1;
        d.Items=a;d.Limit=n;d.Begin=d.Position();
        if(d.Sparse.Length<n)d.Sparse=new int[n];
    }
    private static void WarmWorld(CurrentFleet __instance,int lane)
    {
        if(lane!=2)return;
        var b=timeline;
        var w=b?.preload;var d=b?.detail;
        if(b==null || d==null || w==null || d.Position==null || !ReferenceEquals(b.kernel,__instance))return;
        var a=d.Items;
        if(a==null)return;
        int[] sparse=d.Sparse;
        if(d.Size<0)
        {
            int count=0;
            for(int j=0;j<d.Limit;++j)
            {
                var item=Volatile.Read(ref a[j]);
                if(item is Excavator || item is Zipper || item is Sorter || item is Farm ||
                   item is TreePlanter || item is TreeHarvester)sparse[count++]=j;
            }
            d.Size=count;++d.Scans;
        }
        int i=0,n=d.Size,loops=0,x=0;
        bool started=false;
        long start=Stopwatch.GetTimestamp();
        while(i<n && !w.Stop)
        {
            int pos=d.Position();
            if(pos!=d.Begin)started=true;
            if(!started || pos<0)pos=0;
            int end=unchecked(pos+d.Span);
            if(sparse[i]>=end)
            {
                Thread.SpinWait(56);
                if((++loops&127)==0)
                {
                    if(Stopwatch.GetTimestamp()-start>Stopwatch.Frequency/10){++d.Timeout;break;}
                    Thread.Yield();
                }
                continue;
            }
            while(i<n && sparse[i]<pos){++d.Behind;++i;}
            while(i<n && sparse[i]<end)
            {
                var item=Volatile.Read(ref a[sparse[i++]]);
                if(item is Vehicle v)
                {
                    x^=TerrainRead.Drive(v)^FootprintRead(v,w,true);
                    var p=RawCache.Pos(v);
                    x^=TouchMap(p.X.RawValue>>10,p.Y.RawValue>>10,w);
                    if(item is Excavator e){x^=ExtraRead.Dig(e);++d.Dig;}
                    else if(item is TreeHarvester h){x^=ExtraRead.Cut(h);++d.Tree;}
                    else if(item is TreePlanter t){x^=ExtraRead.Sow(t);++d.Tree;}
                }
                else if(item is Farm f){x^=ExtraRead.Crop(f);++d.Farms;}
                else if(item is Zipper z)
                {
                    x^=ExtraRead.Split(z);++d.Zip;
                    if(Volatile.Read(ref ExtraRead.Z(z)) is ElectricityConsumer c)x^=ExtraRead.Power(c);
                }
                else if(item is Sorter s)
                {
                    x^=ExtraRead.Sort(s);++d.Zip;
                    if(Volatile.Read(ref ExtraRead.S(s)) is ElectricityConsumer c)x^=ExtraRead.Power(c);
                }
            }
        }
        d.Behind+=n-i;d.Unused=x;
    }
}
