using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Collections.ImmutableCollections;
using Mafi.Core;
using Mafi.Core.PathFinding;
using Mafi.Core.Terrain;
using Mafi.Numerics;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Mask=Mafi.Numerics.UInt128;

namespace CoISimProfiler;

internal static partial class WaveMotion
{
    internal static bool StrideRoutes()=>plans!=null && (mode&Routes)!=0;
    internal static bool StrideTracks()=>(mode&Tracks)!=0;
    internal static uint Touch(ClearancePathabilityProvider provider,Tile2i tile)
    {
        int id=(tile.X>>3)+(tile.Y>>3)*provider.TerrainManager.Chunk8PerWidth;
        var data=Data(provider);
        var rows=Rows(provider);
        if((uint)id>=(uint)data.Length || id>=rows.Length/12)return 0;
        var c=data[id].ValueOrNull;
        return unchecked((uint)rows[12*id+(tile.Y&7)].ValueLow)^(uint)(c?.ChunkIndex.Value??0);
    }

    internal static bool ProveOld(IPathabilityProvider provider,Mask mask,Tile2i center)
    {
        if(provider.GetType()!=Grid || System.Threading.Thread.CurrentThread.ManagedThreadId!=owner)return false;
        int size=(int)(mask.ValueHigh>>56);
        if((uint)(size-1)>=5)return false;
        var tile=center.AddXy(-size/2);
        var grid=(ClearancePathabilityProvider)provider;
        var t=grid.TerrainManager;
        if(t.IsOffLimitsOrInvalid(tile))return false;
        ref var active=ref Shapes.Masks[9*size+8];
        if(active.ValueLow!=mask.ValueLow || active.ValueHigh!=mask.ValueHigh)Shapes.Build(size,mask);
        var s=new Sweep{Data=Data(grid),Rows=Rows(grid),Id=-1,Width=t.Chunk8PerWidth,Size=size};
        return s.Rows.Length/12>=s.Data.Length && s.Visit(tile.X,tile.Y);
    }

