using System;
using System.Runtime.CompilerServices;
using Mafi;
using Mafi.Core.Products;
using Mafi.Core.Terrain;
using Layer=Mafi.Core.Terrain.TerrainMaterialThicknessSlim;

internal sealed partial class FleetBridge
{
    // Commands have no world references. The live owner checks every
    // operand used to calculate the command before writing that tile.
    private struct Furrow
    {
        internal enum Operation:byte { Stock, Inert, GrowTop, GrowSecond, Insert, DryBelow }
        internal uint First,Second,NextTop,NextBelow;
        internal int Count,Offset;
        internal Operation Code;
        internal byte Radius;
        internal sbyte Dx,Dy;
        internal void Compile(ref TileMaterialLayers cell,Percent[] rates,
            TerrainMaterialSlimId[] targets,ThicknessTilesF amount,int depth)
        {
            Code=Operation.Stock;
            int n=Count=cell.Count;
            if(n<=0)return;
            uint a=First=cell.First.RawData;
            int id=(int)(a&255);
            if(id>=targets.Length)return;
            int converted=targets[id].Value;
            uint h=a>>8;
            if((converted==id&&h>=depth)||rates[id].RawValue==0)
            {Code=Operation.Inert;return;}
            int raw=amount.ScaledBy(rates[id]).Value.RawValue;
            if(raw<=0){Code=Operation.Inert;return;}
            if(raw>=0xFFFFFF||h==0)return;
            uint qty=(uint)raw,step=qty<<8;
            uint b=Second=cell.Second.RawData;
            int other=(int)(b&255);
            uint second=b>>8;
            if(converted!=id)
            {
                if(h<=qty || converted==0)return;
                if(other==converted&&h<=depth)
                {
                    if(n<2 || second+qty>0xFFFFFF)return;
                    NextTop=a-step;NextBelow=b+step;Code=Operation.GrowSecond;
                    return;
                }
                if(n>3)return; // overflow storage is always game-owned
                NextTop=step|(uint)converted;NextBelow=a-step;Code=Operation.Insert;
                return;
            }
            if(n<2 || other>=targets.Length)return;
            int next=targets[other].Value;
            if(next==other)
            {
                if(h+second>=depth)Code=Operation.DryBelow;
                return;
            }
            if(next==id && second>qty && h+qty<=0xFFFFFF)
            {
                NextTop=a+step;NextBelow=b-step;Code=Operation.GrowTop;
            }
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool Valid(ref TileMaterialLayers cell)
        {
            if(cell.First.RawData!=First)return false;
            if(Code==Operation.Inert)return cell.Count>0;
            return cell.Count==Count && cell.Second.RawData==Second;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Apply(ref TileMaterialLayers cell)
        {
            if(Code==Operation.Insert)
            {
                cell.Fourth=cell.Third;
                cell.Third=cell.Second;
                ++cell.Count;
            }
            cell.First=new Layer(NextTop);
            cell.Second=new Layer(NextBelow);
        }
    }
    private sealed class Tillage
    {
        internal readonly Furrow[] Work=new Furrow[25];
        internal int Published,Width,Count;
        internal TileMaterialLayers[]? Cells;
        internal Percent[]? Rates;
        internal TerrainMaterialSlimId[]? Targets;
        internal ThicknessTilesF[]? Distance;
        internal Tile2i Origin;
        internal bool Collect(Tile2i center,int width,TileMaterialLayers[] cells,Percent[] rates,
            TerrainMaterialSlimId[] targets,ThicknessTilesF[] d)
        {
            if(d==null||d.Length<2||d.Length>3||cells==null||rates==null||targets==null||
                rates.Length<targets.Length||width<5||width>65535)return false;
            int r=d.Length-1;
            if(center.X<r||center.X>=width-r||center.Y<r||center.Y>=cells.Length/width-r||center.Y>65535-r)return false;
            for(int i=0;i<d.Length;i++)if((uint)(d[i].Value.RawValue-1)>=99999)return false;
            Cells=cells;Rates=rates;Targets=targets;Distance=d;Width=width;Origin=center;
            int at=center.X+center.Y*width;
            int depth=TerrainManager.MAX_DISRUPTION_DEPTH.Value.RawValue;
            int n=0;
            void Place(int x,int y,int radius)
            {
                ref var cmd=ref Work[n++];
                int offset=x+y*width;
                cmd.Dx=(sbyte)x;cmd.Dy=(sbyte)y;cmd.Radius=(byte)radius;cmd.Offset=offset;
                cmd.Compile(ref cells[at+offset],rates,targets,d[radius],depth);
            }
            Place(0,0,0);
            for(int j=1;j<=r;j++)
            for(int i=-j;i<j;i++)
            {
                Place(i,j,j);Place(j,-i,j);Place(-i,-j,j);Place(-j,i,j);
            }
            Count=n;
            return true;
        }
        internal bool Same(Tile2iAndIndex tile,int width,TileMaterialLayers[] cells,
            Percent[] rates,TerrainMaterialSlimId[] ids,ThicknessTilesF[] d)=>
            width==Width&&Origin.X==tile.X&&Origin.Y==tile.Y&&tile.IndexRaw==Origin.X+Origin.Y*width&&
            ReferenceEquals(Cells,cells)&&ReferenceEquals(Rates,rates)&&ReferenceEquals(Targets,ids)&&ReferenceEquals(Distance,d);
    }
}
