using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.PathFinding;
using Mafi.Core.Terrain;
using Mask=Mafi.Numerics.UInt128;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using CoISimProfiler;

internal sealed partial class FleetBridge
{
    private bool hasBoard;
    internal static bool BoardActive=>timeline?.hasBoard==true;
    internal static void InstallBoard(Harmony h)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline first");
        if(b.runner!=0 || b.through==null)throw new NotSupportedException("Install Through before Board");
        WaveMotion.PrepareBoard();b.hasBoard=true;
        h.Patch(RouteMethod(RouteB,nameof(ThroughStep)),
            transpiler:new HarmonyMethod(RouteB,nameof(CompileBoard)){priority=Priority.Last-300});
    }
    private static IEnumerable<CodeInstruction> CompileBoard(IEnumerable<CodeInstruction> instructions,ILGenerator gen)
    {
        var c=instructions.ToList();
        if(!c.Any(op=>(op.opcode==OpCodes.Ldflda || op.opcode==OpCodes.Ldfld) && (op.operand as FieldInfo)?.Name=="m_speedDriver"))return c;
        var grid=typeof(ClearancePathabilityProvider);
        int lookup=c.FindIndex(i=>i.Calls(RouteMethod(grid,"TryGetChunkIndexIfNotOffLimits")));
        if(lookup<1 || (c[lookup-1].opcode!=OpCodes.Ldloca && c[lookup-1].opcode!=OpCodes.Ldloca_S))
            throw new NotSupportedException("Unexpected live grid check");
        var index=c[lookup-1].operand;
        var slot=gen.DeclareLocal(typeof(WaveMotion.LocalGrid));
        var wave=typeof(WaveMotion);
        void Replace(Type t,string source,string target,bool probe=false)
        {
            int i=c.FindIndex(op=>op.Calls(RouteMethod(t,source)));
            if(i<0)throw new NotSupportedException("Missing fleet map call "+source);
            var read=new CodeInstruction(OpCodes.Ldloca,slot).MoveLabelsFrom(c[i]);
            c[i].opcode=OpCodes.Call;c[i].operand=RouteMethod(wave,target);
            c.Insert(i,read);
            if(probe)c.Insert(i+1,new CodeInstruction(OpCodes.Ldloc,index));
        }
        Replace(wave,"Corridor",nameof(WaveMotion.RouteCells));
        Replace(wave,"ProveOld",nameof(WaveMotion.OldCell));
        Replace(grid,"IsTileFullyPathable",nameof(WaveMotion.ProbeCell),true);
        return c;
    }
}

