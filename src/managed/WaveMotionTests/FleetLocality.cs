using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.PathFinding;
using Mafi.Core.Terrain;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.Trucks;
using Roster=Mafi.Collections.LystMutableDuringIter<Mafi.Core.Entities.IEntityWithSimUpdate>;
using Dock=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Entities.Dynamic.Vehicle>;
using Line=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Vehicles.Trucks.Truck>;
using Jobs=Mafi.Collections.Queueue<Mafi.Core.Vehicles.Jobs.VehicleJob>;

// Read-only cache warmers. No game method, virtual dispatch, unmanaged
// address or collection iterator runs here. A missing or recently moved
// object merely results in a cold load at its ordinary simulation slot.
internal sealed partial class FleetBridge
{
    private sealed class Locality
    {
        internal int Mode,LookAhead,Initial;
        internal int Trucks,World,Machines,Stores,Expired,Frames;
        internal IEntityWithSimUpdate[]? Items;
        internal int Limit;
        internal TileSurfaceData[]? Surfaces;
        internal ushort[]? Flags;
        internal volatile int Discard;
        internal Func<int>? Position;
    }
    private Locality? locality;
    internal static string LocalityReport()
    {
        var s=timeline?.locality;
        return s==null?"loc_mode=0":$"loc_mode={s.Mode} loc_trucks={s.Trucks} loc_frames={s.Frames} loc_world={s.World} "+
            $"loc_machines={s.Machines} loc_stores={s.Stores} loc_expired={s.Expired}";
    }
    internal static void InstallLocality(Harmony h,int mode=3,int span=48)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline first");
        if(b.runner!=0 || b.locality!=null || b.preload==null || !b.preload.Parallel || !b.preload.All ||
           mode<1 || mode>3 || span<4 || span>512)
            throw new NotSupportedException("Locality needs parallel ReadAhead");
        var s=new Locality{Mode=mode,LookAhead=span};
        if((mode&1)!=0)ReadMap.Build();
        if((mode&2)!=0)
        {
            ReadRoster.Build();
            var plant=RouteB.Assembly.GetType("CoISimProfiler.Plant",true)!;
            var ordinal=RouteField(plant,"pos");
            if(!ordinal.IsStatic || ordinal.FieldType!=typeof(int))throw new NotSupportedException("Plant cursor");
            var cursor=new DynamicMethod("CSL_RosterCursor",typeof(int),Type.EmptyTypes,RouteB,true);
            var il=cursor.GetILGenerator();
            il.Emit(OpCodes.Volatile);il.Emit(OpCodes.Ldsfld,ordinal);il.Emit(OpCodes.Ret);
            s.Position=(Func<int>)cursor.CreateDelegate(typeof(Func<int>));
        }
        b.locality=s;
        h.Patch(RouteMethod(typeof(EntitiesManager),"simUpdate"),
            prefix:new HarmonyMethod(RouteB,nameof(PrepareLocality)){priority=Priority.First});
        if((mode&1)!=0)h.Patch(RouteMethod(RouteB,nameof(TouchCache)),postfix:new HarmonyMethod(RouteB,nameof(WarmRelations)));
        if((mode&2)!=0)h.Patch(RouteMethod(typeof(CurrentFleet),"Range"),postfix:new HarmonyMethod(RouteB,nameof(WarmRoster)));
    }
    private static void PrepareLocality(Roster ___m_entitiesWithSimUpdate)
    {
        var b=timeline;
        var s=b?.locality;
        if(s==null || b==null || b.runner!=0)return;
        ++s.Frames;
        if((s.Mode&1)!=0 && b.count>0 && b.trucks[0].PathabilityProvider is ClearancePathabilityProvider grid)
        {
            var t=grid.TerrainManager;
            if(t!=null){s.Surfaces=ReadMap.Surfaces(t);s.Flags=ReadMap.Flags(t);}
        }
        if((s.Mode&2)!=0)
        {
            s.Items=ReadRoster.Items(___m_entitiesWithSimUpdate);
            s.Limit=Math.Min(s.Items?.Length??0,___m_entitiesWithSimUpdate.Count);
            s.Initial=s.Position!();
        }
    }

    // Each path starts from the same live typed object. Every reference
    // loaded once is checked for null. Every requested element must still
    // exist in the very same array that was checked.
    private static Func<T,int> CompileReads<T>(params string[] paths) where T:class
    {
        var dm=new DynamicMethod("CSL_Touch_"+typeof(T).Name,typeof(int),new[]{typeof(T)},RouteB,true);
        var il=dm.GetILGenerator();var sum=il.DeclareLocal(typeof(int));
        il.Emit(OpCodes.Ldc_I4_0);il.Emit(OpCodes.Stloc,sum);
        foreach(string path in paths)
        {
            var next=il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            var type=typeof(T);
            foreach(string key in path.Split('/'))
            {
                if(!type.IsValueType)
                {
                    var ok=il.DefineLabel();
                    il.Emit(OpCodes.Dup);il.Emit(OpCodes.Brtrue,ok);il.Emit(OpCodes.Pop);il.Emit(OpCodes.Br,next);
                    il.MarkLabel(ok);
                }
                if(key.StartsWith("@",StringComparison.Ordinal))
                {
                    int i=int.Parse(key.Substring(1));
                    var et=type.GetElementType()??throw new NotSupportedException("Expected array in "+path);
                    if(i<0 || !type.IsArray || et.IsValueType)throw new NotSupportedException("Invalid array access");
                    var ok=il.DefineLabel();
                    il.Emit(OpCodes.Dup);il.Emit(OpCodes.Ldlen);il.Emit(OpCodes.Conv_I4);il.Emit(OpCodes.Ldc_I4,i);
                    il.Emit(OpCodes.Bgt_Un,ok);il.Emit(OpCodes.Pop);il.Emit(OpCodes.Br,next);il.MarkLabel(ok);
                    il.Emit(OpCodes.Ldc_I4,i);il.Emit(OpCodes.Ldelem_Ref);type=et;
                }
                else
                {
                    var f=RouteField(type,key);type=f.FieldType;
                    if(f.IsStatic || type.IsPointer)throw new NotSupportedException("Invalid field in "+path);
                    bool scalar=type.IsPrimitive || type.IsEnum;
                    if(!type.IsValueType || scalar)il.Emit(OpCodes.Volatile);
                    il.Emit(type.IsValueType && !scalar?OpCodes.Ldflda:OpCodes.Ldfld,f);
                }
            }
            if(!type.IsPrimitive && !type.IsEnum)throw new NotSupportedException("Missing scalar in "+path);
            il.Emit(OpCodes.Conv_I4);il.Emit(OpCodes.Ldloc,sum);il.Emit(OpCodes.Xor);il.Emit(OpCodes.Stloc,sum);
            il.MarkLabel(next);
        }
        il.Emit(OpCodes.Ldloc,sum);il.Emit(OpCodes.Ret);
        return (Func<T,int>)dm.CreateDelegate(typeof(Func<T,int>));
    }

    private static class ReadMap
    {
        internal static readonly Func<Truck,int> Cab=CompileReads<Truck>(
            "m_productivityCounter/m_lastMonthCounter","<IsDumping>k__BackingField","m_timeSinceEngineIdle/Ticks",
            "m_currentRoadSegmentIndex","m_driveBackwards","<IsDriving>k__BackingField","m_doNotSlowDownForObstacles",
            "<LastValidPosition>k__BackingField/X","m_approachingRoad","m_unstuckFailed","<PfState>k__BackingField",
            "<PfTask>k__BackingField/<IsFinished>k__BackingField","m_pathCheckTile/Y","m_isHeightComputed",
            "<NavigationFailedStreak>k__BackingField","Prototype/DrivingData/CanTurnInPlace",
            "m_fuelTank/Value/m_pollutionDuration/Ticks");
        internal static readonly Func<Dock,int> Freight=CompileReads<Dock>("m_isTrueJob","m_navHelper/m_navStarted",
            "m_navHelper/<IsNavigating>k__BackingField","m_queueRegistrationState","m_navigateClosebyIsSufficient");
        internal static readonly Func<Line,int> Delivery=CompileReads<Line>("m_isTrueJob","m_navHelper/m_navStarted",
            "m_navHelper/<IsNavigating>k__BackingField","m_queueRegistrationState","m_navigateClosebyIsSufficient");
        internal static readonly AccessTools.StructFieldRef<Mafi.Collections.LystStruct<Tile2i>,Tile2i[]> Nodes=
            AccessTools.StructFieldRefAccess<Mafi.Collections.LystStruct<Tile2i>,Tile2i[]>("m_items");
        internal static readonly AccessTools.StructFieldRef<Mafi.Collections.LystStruct<Tile2i>,int> Count=
            AccessTools.StructFieldRefAccess<Mafi.Collections.LystStruct<Tile2i>,int>("<Count>k__BackingField");
        internal static readonly Func<TerrainManager,TileSurfaceData[]> Surfaces=TerrainRows<TileSurfaceData>("Surfaces");
        internal static readonly Func<TerrainManager,ushort[]> Flags=TerrainRows<ushort>("Flags");
        private static Func<TerrainManager,T[]> TerrainRows<T>(string field)
        {
            var t=typeof(TerrainManager);var data=RouteField(t,"m_data");
            var array=RouteField(data.FieldType,field);
            if(array.FieldType!=typeof(T[]))throw new NotSupportedException(field);
            var dm=new DynamicMethod("CSL_Ahead_"+field,typeof(T[]),new[]{t},RouteB,true);
            var il=dm.GetILGenerator();il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Ldflda,data);
            il.Emit(OpCodes.Ldfld,array);il.Emit(OpCodes.Ret);
            return (Func<TerrainManager,T[]>)dm.CreateDelegate(typeof(Func<TerrainManager,T[]>));
        }
        internal static void Build()
        {
            if(Cab==null || Nodes==null || Count==null || Freight==null || Delivery==null)
                throw new NotSupportedException("Missing vehicle readers");
        }
    }

    private static void WarmRelations(Truck truck,CacheWalk w,ref int __result)
    {
        var s=timeline?.locality;
        if(s==null || truck==null)return;
        int x=ReadMap.Cab(truck);
        var p=RawCache.Pos(truck);
        int u=p.X.RawValue>>10,v=p.Y.RawValue>>10;
        int tile=unchecked(u+v*w.Width);
        var surface=s.Surfaces;
        if(surface!=null && (uint)tile<(uint)surface.Length)x^=surface[tile].RawValue;
        var flags=s.Flags;
        if(flags!=null && (uint)tile<(uint)flags.Length)x^=flags[tile];
        var seg=Segment(truck).Value;
        if(seg!=null)
        {
            ref var list=ref seg.PathRawReversed;
            var nodes=Volatile.Read(ref ReadMap.Nodes(ref list));
            int n=Volatile.Read(ref ReadMap.Count(ref list));
            if(nodes!=null && (uint)n<=(uint)nodes.Length)
            {
                for(int i=1;i<=3 && i<=n;++i)
                {
                    var a=nodes[n-i];
                    x^=TouchMap(a.X,a.Y,w);
                }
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
                    var current=Volatile.Read(ref jobs[i]);
                    if(current is Dock dock)x^=ReadMap.Freight(dock);
                    else if(current is Line line)x^=ReadMap.Delivery(line);
                }
            }
        }
        ++s.Trucks;
        __result^=x;
    }

    private static class ReadRoster
    {
        internal static readonly AccessTools.FieldRef<Roster,IEntityWithSimUpdate[]> Items=Field<Roster,IEntityWithSimUpdate[]>("m_items");
        internal static readonly Func<Machine,int> Work=CompileReads<Machine>("m_assignedRecipesCount","m_inputPortsCount",
            "m_hasNoNeedToSearchForRecipe","m_recipeResult/DurationDone/Ticks","m_productivityCounter/m_lastMonthCounter",
            "m_inputBuffers/m_items/@0/<Quantity>k__BackingField/Value",
            "m_inputBuffers/m_items/@1/<Quantity>k__BackingField/Value",
            "m_outputBuffers/m_items/@0/<Quantity>k__BackingField/Value",
            "m_outputBuffers/m_items/@0/m_prevUsedPort","m_outputBuffers/m_items/@1/m_prevUsedPort");
        internal static readonly Func<StorageBase,int> Store=CompileReads<StorageBase>("m_lastUsedPortIndex",
            "<Buffer>k__BackingField/Value/<Quantity>k__BackingField/Value","m_transferLimitUsed/Value");
        internal static void Build()
        {
            if(Items==null || Work==null || Store==null)throw new NotSupportedException("Missing roster readers");
        }
    }
    private static void WarmRoster(CurrentFleet __instance,int lane)
    {
        if(lane!=2)return;
        var b=timeline;var w=b?.preload;var s=b?.locality;
        if(b==null || s==null || w==null || !ReferenceEquals(__instance,b.kernel))return;
        var items=s.Items;
        if(items==null || s.Position==null)return;
        int i=0,n=s.Limit,look=s.LookAhead,last=s.Initial;
        int mix=0,machine=0,store=0,world=0,loops=0;
        bool changed=false;
        long start=Stopwatch.GetTimestamp();
        while(i<n && !w.Stop)
        {
            int pos=s.Position();
            if(pos!=last)changed=true;
            int end=changed?Math.Min(n,pos+look):Math.Min(n,look);
            if(i<end)
            {
                if(i<pos && changed)i=pos;
                while(i<end)
                {
                    var item=Volatile.Read(ref items[i++]);
                    if(item is Machine m){mix^=ReadRoster.Work(m);++machine;}
                    else if(item is StorageBase a){mix^=ReadRoster.Store(a);++store;}
                    else if(item is Entity v)mix^=RawCache.Id(v).Value;
                    ++world;
                }
                loops=0;
            }
            else
            {
                Thread.SpinWait(64);
                if((++loops&127)==0)
                {
                    if(Stopwatch.GetTimestamp()-start>Stopwatch.Frequency/10){++s.Expired;break;}
                    Thread.Yield();
                }
            }
        }
        s.World+=world;s.Machines+=machine;s.Stores+=store;s.Discard=mix;
    }
}
