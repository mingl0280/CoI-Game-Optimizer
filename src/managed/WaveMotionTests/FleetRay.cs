using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using CoISimProfiler;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.PathFinding;
using Mafi.Core.Vehicles.Trucks;
using Mafi.Numerics;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Grid=Mafi.Core.PathFinding.ClearancePathabilityProvider;
using Mask=Mafi.Numerics.UInt128;

// At publication both end poses are ready. A rolling worker now solves
// path coverage, the forward obstacle branch and the previous-tile test
// for each truck just ahead of the ordered world cursor. Only the worker
// writes a row. The world can inspect it solely after exact publication.
// No worker calls into game controllers, events, adoption, recomputation
// or map mutation. A missed row never causes the world thread to wait.
internal sealed partial class FleetBridge
{
    private sealed class Rays
    {
        internal readonly int Mode,Horizon;
        internal readonly Ray[] Rows;
        internal readonly WaveMotion.Strip?[] Plans;
        internal int Changed;
        internal Grid? Map;
        internal int Timeout,Behind;
        internal int Version,Writers,Prepared,Published,Interrupted,Expired,Late;
        internal int PathTests,PathHits,OldTests,OldHits,ProbeTests,ProbeHits,Checks,Errors;
        internal Rays(int n,int mode,int ahead){Rows=new Ray[n];Plans=new WaveMotion.Strip?[n];Mode=mode;Horizon=ahead;}
    }
    private struct Ray
    {
        internal Truck? Vehicle;
        internal int Version,Published;
        internal Tile2i A,B,C,D,Before,Probe;
        internal Mask Size,Point;
        internal int Waypoints;
        internal bool Path,Old,Forward,Open;
    }
    private Rays? rays;
    internal static string RayReport()
    {
        var r=timeline?.rays;
        return r==null?"ray_mode=0":$"ray_mode={r.Mode} ray_ahead={r.Horizon} ray_behind={r.Behind} ray_timeout={r.Timeout} "+
            $"ray_version={r.Version} ray_writers={r.Writers} ray_changed={r.Changed} "+
            $"ray_prepare={r.Prepared} ray_publish={r.Published} ray_interrupt={r.Interrupted} ray_expired={r.Expired} ray_late={r.Late} "+
            $"ray_path={r.PathHits} ray_path_n={r.PathTests} ray_old={r.OldHits} ray_old_n={r.OldTests} "+
            $"ray_probe={r.ProbeHits} ray_probe_n={r.ProbeTests} ray_checks={r.Checks} ray_mismatch={r.Errors}";
    }
    internal static void InstallRay(Harmony h,int mode=1,int ahead=10)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline first");
        if(b.runner!=0 || b.rays!=null || b.through==null || b.final==null || b.preload==null || ahead<0 || ahead>128 ||
           !b.preload.All || !b.preload.Parallel || !WaveMotion.StrideRoutes() || mode<1 || mode>2 ||
           !RouteField(typeof(Grid),"m_data").IsInitOnly || !RouteField(typeof(Grid),"m_chunkPfData").IsInitOnly)
            throw new NotSupportedException("Ray requires ReadAhead, Final and Through");
        var mask=(Mask)RouteField(typeof(Grid),"TILE_DATA_MASK").GetValue(null)!;
        if(mask.ValueHigh!=0 || mask.ValueLow!=1023)throw new NotSupportedException("Unexpected tile width");
        var steps=new List<MethodInfo>();
        void Guard(Type type,string name,int size)
        {
            var op=AccessTools.DeclaredMethod(type,name);
            if(op?.GetMethodBody()?.GetILAsByteArray()?.Length!=size || Harmony.GetPatchInfo(op)?.Owners.Count>0)
                throw new NotSupportedException("Unknown grid writer "+name);
            steps.Add(op);
        }
        // The b640 module-wide writer audit is in FleetRayAudit. Grid mask
        // stores are reached from these six routines, including overlap
        // halo updates. The remaining calls cover data removal, creation,
        // adjacency replacement and every clean -> dirty transition.
        Guard(typeof(Grid),"connectNeighbors",1207);
        // Some alternate batch configurations replace dirty-bit writers
        // inside this call. Decline those configurations as well.
        Guard(typeof(Grid),"onHeightChangedBatch",235);
        Guard(typeof(Grid),"createAndConnectChunkAt",99);
        Guard(typeof(Grid),"ClearAllData",40);
        Guard(typeof(Chunk),"RecomputeCoreData",215);
        Guard(typeof(Chunk),"RecomputeAllData",217);
        Guard(typeof(Chunk),"updatePathabilityInternal",97);
        Guard(typeof(Chunk),"updateHeightClearanceInternal",97);
        Guard(typeof(Chunk),"updateSteepnessInternal",97);
        Guard(typeof(Chunk),"MarkPathabilityDirty",74);
        Guard(typeof(Chunk),"MarkPathabilityDirtyAll_NoOverlapCheck",22);
        Guard(typeof(Chunk),"MarkSteepnessDirtyBitOnly",79);
        Guard(typeof(Chunk),"MarkHeightClearanceDirtyBitOnly",79);
        Guard(typeof(Chunk),"MarkSteepnessDirty",74);
        Guard(typeof(Chunk),"MarkHeightClearanceDirty",74);
        Guard(typeof(Chunk),"markPfDataDirty",185);
        foreach(var op in steps)
            h.Patch(op,prefix:new HarmonyMethod(RouteB,nameof(RayWrite)),postfix:new HarmonyMethod(RouteB,nameof(RayDone)));
        b.rays=new Rays(b.trucks.Length,mode,ahead);
        h.Patch(RouteMethod(RouteB,nameof(Gather)),postfix:new HarmonyMethod(RouteB,nameof(RayBegin)));
        if(ahead==0)h.Patch(RouteMethod(RouteB,nameof(TouchCache)),postfix:new HarmonyMethod(RouteB,nameof(RayAhead)));
        else h.Patch(RouteMethod(typeof(CurrentFleet),"Range"),postfix:new HarmonyMethod(RouteB,nameof(RayWalk)));
        h.Patch(RouteMethod(RouteB,nameof(ThroughStep)),
            transpiler:new HarmonyMethod(RouteB,nameof(RayCalls)){priority=Priority.Last-350});
    }
    // Nested recomputation must never publish an even version while an
    // outer writer is active. An exceptional exit without the postfix
    // leaves this optimization disabled until the owner is uninstalled.
    private static void RayWrite(out Rays? __state)
    {
        var r=__state=timeline?.rays;
        if(r!=null)Interlocked.Increment(ref r.Writers);
    }
    private static void RayDone(Rays? __state)
    {
        if(__state==null)return;
        Interlocked.Increment(ref __state.Version);
        Interlocked.Decrement(ref __state.Writers);
    }
    private static IEnumerable<CodeInstruction> RayCalls(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        if(!c.Any(op=>(op.opcode==OpCodes.Ldflda || op.opcode==OpCodes.Ldfld) && (op.operand as FieldInfo)?.Name=="m_speedDriver"))return c;
        void Replace(Type source,string name,string target)
        {
            var from=RouteMethod(source,name);
            var site=c.Single(op=>op.Calls(from));
            site.opcode=OpCodes.Call;site.operand=RouteMethod(RouteB,target);
        }
        Replace(typeof(WaveMotion),"Corridor",nameof(RayPath));
        Replace(typeof(WaveMotion),"ProveOld",nameof(RayOld));
        Replace(typeof(Grid),"IsTileFullyPathable",nameof(RayForward));
        return c;
    }

    private static void RayBegin(FleetBridge __instance)
    {
        var b=__instance;
        var r=b.rays;
        if(r==null || b.preload==null)return;
        var w=b.preload;
        r.Map=null;
        if(b.count>0 && WaveMotion.RayOwner() && b.trucks[0].PathabilityProvider is Grid g && g.GetType()==typeof(Grid) &&
           ReferenceEquals(w.Data,Data(g)) && ReferenceEquals(w.Rows,RawCache.Bits(g)) &&
           w.Chunks==g.TerrainManager.Chunk8PerWidth)r.Map=g;
    }
    private static void RayWalk(CurrentFleet __instance,int lane)
    {
        if(lane!=2)return;
        var b=timeline;
        var r=b?.rays;
        var w=b?.preload;
        if(b==null || r==null || w==null || r.Map==null || !ReferenceEquals(b.kernel,__instance))return;
        int n=b.count,i=0,wait=0;
        while(i<n && !w.Stop)
        {
            int x=Volatile.Read(ref b.used);
            if(i<x){r.Behind+=x-i;i=x;}
            int end=Math.Min(n,x+r.Horizon);
            if(i>=end)
            {
                Thread.SpinWait(48);
                if((++wait&255)==0)
                {
                    if(wait>65536){++r.Timeout;break;}
                    Thread.Yield();
                }
                continue;
            }
            wait=0;
            while(i<end)
            {
                CollectRay(b,r,w,b.trucks[i],i);
                ++i;
            }
        }
    }
    // A worker owns one candidate for this roster ordinal until Join.
    // The truck may already have advanced. Read path pointers separately
    // and bound all indexing against the captured managed arrays. Torn
    // numeric targets can only produce a different key at admission.
    private static void RayAhead(Truck truck,CacheWalk w)
    {
        var b=timeline;
        var r=b?.rays;
        if(b==null || r==null || r.Map==null || w.Stop || truck==null)return;
        int rank=b.index![RawCache.Id(truck).Value&(b.index.Length-1)];
        if((uint)rank>=(uint)b.count || !ReferenceEquals(truck,b.trucks[rank]))return;
        CollectRay(b,r,w,truck,rank);
    }
    private static void CollectRay(FleetBridge b,Rays r,CacheWalk w,Truck truck,int rank)
    {
        if(truck==null || w.Data==null || w.Rows==null || w.Chunks<=0 ||
           w.Rows.Length/12<w.Data.Length || Volatile.Read(ref r.Errors)!=0)return;
        int slot=Volatile.Read(ref b.slots[rank]);
        if(slot<0 || !b.kernel.IsDone(slot))return;
        ref var action=ref b.kernel.Outputs[slot];
        if(!action.Ready)return;
        var seg=Segment(truck).Value;
        if(seg==null || seg.GetType()!=typeof(VehicleTerrainPathSegment))return;
        int epoch=b.Frames+1;
        ref var row=ref r.Rows[rank];
        if(Volatile.Read(ref row.Published)==epoch)return;
        ++r.Prepared;
        row.Vehicle=truck;row.Size=Footprint(truck);row.Point=Single(truck);
        row.Probe=action.Probe;row.Path=row.Old=row.Forward=false;
        ref var path=ref seg.PathRawReversed;
        var points=Volatile.Read(ref ReadMap.Nodes(ref path));
        int n=Volatile.Read(ref ReadMap.Count(ref path));
        if(points==null || (uint)n>(uint)points.Length || (action.Pop && n==0))return;
        row.A=action.Pop?points[--n]:RawTarget(truck);
        row.Waypoints=Math.Min(n,3);
        if(n>0)row.B=points[n-1];
        if(n>1)row.C=points[n-2];
        if(n>2)row.D=points[n-3];
        var results=b.final!.Rows;
        ref var first=ref results[2*slot];
        ref var second=ref results[2*slot+1];
        if(!first.Valid && !second.Valid)return;
        row.Before=first.Valid?first.Before:second.Before;
        int version=Volatile.Read(ref r.Version);
        if(Volatile.Read(ref r.Writers)!=0){++r.Interrupted;return;}
        var map=new RayMap{Data=w.Data,Rows=w.Rows,Width=w.Chunks,Grid=r.Map!,Id=-1,Span=(int)(row.Size.ValueHigh>>56),
            Bits=new Mask(row.Size.ValueHigh&0x00ffffffffffffffUL,row.Size.ValueLow)};
        if((uint)(map.Span-1)>=5)return;
        if(n>0 && (row.Path=map.Path(in row)))
        {
            var proof=r.Plans[rank]??=new WaveMotion.Strip();
            proof.A=row.A;proof.B=row.B;proof.C=row.C;proof.D=row.D;
            proof.Length=row.Waypoints;proof.Width=w.Chunks;proof.Mask=row.Size;
            proof.Compile(true,false);
        }
        if((first.Valid && first.Crossed) || (second.Valid && second.Crossed))
            row.Old=map.Test(row.Before.X-map.Span/2,row.Before.Y-map.Span/2);
        row.Forward=map.Forward(row.Probe,row.Point,out row.Open);
        Thread.MemoryBarrier();
        if(Volatile.Read(ref r.Writers)!=0 || Volatile.Read(ref r.Version)!=version){++r.Interrupted;return;}
        row.Version=version;
        Volatile.Write(ref row.Published,epoch);
        ++r.Published;
    }
    private struct RayMap
    {
        internal Grid Grid;
        internal Option<Chunk>[] Data;
        internal Mask[] Rows;
        internal int Id,Width,Span,Verified;
        internal Mask Bits;
        private static bool Clean(Chunk? c)=>c!=null && !c.IsDirty && !c.IsDirtyForSim;
        private bool Enter(int id,int edge)
        {
            if((uint)id>=(uint)Data.Length)return false;
            var c=Data[id].Value;
            if(Id!=id)
            {
                if(c==null || !c.IsAdoptedBySim || !c.AllNeighborsEnsured || !WaveMotion.RayCharged(c) ||
                   !Clean(c) || c.ChunkIndex.Value!=id)return false;
                Id=id;Verified=0;
            }
            if(c==null || ((edge&1)!=0 && !Clean(c.PlusXNeighbor.Value)) ||
               ((edge&2)!=0 && !Clean(c.PlusYNeighbor.Value)) || (edge==3 && !Clean(c.PlusXyNeighbor.Value)))return false;
            Verified|=1<<edge;
            return true;
        }
        internal bool Test(int x,int y)
        {
            if((uint)x>65535 || (uint)y>65535)return false;
            int id=(x>>3)+(y>>3)*Width;
            x&=7;y&=7;
            int edge=(x+Span>8?1:0)|(y+Span>8?2:0);
            if((Id!=id || (edge!=0 && (Verified&(1<<edge))==0)) && !Enter(id,edge))return false;
            var mask=Bits<<(10*x);
            ulong lo=0,hi=0;
            for(int j=0;j<Span;++j)
            {
                ref var line=ref Rows[id*12+y+j];
                lo|=line.ValueLow;hi|=line.ValueHigh;
            }
            return ((lo&mask.ValueLow)|(hi&mask.ValueHigh))==0;
        }
        internal bool Path(in Ray x)
        {
            if((uint)x.A.X>65535 || (uint)x.A.Y>65535 || (uint)x.B.X>65535 || (uint)x.B.Y>65535 ||
               (uint)(x.A.X-x.B.X+32)>64 || (uint)(x.A.Y-x.B.Y+32)>64)return false;
            var delta=new Vector2i(x.B.X-x.A.X,x.B.Y-x.A.Y);
            foreach(var tile in new LineRasterizer(default,delta,false))
                if(!Test(x.A.X+tile.X,x.A.Y+tile.Y))return false;
            return (x.Waypoints==1 || Test(x.C.X,x.C.Y)) && (x.Waypoints<=2 || Test(x.D.X,x.D.Y));
        }
        internal bool Forward(Tile2i point,Mask mask,out bool open)
        {
            open=false;
            int x=point.X,y=point.Y;
            if((uint)x>65535 || (uint)y>65535)return false;
            int id=(x>>3)+(y>>3)*Width;
            if((uint)id>=(uint)Data.Length)return false;
            var c=Data[id].Value;
            if(c==null || c.ChunkIndex.Value!=id || !ReferenceEquals(Grid,c.Parent) || !c.IsAdoptedBySim || !Clean(c))return false;
            var origin=c.OriginTileAndIndex;
            int shift=10*((x-origin.X)&7);
            ref var row=ref Rows[id*12+((y-origin.Y)&7)];
            open=(((row>>shift).ValueLow)&mask.ValueLow&1023UL)==0;
            return true;
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EqualBits(Mask a,Mask b)=>a.ValueLow==b.ValueLow && a.ValueHigh==b.ValueHigh;
    private static bool MatchRay(FleetBridge b,Rays r,IPathabilityProvider grid,ref Ray row)
    {
        if(r.Errors!=0 || Volatile.Read(ref row.Published)!=b.Frames+1 || !ReferenceEquals(row.Vehicle,b.trucks[b.used]))
        {++r.Late;return false;}
        if(!ReferenceEquals(r.Map,grid) || Volatile.Read(ref r.Writers)!=0 || Volatile.Read(ref r.Version)!=row.Version)
        {++r.Expired;return false;}
        return true;
    }
    private static bool RayPath(IPathabilityProvider grid,Mask mask,Tile2i a,ref LystStruct<Tile2i> path)
    {
        var b=active!;var r=b.rays!;
        ++r.PathTests;
        ref var q=ref r.Rows[b.used];
        if(MatchRay(b,r,grid,ref q) && q.Path)
        {
            // External field writers need not use grid callbacks. Compare
            // every covered mask, dirty bit and adoption flag against the
            // current map even when the normal epoch hasn't advanced.
            if(r.Plans[b.used]!.Validate(grid,mask,a,ref path))
            {
                if((++r.PathHits&127)!=0 && r.Mode==2)return true;
                ++r.Checks;
                bool natural=WaveMotion.Corridor(grid,mask,a,ref path);
                if(!natural)++r.Errors;
                return natural;
            }
        }
        return WaveMotion.Corridor(grid,mask,a,ref path);
    }
    private static bool RayOld(IPathabilityProvider grid,Mask mask,Tile2i before)
    {
        var b=active!;var r=b.rays!;
        ++r.OldTests;
        ref var q=ref r.Rows[b.used];
        if(MatchRay(b,r,grid,ref q) && q.Old && q.Before==before && EqualBits(mask,q.Size))
        {
            ++r.OldHits;
            bool natural=WaveMotion.ProveOld(grid,mask,before);
            if(!natural)++r.Changed;
            return natural;
        }
        return WaveMotion.ProveOld(grid,mask,before);
    }
    private static bool RayForward(Grid grid,Tile2i p,Mask mask)
    {
        var b=active!;var r=b.rays!;
        ++r.ProbeTests;
        ref var q=ref r.Rows[b.used];
        if(MatchRay(b,r,grid,ref q) && q.Forward && q.Probe==p && EqualBits(mask,q.Point))
        {
            var w=b.preload!;
            int id=(p.X>>3)+(p.Y>>3)*w.Chunks;
            var chunk=w.Data![id].Value;
            if(chunk==null || !ReferenceEquals(grid,chunk.Parent) || chunk.ChunkIndex.Value!=id)
                return grid.IsTileFullyPathable(p,mask);
            var origin=chunk.OriginTileAndIndex;
            int x=(p.X-origin.X)&7,y=(p.Y-origin.Y)&7;
            ref var row=ref w.Rows![id*12+y];
            ulong bits=x<6?row.ValueLow>>(x*10):x==6?(row.ValueLow>>60)|(row.ValueHigh<<4):row.ValueHigh>>6;
            bool fresh=(bits&mask.ValueLow&1023UL)==0;
            if(fresh!=q.Open)++r.Changed;
            if((++r.ProbeHits&127)!=0 && r.Mode==2)return fresh;
            ++r.Checks;
            bool natural=grid.IsTileFullyPathable(p,mask);
            if(fresh!=natural)++r.Errors;
            return natural;
        }
        return grid.IsTileFullyPathable(p,mask);
    }
}
namespace CoISimProfiler
{
internal static partial class WaveMotion
{
    internal static bool RayCharged(Chunk c)=>SimReady(c);
    internal static bool RayOwner()=>owner==Thread.CurrentThread.ManagedThreadId;
}
}
