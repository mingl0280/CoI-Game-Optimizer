using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using CoISimProfiler;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.PathFinding;
using Mafi.Core.Vehicles.Trucks;

// Optional hook adapter. The previous pass supplies references only, as an
// efficient way of finding vehicles in an otherwise enormous mixed roster.
// Every position, target, path and tuning read belongs to this step. Newly
// spawned and reordered entities can still use the ordinary update in place.
internal sealed partial class FleetBridge
{
    private Truck[]? observed;
    private int[]? index;
    private int used,runner;
    private long beginWorld;
    private static FleetBridge? timeline;
    internal int New,Reordered,Overflow,Frames;
    internal static string Report()
    {
        var p=timeline;
        if(p==null)return "lane_frames=0";
        double ms=1000.0/Stopwatch.Frequency;
        return $"lane_frames={p.Frames} lane_rows={p.Gathered} lane_used={p.Applied} lane_blocked={p.Occupied} "+
            $"lane_pop={p.Replans} lane_late={p.Missed} lane_stale={p.Stale} lane_dirty={p.Dirty} "+
            $"lane_new={p.New} lane_reordered={p.Reordered} lane_full={p.Overflow} lane_other={p.Remaining} "+
            $"lane_read_ms={ms*p.ReadTicks:F4} lane_barrier_ms={ms*p.WorkerTicks:F4}";
    }
    internal static void ResetTimeline()
    {
        var t=timeline;
        if(t==null)return;
        if(t.runner!=0)throw new InvalidOperationException("timeline still active");
        timeline=null;
        t.Dispose();
    }

    internal static FleetBridge InstallTimeline(Harmony h,int lanes=3,int capacity=4096)
    {
        if(timeline!=null || lanes<2 || lanes>8 || capacity<8 || capacity>65536)
            throw new ArgumentException("invalid fleet configuration");
        if(typeof(DrivingEntity).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))
            throw new NotSupportedException("fleet timeline b640 only");
        static void Require(Type type,params string[] names)
        {
            foreach(var name in names)
            {
                var methods=AccessTools.GetDeclaredMethods(type).Where(m=>m.Name==name).ToList();
                if(methods.Count==0)throw new MissingMethodException(type.Name,name);
                foreach(var method in methods)
                {
                    var patches=Harmony.GetPatchInfo(method);
                    if(patches==null || patches.Owners.Count==0)continue;
                    if(patches.Prefixes.Count!=0 || patches.Postfixes.Count!=0 || patches.Finalizers.Count!=0 ||
                       patches.Transpilers.Any(p=>p.PatchMethod.DeclaringType!=typeof(WaveMotion)))
                        throw new NotSupportedException("foreign patch on "+type.Name+"."+name);
                }
            }
        }
        Require(typeof(DrivingEntity),"SimUpdateInternal","handleState","handleDrivingForwards","get_DrivingData",
            "get_Speed","get_SteeringAngle","isTargetUnreachable","steerTowardsGoal","steerTowards",
            "getRequiredSteeringAngleFor","get_DistanceToFullStop","canDriveForwards","PerformMoveStep",
            "getRelativeTurnCenter","get_IsDrivingOnRoad","get_IsInRoadHeightTransition","get_IsDriving");
        Require(typeof(SmoothDriver),"StartUpdate","SetSpeed","KeepSpeed","EstMaxSpeedTo","get_Speed",
            "get_AccelerationPercent","ComputeDistanceToFullStop");
        Require(typeof(DynamicGroundEntity),"get_Direction","set_Direction","get_Position2f","SetGroundPosition");
        Require(typeof(ClearancePathabilityProvider),"IsTileFullyPathable","IsTilePathable",
            "TryGetChunkIndexIfNotOffLimits","GetOrCreateChunkAt","ExtractClearanceFromMask");
        Require(typeof(ClearancePathabilityProvider.DataChunk),"IsTilePathable","EnsureNotDirty","get_IsAdoptedBySim",
            "get_IsDirty","get_IsDirtyForSim");
        if(AccessTools.Method(typeof(Truck),"PerformMoveStep").DeclaringType!=typeof(DrivingEntity) ||
           AccessTools.Method(typeof(Truck),"get_Speed").DeclaringType!=typeof(DrivingEntity))
            throw new NotSupportedException("unexpected Truck override");
        var t=new FleetBridge(new Truck[capacity],lanes,true,true);
        timeline=t;
        try
        {
            int size=1;
            while(size<capacity*4)size*=2;
            t.count=0;
            t.index=new int[size];
            t.observed=new Truck[capacity];
            // Force any lazy numerical tables on the calling thread.
            var z=RelTile2f.Zero;
            _=WaveMotion.Spin(ref z,AngleDegrees1f.Zero);
            Install(h);
            h.Patch(AccessTools.DeclaredMethod(typeof(EntitiesManager),"simUpdate"),
                prefix:new HarmonyMethod(typeof(FleetBridge),nameof(Open)){priority=Priority.Last},
                finalizer:new HarmonyMethod(typeof(FleetBridge),nameof(Close)){priority=Priority.First});
            return t;
        }
        catch
        {
            ResetTimeline();
            h.Unpatch(AccessTools.DeclaredMethod(typeof(DrivingEntity),"SimUpdateInternal"),
                AccessTools.DeclaredMethod(typeof(FleetBridge),nameof(Patch)));
            throw;
        }
    }
    private static void Open(out bool __state)
    {
        var t=timeline;
        __state=false;
        if(t==null || active!=null || Interlocked.CompareExchange(ref t.runner,1,0)!=0)return;
        try
        {
            long start=Stopwatch.GetTimestamp();
            int n=t.Gather();
            long read=Stopwatch.GetTimestamp();
            t.kernel.Begin(n);
            t.beginWorld=Stopwatch.GetTimestamp();
            t.ReadTicks+=read-start;
            t.WorkerTicks+=t.beginWorld-read;
            t.used=0;
            active=t;
            __state=true;
        }
        catch
        {
            Volatile.Write(ref t.runner,0);
            throw;
        }
    }
    private bool Observe(DrivingEntity entity)
    {
        if(entity.GetType()!=typeof(Truck))return false;
        var t=(Truck)entity;
        if(used==trucks.Length){Overflow++;return false;}
        int row=used;
        observed![used++]=t;
        if(row>=count || !ReferenceEquals(t,trucks[row]))
        {
            row=index![t.Id.Value&(index.Length-1)];
            if(row>=count || !ReferenceEquals(t,trucks[row])){New++;return false;}
            Reordered++;
        }
        int slot=slots[row];
        if(slot<0)return false;
        slots[row]=-1;
        return Commit(t,slot);
    }
    private static void Close(bool __state)
    {
        if(!__state)return;
        var t=active!;
        active=null;
        long endWorld=Stopwatch.GetTimestamp();
        try
        {
            t.kernel.Join();
            Array.Clear(t.trucks,0,t.count);
            var swap=t.observed!;
            t.observed=t.trucks;
            t.trucks=swap;
            t.count=t.used;
            t.WorldTicks+=endWorld-t.beginWorld;
            t.WorkerTicks+=Stopwatch.GetTimestamp()-endWorld;
            ++t.Frames;
        }
        finally{Volatile.Write(ref t.runner,0);}
    }
}