    // Start and the next four waypoints cover both route branches. Each
    // worker owns its entry until CurrentFleet publishes the whole block.
    // Parts are ranges of rows in an eight-by-eight game chunk, including
    // halo rows. Unioning all footprint masks preserves the all-open test.
    internal sealed class Strip
    {
        internal Tile2i A,B,C,D,E;
        internal int Length,Width;
        internal Mask Mask;
        private int n,parts,used;
        private Tile2i start,last,next,after;
        private struct Run
        {
            internal int Chunk,First,Low,High,Adjacent;
        }
        private readonly Run[] chunks=new Run[14];
        private readonly Mask[] bits=new Mask[128];
        private static bool Close(Tile2i a,Tile2i b)=>
            (uint)(b.X-a.X+32)<=64 && (uint)(b.Y-a.Y+32)<=64;
        internal void Compile(bool ready,bool pop)
        {
            n=0;
            if(!ready || Length<=(pop?1:0) || Width<=0)return;
            int size=(int)(Mask.ValueHigh>>56);
            if((uint)(size-1)>=5)return;
            start=pop?B:A;last=pop?C:B;next=pop?D:C;after=pop?E:D;
            if(!Close(start,last))return;
            int count=Math.Min(3,pop?Length-1:Length);
            parts=used=0;
            var raw=new Mask(Mask.ValueHigh&0x00ffffffffffffffUL,Mask.ValueLow);
            foreach(var p in new LineRasterizer(start.Vector2i,last.Vector2i,false))
                if(!Add(p.X,p.Y,size,raw))return;
            if(count>=2 && !Add(next.X,next.Y,size,raw))return;
            if(count>=3 && !Add(after.X,after.Y,size,raw))return;
            n=count;
        }
        private bool Add(int x,int y,int size,Mask raw)
        {
            if((uint)x>65535 || (uint)y>65535)return false;
            int id=(y>>3)*Width+(x>>3);
            x&=7;y&=7;
            if(parts==0 || chunks[parts-1].Chunk!=id)
            {
                if(parts==chunks.Length || used+12>bits.Length)return false;
                chunks[parts++]=new Run{Chunk=id,First=used,Low=y,High=y-1};
                used+=12;
            }
            ref var run=ref chunks[parts-1];
            bool east=x+size>8,north=y+size>8;
            if(east)run.Adjacent|=1;
            if(north)run.Adjacent|=2;
            if(east&&north)run.Adjacent|=4;
            int end=y+size-1;
            for(int j=y;j<run.Low;++j)bits[run.First+j]=default;
            for(int j=run.High+1;j<=end;++j)bits[run.First+j]=default;
            if(run.Low>y)run.Low=y;
            if(run.High<end)run.High=end;
            var test=raw<<(x*10);
            for(int j=y;j<=end;++j)bits[run.First+j]|=test;
            return true;
        }
        private static bool Clean(Chunk? c)=>c!=null && !c.IsDirty && !c.IsDirtyForSim;
        internal bool Validate(IPathabilityProvider provider,Mask mask,Tile2i a,ref LystStruct<Tile2i> path)
        {
            if(n==0 || a!=start || mask.ValueLow!=Mask.ValueLow || mask.ValueHigh!=Mask.ValueHigh ||
               provider.GetType()!=Grid || Math.Min(3,path.Count)!=n || path.Last!=last ||
               (n>1 && path[path.Count-2]!=next) || (n>2 && path[path.Count-3]!=after))return false;
            var g=(ClearancePathabilityProvider)provider;
            var t=g.TerrainManager;
            if(t.Chunk8PerWidth!=Width || t.IsOffLimitsOrInvalid(a) || t.IsOffLimitsOrInvalid(last) ||
               (n>1 && t.IsOffLimitsOrInvalid(next)) || (n>2 && t.IsOffLimitsOrInvalid(after)))return false;
            var data=Data(g);
            var rows=Rows(g);
            if(rows.Length/12<data.Length)return false;
            ulong occupied=0;
            for(int i=0;i<parts;++i)
            {
                ref var run=ref chunks[i];
                int id=run.Chunk;
                if((uint)id>=(uint)data.Length)return false;
                var c=data[id].ValueOrNull;
                if(c==null || !c.IsAdoptedBySim || !c.AllNeighborsEnsured || !SimReady(c) ||
                    !Clean(c) || c.ChunkIndex.Value!=id)return false;
                if((run.Adjacent&1)!=0 && !Clean(c.PlusXNeighbor.ValueOrNull))return false;
                if((run.Adjacent&2)!=0 && !Clean(c.PlusYNeighbor.ValueOrNull))return false;
                if((run.Adjacent&4)!=0 && !Clean(c.PlusXyNeighbor.ValueOrNull))return false;
                int offset=id*12;
                for(int j=run.Low;j<=run.High;++j)
                {
                    ref var w=ref rows[offset+j];
                    ref var b=ref bits[run.First+j];
                    occupied|=(w.ValueLow&b.ValueLow)|(w.ValueHigh&b.ValueHigh);
                }
            }
            if(occupied!=0)return false;
            ++routeSeen;++routePassed;++corridorCalls;++corridorHit;
            corridorCells+=Math.Max(Math.Abs(last.X-a.X),Math.Abs(last.Y-a.Y))+n;
            return true;
        }
    }

    internal static void LiveRing(TerrainManager terrain,TileMaterialLayers[] cells,ImmutableArray<Percent> amounts,
        Tile2i origin,int radius,ThicknessTilesF amount)
    {
        int width=terrain.TerrainWidth;
        var map=terrain.DisruptedMaterialIds;
        bool inspect=amount.Value.RawValue>0 && amount.Value.RawValue<=99999 &&
            amounts.IsValid && map.IsValid && amounts.Length>=map.Length;
        int passed=0,zero=0;
        for(int i=-radius;i<radius;++i)
        {
            Visit(origin.X+i,origin.Y+radius);
            Visit(origin.X+radius,origin.Y-i);
            Visit(origin.X-i,origin.Y-radius);
            Visit(origin.X-radius,origin.Y+i);
        }
        trackSeen+=8*radius;
        trackPassed+=passed+zero;
        FleetBridge.FixedAmount(zero);
        void Visit(int x,int y)
        {
            int index=unchecked(y*width+x);
            if(inspect && (uint)index<(uint)cells.Length)
            {
                if(Inert(ref cells[index],in map)){passed++;return;}
                int id=(int)(cells[index].First.RawData&255);
                if((uint)id<(uint)amounts.Length && amount.ScaledBy(amounts[id]).IsNotPositive)
                {zero++;return;}
            }
            terrain.Disrupt(new Tile2iAndIndex(unchecked((ushort)x),unchecked((ushort)y),index),amount);
        }
    }
}