namespace CoISimProfiler
{
internal static partial class WaveMotion
{
    private static int boardRoute,boardProbe,boardOld,boardReused;
    internal static string BoardReport()=>!FleetBridge.BoardActive?"fg_mode=0":
        $"fg_mode=1 fg_route={boardRoute} fg_probe={boardProbe} fg_old={boardOld} fg_reused={boardReused}";
    internal static void PrepareBoard()
    {
        var tile=(Mask)AccessTools.DeclaredField(Grid,"TILE_DATA_MASK").GetValue(null)!;
        if(!StrideRoutes() || tile.ValueHigh!=0 || tile.ValueLow!=1023)throw new NotSupportedException("Unexpected tile mask");
        foreach(var m in AccessTools.GetDeclaredMethods(typeof(Chunk)).Where(x=>x.Name=="getLocalCoord" || x.Name=="IsTilePathable"))
            RequireUnmodified(m);
        boardRoute=boardProbe=boardOld=boardReused=0;
    }
    // Stack-local only. No mutable game method can run between a positive
    // corridor check, the existing clean probe guard and the prior tile
    // proof. Never reuse a chunk or bitmap across vehicles or across ticks.
    internal struct LocalGrid
    {
        internal ClearancePathabilityProvider? Grid;
        internal Mask[] Bits;
        internal Option<Chunk>[] Chunks;
        internal TerrainManager Terrain;
        internal int Size,Width,FirstId,Neighbors;
        internal Mask Mask;
        internal bool Start(IPathabilityProvider provider,Mask mask)
        {
            if(Grid!=null)return ReferenceEquals(Grid,provider) && mask.ValueLow==Mask.ValueLow && mask.ValueHigh==Mask.ValueHigh;
            if(provider.GetType()!=WaveMotion.Grid || Thread.CurrentThread.ManagedThreadId!=owner)return false;
            int size=(int)(mask.ValueHigh>>56);
            if((uint)(size-1)>=5)return false;
            var g=(ClearancePathabilityProvider)provider;
            Bits=Rows(g);Chunks=Data(g);
            if(Bits.Length/12<Chunks.Length)return false;
            Terrain=g.TerrainManager;Width=Terrain.Chunk8PerWidth;
            ref var previous=ref Shapes.Masks[9*size+8];
            if(previous.ValueHigh!=mask.ValueHigh || previous.ValueLow!=mask.ValueLow)Shapes.Build(size,mask);
            FirstId=-1;Mask=mask;Size=size;Grid=g;
            return true;
        }
    }
    internal static bool RouteCells(IPathabilityProvider provider,Mask mask,Tile2i start,ref LystStruct<Tile2i> path,
        ref LocalGrid board)
    {
        if(plans==null || !board.Start(provider,mask))return false;
        var next=path.Last;
        int dx=next.X-start.X,dy=next.Y-start.Y;
        if((uint)(dx+SpanLimit)>=Edge || (uint)(dy+SpanLimit)>=Edge)
            return Corridor(provider,mask,start,ref path);
        ++boardRoute;++corridorCalls;++routeSeen;
        var terrain=board.Terrain;
        if(terrain.IsOffLimitsOrInvalid(start) || terrain.IsOffLimitsOrInvalid(next))return false;
        int key=(dy+SpanLimit)*Edge+dx+SpanLimit;
        var line=Shapes.Lines[key];
        if(line==null){++routeBuilt;line=Shapes.Lines[key]=Shapes.Make(dx,dy);}
        var run=new Sweep{Data=board.Chunks,Rows=board.Bits,Size=board.Size,Width=board.Width,Id=-1};
        if(!run.Visit(start.X+line[0].X,start.Y+line[0].Y))return false;
        board.FirstId=run.Id;board.Neighbors=run.NeighborMask;
        for(int k=1;k<line.Length;++k)
        {
            ref var offset=ref line[k];
            if(!run.Visit(start.X+offset.X,start.Y+offset.Y))return false;
        }
        for(int i=2;i<=3 && i<=path.Count;++i)
        {
            var p=path[path.Count-i];
            if(terrain.IsOffLimitsOrInvalid(p) || !run.Visit(p.X,p.Y))return false;
        }
        ++corridorHit;++routePassed;
        corridorCells+=line.Length+Math.Min(2,path.Count-1);
        return true;
    }
    internal static bool OldCell(IPathabilityProvider provider,Mask mask,Tile2i p,ref LocalGrid board)
    {
        if(!board.Start(provider,mask))return false;
        var tile=p.AddXy(-board.Size/2);
        if(board.Terrain.IsOffLimitsOrInvalid(tile))return false;
        ++boardOld;
        var sweep=new Sweep{Data=board.Chunks,Rows=board.Bits,Size=board.Size,Width=board.Width,
            Id=board.FirstId,NeighborMask=board.Neighbors};
        if((tile.X>>3)+(tile.Y>>3)*board.Width==board.FirstId)++boardReused;
        return sweep.Visit(tile.X,tile.Y);
    }
    // The original Through guard already validated index, loaded chunk,
    // adoption and both dirty flags. Use its exact origin and chunk id.
    internal static bool ProbeCell(ClearancePathabilityProvider g,Tile2i p,Mask mask,
        ref LocalGrid board,Chunk8Index index)
    {
        ++boardProbe;
        bool ready=ReferenceEquals(g,board.Grid);
        var source=ready?board.Chunks:Data(g);
        var rows=ready?board.Bits:Rows(g);
        var chunk=source[index.Value].Value;
        if(chunk==null || !ReferenceEquals(g,chunk.Parent))return g.IsTileFullyPathable(p,mask);
        var a=chunk.OriginTileAndIndex;
        int x=(p.X-a.X)&7,y=(p.Y-a.Y)&7;
        ref var row=ref rows[chunk.ChunkIndex.Value*12+y];
        ulong bits=x<6?row.ValueLow>>(x*10):x==6?(row.ValueLow>>60)|(row.ValueHigh<<4):row.ValueHigh>>6;
        return (bits&mask.ValueLow&1023UL)==0;
    }
}
}
