using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.PathFinding;
using Mafi.Numerics;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Mask=Mafi.Numerics.UInt128;

namespace CoISimProfiler;

// Each entry is a relative raster emitted by the same b640 game enumerator.
// Never cache a map answer, mutable world object or costly absolute plan.
// Neighbour and charge checks run once per *visited* chunk, in query order.
internal static partial class WaveMotion
{
    private const int SpanLimit=32, Edge=2*SpanLimit+1;
    private static class Shapes
    {
        internal static readonly Vector2i[][] Lines=new Vector2i[Edge*Edge][];
        internal static readonly Mask[] Masks=new Mask[6*9];
        internal static Vector2i[] Make(int dx,int dy)
        {
            var line=new Vector2i[Math.Max(Math.Abs(dx),Math.Abs(dy))+1];
            int used=0;
            foreach(var v in new LineRasterizer(default,new Vector2i(dx,dy),false))line[used++]=v;
            if(used!=line.Length)throw new InvalidOperationException("unexpected raster length");
            return line;
        }
        internal static void Build(int size,Mask m)
        {
            int slot=size*9;
            var raw=new Mask(m.ValueHigh&0x00ffffffffffffffUL,m.ValueLow);
            for(int i=0;i!=8;++i)Masks[slot+i]=raw<<(10*i);
            Masks[slot+8]=m;
        }
    }
    private static int corridorCalls,corridorHit,corridorCells;
    internal static string CorridorStats()=>
        $"corridor_calls={corridorCalls} corridor_proved={corridorHit} corridor_cells={corridorCells}";

    internal static void InstallCorridor(Harmony owner)
    {
        if((mode&Routes)==0)throw new InvalidOperationException("Install WaveMotion.Routes first");
        corridorCalls=corridorHit=corridorCells=0;
        owner.Patch(Find(PF,"checkPathValid"),transpiler:new HarmonyMethod(typeof(WaveMotion),nameof(ReplaceClear)){
            priority=Priority.Low});
    }
    private static IEnumerable<CodeInstruction> ReplaceClear(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        // UnpatchAll removes the route transpiler first. Its original body
        // has no Clear call left for this second transpiler to replace.
        if(c.Count==532 && c[18].opcode==OpCodes.Brfalse &&
           (c[44].operand as System.Reflection.MethodInfo)?.Name=="IsPathableRaw") return c;
        var original=Find(typeof(WaveMotion),nameof(Clear));
        var site=c.Single(op=>op.opcode==OpCodes.Call && Equals(op.operand,original));
        site.operand=Find(typeof(WaveMotion),nameof(Corridor));
        return c;
    }

    private struct Sweep
    {
        internal Option<Chunk>[] Data;
        internal Mask[] Rows;
        internal int Id,Width,Size,NeighborMask;
        private static bool Clean(Chunk? c)=>c!=null && !c.IsDirty && !c.IsDirtyForSim;
        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool Enter(int id,int needed)
        {
            if((uint)id>=(uint)Data.Length)return false;
            var chunk=Data[id].ValueOrNull;
            if(Id!=id)
            {
                if(chunk==null || !chunk.IsAdoptedBySim || !chunk.AllNeighborsEnsured ||
                   !SimReady(chunk) || !Clean(chunk) || chunk.ChunkIndex.Value!=id)return false;
                Id=id;NeighborMask=0;
            }
            if((needed&1)!=0 && !Clean(chunk!.PlusXNeighbor.ValueOrNull))return false;
            if((needed&2)!=0 && !Clean(chunk!.PlusYNeighbor.ValueOrNull))return false;
            if(needed==3 && !Clean(chunk!.PlusXyNeighbor.ValueOrNull))return false;
            // Checking both directions separately does not prove the diagonal.
            NeighborMask|=1<<needed;
            return true;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool Visit(int x,int y)
        {
            int id=(x>>3)+(y>>3)*Width;
            x&=7;y&=7;
            int need=(x+Size>8?1:0)|(y+Size>8?2:0);
            if((Id!=id || (need!=0 && (NeighborMask&(1<<need))==0)) && !Enter(id,need))return false;
            int a=id*12+y;
            ref var m=ref Shapes.Masks[Size*9+x];
            var rows=Rows;
            ulong lo=rows[a].ValueLow,hi=rows[a].ValueHigh;
            switch(Size)
            {
                case 5: lo|=rows[a+4].ValueLow;hi|=rows[a+4].ValueHigh;goto case 4;
                case 4: lo|=rows[a+3].ValueLow;hi|=rows[a+3].ValueHigh;goto case 3;
                case 3: lo|=rows[a+2].ValueLow;hi|=rows[a+2].ValueHigh;goto case 2;
                case 2: lo|=rows[a+1].ValueLow;hi|=rows[a+1].ValueHigh;break;
            }
            return ((hi&m.ValueHigh)|(lo&m.ValueLow))==0;
        }
    }

    internal static bool Corridor(IPathabilityProvider provider,Mask mask,Tile2i start,ref LystStruct<Tile2i> path)
    {
        if(plans==null || System.Threading.Thread.CurrentThread.ManagedThreadId!=owner || provider.GetType()!=Grid)
            return false;
        ++corridorCalls;
        var grid=(ClearancePathabilityProvider)provider;
        var t=grid.TerrainManager;
        int n=path.Count;
        var b=path.Last;
        int size=(int)(mask.ValueHigh>>56);
        int dx=b.X-start.X,dy=b.Y-start.Y;
        if((uint)(dx+SpanLimit)>=Edge || (uint)(dy+SpanLimit)>=Edge)
            return Clear(provider,mask,start,ref path);
        ++routeSeen;
        if((uint)(size-1)>=5 || t.IsOffLimitsOrInvalid(start) || t.IsOffLimitsOrInvalid(b))return false;
        ref var active=ref Shapes.Masks[9*size+8];
        if(active.ValueLow!=mask.ValueLow || active.ValueHigh!=mask.ValueHigh)Shapes.Build(size,mask);
        int key=(dy+SpanLimit)*Edge+dx+SpanLimit;
        var line=Shapes.Lines[key];
        if(line==null)
        {
            ++routeBuilt;
            line=Shapes.Lines[key]=Shapes.Make(dx,dy);
        }
        var sweep=new Sweep{Data=Data(grid),Rows=Rows(grid),Id=-1,Size=size,Width=t.Chunk8PerWidth};
        if(sweep.Rows.Length/12<sweep.Data.Length)return false;
        for(int i=0;i<line.Length;++i)
        {
            ref var v=ref line[i];
            if(!sweep.Visit(start.X+v.X,start.Y+v.Y))return false;
        }
        if(n>1)
        {
            var c=path[n-2];
            if(t.IsOffLimitsOrInvalid(c) || !sweep.Visit(c.X,c.Y))return false;
            if(n>2)
            {
                var d=path[n-3];
                if(t.IsOffLimitsOrInvalid(d) || !sweep.Visit(d.X,d.Y))return false;
            }
        }
        corridorCells+=line.Length+Math.Min(2,n-1);
        ++routePassed;++corridorHit;
        return true;
    }
}
