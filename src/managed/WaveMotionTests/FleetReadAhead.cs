using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Entities.Static;
using Mafi.Core.PathFinding;
using Mafi.Core.PathFinding.Goals;
using Mafi.Core.Terrain;
using Mafi.Core.Vehicles;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.Trucks;
using Layers=Mafi.Collections.ReadonlyCollections.ReadOnlyArray<Mafi.Core.Terrain.TileMaterialLayers>;
using Dock=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Entities.Dynamic.Vehicle>;
using Jobs=Mafi.Collections.Queueue<Mafi.Core.Vehicles.Jobs.VehicleJob>;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Mask=Mafi.Numerics.UInt128;

// Standalone cache experiment. These reads cannot publish a game result or
// replace a vehicle guard. All numeric observations, including a torn pair of
// coordinates, disappear into an unobservable checksum. The only indirect
// accesses use managed references, null checks and checked array indices.
internal sealed partial class FleetBridge
{
    private sealed class CacheWalk
    {
        internal int Horizon;
        internal bool Parallel,All;
        internal int Touched,Behind,TimedOut;
        internal volatile bool Stop;
        internal volatile int Unused;
        internal int Width,Chunks;
        internal Option<Chunk>[]? Data;
        internal Mask[]? Rows;
        internal TileMaterialLayers[]? Tiles;
    }
    private CacheWalk? preload;
    private static class RawCache
    {
        internal static readonly AccessTools.FieldRef<Vehicle,Option<FuelTank>> Fuel=Field<Vehicle,Option<FuelTank>>("m_fuelTank");
        internal static readonly AccessTools.FieldRef<FuelTank,Duration> Remaining=Field<FuelTank,Duration>("m_remainingFuelDuration");
        internal static readonly AccessTools.FieldRef<Jobs,VehicleJob[]> Array=Field<Jobs,VehicleJob[]>("m_array");
        internal static readonly AccessTools.FieldRef<Jobs,int> Head=Field<Jobs,int>("m_head");
        internal static readonly AccessTools.FieldRef<Dock,RobustNavHelper> Nav=Field<Dock,RobustNavHelper>("m_navHelper");
        internal static readonly AccessTools.FieldRef<RobustNavHelper,bool> Started=Field<RobustNavHelper,bool>("m_navStarted");
        internal static readonly AccessTools.FieldRef<PathFindingEntity,Option<IVehicleGoalFull>> Goal=Field<PathFindingEntity,Option<IVehicleGoalFull>>("m_navGoal");
        internal static readonly AccessTools.FieldRef<StaticEntityVehicleGoal,Option<IStaticEntity>> Owner=
            Field<StaticEntityVehicleGoal,Option<IStaticEntity>>("<GoalStaticEntity>k__BackingField");
        internal static readonly AccessTools.FieldRef<Entity,EntityId> Id=Field<Entity,EntityId>("m_id");
        internal static readonly AccessTools.FieldRef<Vehicle,int> Hash=Field<Vehicle,int>("m_stateHash");
        internal static readonly AccessTools.FieldRef<DynamicGroundEntity,Tile2f> Pos=Field<DynamicGroundEntity,Tile2f>("m_groundPosition");
        internal static readonly AccessTools.FieldRef<VehicleJob,bool> Cancelled=Field<VehicleJob,bool>("<IsBeingCancelled>k__BackingField");
        internal static readonly AccessTools.FieldRef<ClearancePathabilityProvider,Mask[]> Bits=Field<ClearancePathabilityProvider,Mask[]>("m_chunkPfData");
        internal static readonly AccessTools.StructFieldRef<Layers,TileMaterialLayers[]> Body=
            AccessTools.StructFieldRefAccess<Layers,TileMaterialLayers[]>("m_array");
        internal static readonly AccessTools.FieldRef<Chunk,bool> Live=Field<Chunk,bool>("m_isAdoptedBySim");
    }
    internal static void InstallReadAhead(Harmony h,int horizon=4,bool parallel=true,bool all=true)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline first");
        if(b.preload!=null || b.runner!=0 || b.readPhase!=null || horizon<1 || horizon>64)
            throw new InvalidOperationException("ReadAhead needs the ordered timeline");
        var raw=RawCache.Bits;
        if(raw==null)throw new NotSupportedException();
        foreach(string name in new[]{"get_TileLayersData","get_TerrainWidth","get_Chunk8PerWidth"})
            if(Harmony.GetPatchInfo(RouteMethod(typeof(TerrainManager),name))?.Owners.Count>0)
                throw new NotSupportedException("Modified terrain "+name);
        b.preload=new CacheWalk{Horizon=horizon,Parallel=parallel,All=all};
        h.Patch(RouteMethod(RouteB,nameof(Gather)),prefix:new HarmonyMethod(RouteB,nameof(WarmBegin)));
        if(parallel)
        {
            h.Patch(RouteMethod(typeof(CurrentFleet),"Range"),postfix:new HarmonyMethod(RouteB,nameof(WarmWorker)));
            h.Patch(RouteMethod(typeof(CurrentFleet),"Join"),prefix:new HarmonyMethod(RouteB,nameof(WarmStop)));
        }
        else h.Patch(RouteMethod(RouteT,"SimUpdateInternal"),prefix:new HarmonyMethod(RouteB,nameof(WarmLocal)));
    }
    internal static string ReadAheadReport()
    {
        var w=timeline?.preload;
        return w==null?"walk_mode=0":$"walk_mode={(w.Parallel?2:1)} walk_size={w.Horizon} walk_loaded={w.Touched} walk_skip={w.Behind} walk_timeout={w.TimedOut}";
    }
    private static void WarmBegin(FleetBridge __instance)
    {
        var b=__instance;
        var w=b.preload;
        if(w==null || !ReferenceEquals(timeline,b))return;
        b.used=0;
        w.Data=null;w.Rows=null;w.Tiles=null;
        if(w.All && b.count>0 && b.trucks[0].PathabilityProvider is ClearancePathabilityProvider grid)
        {
            var t=grid.TerrainManager;
            if(t!=null)
            {
                w.Width=t.TerrainWidth;
                w.Chunks=t.Chunk8PerWidth;
                var layers=t.TileLayersData;
                w.Tiles=RawCache.Body(ref layers);
                w.Rows=RawCache.Bits(grid);
                w.Data=Data(grid);
            }
        }
        w.Stop=false;
    }
    private static void WarmStop(CurrentFleet __instance)
    {
        var b=timeline;
        if(b?.preload!=null && ReferenceEquals(b.kernel,__instance))b.preload.Stop=true;
    }
    private static void WarmWorker(CurrentFleet __instance,int lane)
    {
        if(lane!=1)return;
        var b=timeline;
        var w=b?.preload;
        if(b==null || w==null || !ReferenceEquals(b.kernel,__instance) || !w.Parallel)return;
        int n=b.count,i=0,sum=0,reads=0,loops=0;
        long begin=Stopwatch.GetTimestamp();
        while(i<n && !w.Stop)
        {
            int progress=Volatile.Read(ref b.used);
            if(i<progress)i=progress;
            int end=Math.Min(n,progress+w.Horizon);
            if(i<end)
            {
                while(i<end)
                {
                    sum^=TouchCache(b.trucks[i++],w);
                    ++reads;
                }
                loops=0;
            }
            else
            {
                Thread.SpinWait(64);
                if((++loops&127)==0)
                {
                    if(Stopwatch.GetTimestamp()-begin>Stopwatch.Frequency/10){++w.TimedOut;break;}
                    Thread.Yield();
                }
            }
        }
        w.Unused=sum;
        w.Touched+=reads;
        w.Behind+=n-reads;
    }
    private static void WarmLocal()
    {
        var b=active;
        var w=b?.preload;
        if(b==null || w==null || w.Parallel || w.Stop)return;
        int row=b.used+w.Horizon;
        if(row>=b.count)return;
        w.Unused=TouchCache(b.trucks[row],w);
        ++w.Touched;
    }
    private static int TouchCache(Truck truck,CacheWalk w)
    {
        if(truck==null)return 0;
        int x=RawCache.Id(truck).Value^RawCache.Hash(truck);
        var motor=Volatile.Read(ref Motor(truck));
        var wheel=Volatile.Read(ref Steering(truck));
        if(motor!=null)x^=Max(motor).RawValue;
        if(wheel!=null)x^=Max(wheel).RawValue;
        var fuel=RawCache.Fuel(truck).Value;
        if(fuel!=null)x^=RawCache.Remaining(fuel).Ticks;
        var seq=Volatile.Read(ref RouteJobs(truck));
        if(seq!=null)
        {
            var q=Volatile.Read(ref RouteQueue(seq));
            if(q!=null)
            {
                var items=Volatile.Read(ref RawCache.Array(q));
                var first=Volatile.Read(ref RawCache.Head(q));
                if(items!=null && (uint)first<(uint)items.Length)
                {
                    var j=Volatile.Read(ref items[first]);
                    if(j!=null && RawCache.Cancelled(j))++x;
                    if(j is Dock d)
                    {
                        var nav=Volatile.Read(ref RawCache.Nav(d));
                        if(nav!=null && RawCache.Started(nav))++x;
                    }
                }
            }
        }
        if(RawCache.Goal(truck).Value is StaticEntityVehicleGoal goal &&
           RawCache.Owner(goal).Value is Entity station)x^=RawCache.Id(station).Value;
        if(!w.All)return x;
        var a=RawCache.Pos(truck);
        int u=a.X.RawValue>>10,v=a.Y.RawValue>>10;
        int hit=unchecked(v*w.Width+u);
        var tiles=w.Tiles;
        if(tiles!=null)
        {
            if((uint)hit<(uint)tiles.Length)x^=tiles[hit].Count;
            int up=unchecked(hit+w.Width),down=unchecked(hit-w.Width);
            if((uint)up<(uint)tiles.Length)x^=tiles[up].Count;
            if((uint)down<(uint)tiles.Length)x^=tiles[down].Count;
        }
        var next=RawTarget(truck);
        return x^TouchMap(u,v,w)^TouchMap(next.X,next.Y,w);
    }
    private static int TouchMap(int u,int v,CacheWalk w)
    {
        int i=unchecked((v>>3)*w.Chunks+(u>>3));
        var data=w.Data;
        var masks=w.Rows;
        if(data==null || masks==null || (uint)i>=(uint)data.Length || i>=masks.Length/12)return 0;
        var chunk=data[i].Value;
        int x=chunk!=null && RawCache.Live(chunk)?1:0;
        return x^unchecked((int)masks[i*12+(v&7)].ValueLow);
    }
}
