using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Trees;
using VertexMap=Mafi.Collections.Dict<Mafi.Tile2i,Mafi.Core.Entities.Static.OccupiedTerrainVertexManger.TileVertexData>;
using Forest=Mafi.Collections.Dict<Mafi.Core.Terrain.Trees.TreeId,Mafi.Core.Terrain.Trees.TreeData>;
using Stumps=Mafi.Collections.Dict<Mafi.Core.Terrain.Trees.TreeId,Mafi.Core.Terrain.Trees.TreeStumpData>;
using Tile=Mafi.Tile2iAndIndex;
using Tiles=Mafi.Collections.ReadonlyCollections.ReadOnlyArraySlice<Mafi.Tile2iAndIndex>;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;

namespace CoISimProfiler;

// b640 raises clearance, trees, surfaces, vertex notifications in that order.
// The first subscriber constructs only geometry. Each later consumer rechecks
// its live dictionaries or cells when its own event actually runs.
internal static unsafe partial class TileAtlas
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Block
    {
        internal int Key;
        internal uint XY;
        internal ulong Slopes,Clearance,Cells;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Build(Tile* source,int n,Tile* snap,Block* items,int capacity,
       int* map,int length,int columns,int x,int y,int u,int v);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Cover(Tile* source,int n,TileSurfaceData* data,int length,int width);
    private static Build? build;
    private static Cover? cover;
    private struct Entry { internal ulong Tag,Empty; }
    private sealed class Cache
    {
        private object? a,b;
        private int av,bv;
        private uint epoch;
        internal readonly Entry[] Bits=new Entry[1<<15];
        internal ulong Tag(object first,int va,object? second=null,int vb=0)
        {
            if(!ReferenceEquals(first,a)||!ReferenceEquals(second,b)||av!=va||bv!=vb)
            {
                ++invalidations;
                a=first;b=second;av=va;bv=vb;
                ++epoch;
                if(epoch==0){Array.Clear(Bits,0,Bits.Length);++epoch;}
            }
            return (ulong)epoch<<32;
        }
    }
    private static readonly AccessTools.StructFieldRef<Tiles,Tile[]> array=
        AccessTools.StructFieldRefAccess<Tiles,Tile[]>("m_array");
    private static readonly AccessTools.StructFieldRef<Tiles,int> start=
        AccessTools.StructFieldRefAccess<Tiles,int>("m_startIndex");
    private static Cache? trees,vertices;
    private static int[] slots=Array.Empty<int>();
    private static Tile[] saved=Array.Empty<Tile>();
    private static Block[] list=Array.Empty<Block>();
    private static int mode,owner,invalidations,forest,ground,found,loads,surfaces,batches,rows,blocks,used,count;
    private static bool busy;
    internal static void Begin()
    {
        owner=Environment.CurrentManagedThreadId;
        used=count=batches=rows=blocks=invalidations=forest=ground=found=loads=surfaces=0;
    }
    internal static void Select(bool on)
    {
        Begin();
        mode=0;
        if(!on)return;
        if(build==null)
        {
            if(typeof(TerrainManager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
               typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b") ||
               sizeof(Tile)!=8 || sizeof(TileSurfaceData)!=8 || sizeof(Block)!=32 ||
               Harmony.GetPatchInfo(AccessTools.PropertyGetter(typeof(TileSurfaceData),"IsValid"))?.Owners.Count>0 ||
               Harmony.GetPatchInfo(AccessTools.PropertyGetter(typeof(TileSurfaceData),"IsAutoPlaced"))?.Owners.Count>0)return;
            try
            {
                Build make=WaveGrid.Bind<Build>("wave_tile_atlas");
                Cover sweep=WaveGrid.Bind<Cover>("wave_atlas_surface");
                if(make(null,sizeof(Tile),null,null,sizeof(Block),null,sizeof(TileSurfaceData),0,0,0,0,0)!=0x640c ||
                   make(null,sizeof(Tile),null,null,sizeof(Block),null,1,0,0,0,0,0)!=0 ||
                   sweep(null,0,null,0,0)!=0)return;
                build=make;cover=sweep;
            }
            catch(EntryPointNotFoundException){return;}
        }
        mode=1;
    }
    internal static string Report()=>
        $"ta_mode={mode} ta_reset={invalidations} ta_grid={batches} ta_rows={rows} ta_blocks={blocks} ta_tree={forest} ta_vertex={ground} ta_abandon={found} ta_load={loads} ta_surface={surfaces}";
    internal static void Reset()
    {
        mode=0;trees=vertices=null;build=null;cover=null;
        slots=Array.Empty<int>();saved=Array.Empty<Tile>();list=Array.Empty<Block>();
        Begin();owner=0;busy=false;
    }
    private static bool Source(ref Tiles tiles,out Tile[] source,out int from)
    {
        source=array(ref tiles);
        from=start(ref tiles);
        return source!=null && (uint)from<=(uint)source.Length && tiles.Length>=32 && tiles.Length<=1048576 &&
               tiles.Length<=source.Length-from;
    }
    private static void Reserve(int n,int length)
    {
        if(slots.Length<length)slots=new int[length];
        if(saved.Length<n)saved=new Tile[n*5/4];
        int max=Math.Min(length,n*4);
        if(list.Length<max)list=new Block[Math.Min(length,max+max/4)];
    }
    internal static bool Grid(TerrainManager terrain,Option<Chunk>[] data,Set<Chunk> changed,Tiles input,
        Action<Option<Chunk>[],int,Set<Chunk>,ulong,ulong> apply)
    {
        if(mode==0 || owner!=Environment.CurrentManagedThreadId || busy)return false;
        count=used=0;
        if(input.Length<128 || data.Length>2000000 || !Source(ref input,out var src,out int from))return false;
        busy=true;
        try
        {
            int n=input.Length;
            Reserve(n,data.Length);
            var lower=terrain.MinOnLimits;
            var upper=terrain.MaxOnLimitsExcl;
            int len=0;
            if(len<=0)
            fixed(Tile* addr=&src[from], snap=saved)
            fixed(int* map=slots)
            fixed(Block* items=list)
                len=build!(addr,n,snap,items,list.Length,map,data.Length,terrain.Chunk8PerWidth,lower.X,lower.Y,upper.X,upper.Y);
            if(len<=0 || len>list.Length)return false;
            for(int i=0;i<len;++i)
            {
                ref var b=ref list[i];
                apply(data,b.Key,changed,b.Slopes,b.Clearance);
            }
            used=len;count=n;
            ++batches;rows+=n;blocks+=len;
            return true;
        }
        finally{busy=false;}
    }
    private interface ITable { bool Contains(int x,int y); }
    private readonly struct TreeIndex:ITable
    {
        private readonly Forest living;
        private readonly Stumps stumps;
        internal TreeIndex(Forest a,Stumps b){living=a;stumps=b;}
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Contains(int x,int y)
        {
            var id=new TreeId(new Tile((ushort)x,(ushort)y,0).TileCoordSlim);
            return living.ContainsKey(id)||stumps.ContainsKey(id);
        }
    }
    private readonly struct VertexIndex:ITable
    {
        private readonly VertexMap table;
        internal VertexIndex(VertexMap a){table=a;}
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Contains(int x,int y)=>table.ContainsKey(new Tile2i(x,y));
    }

    private static byte[] Indices()
    {
        var table=new byte[64];
        for(int i=0;i<64;i++)table[unchecked((1UL<<i)*0x03f79d71b4cb0a89UL)>>58]=(byte)i;
        return table;
    }
    private static readonly byte[] indices=Indices();

    // Positive tiles only reject the proof. No notification, order change
    // or world commit is allowed until the whole slice is known empty.
    private static bool Scan<T>(Entry[] bits,ulong epoch,ref Tiles items,T index,out int miss)
        where T:struct,ITable
    {
        miss=0;
        if(count!=items.Length || used==0 || !Source(ref items,out var src,out int from))return false;
        fixed(Tile* addr=&src[from],snap=saved)
            if(build!(addr,count,snap,null,0,null,0,0,0,0,0,0)!=1)return false;
        var entries=list;
        for(int i=0;i<used;++i)
        {
            ref var block=ref entries[i];
            ulong mask=block.Cells;
            if(mask==0)continue;
            uint xy=block.XY;
            int slot=(int)(unchecked(xy*2654435769u)>>17);
            ref var row=ref bits[slot];
            ulong tag=epoch|xy;
            if(row.Tag==tag)
            {
                mask&=~row.Empty;
                if(mask==0)continue;
            }
            else {row.Tag=tag;row.Empty=0;}
            int x=(int)(xy&65535),y=(int)(xy>>16);
            do
            {
                ++miss;
                ulong bit=mask&unchecked(0UL-mask);
                int k=indices[unchecked(bit*0x03f79d71b4cb0a89UL)>>58];
                if(index.Contains(x+(k&7),y+(k>>3))){++found;return false;}
                mask^=bit;
            }while(mask!=0);
            row.Empty|=block.Cells;
        }
        loads+=miss;
        return true;
    }
    // Enter only after the original version/comparer/thread checks.
    internal static bool Ground(VertexMap a,int va,Tiles tiles,out int miss)
    {
        miss=0;
        if(mode==0 || owner!=Environment.CurrentManagedThreadId || busy || tiles.Length<32)return false;
        var table=vertices??=new Cache();
        if(!Scan(table.Bits,table.Tag(a,va),ref tiles,new VertexIndex(a),out miss))return false;
        ground+=tiles.Length;
        return true;
    }
    internal static bool Wood(Forest a,int va,Stumps b,int vb,Tiles tiles,out int miss)
    {
        miss=0;
        if(mode==0 || owner!=Environment.CurrentManagedThreadId || busy || tiles.Length<32)return false;
        var table=trees??=new Cache();
        if(!Scan(table.Bits,table.Tag(a,va,b,vb),ref tiles,new TreeIndex(a,b),out miss))return false;
        forest+=tiles.Length;
        return true;
    }
    internal static bool Bare(TileSurfaceData[] cells,int width,Tiles tiles)
    {
        if(mode==0 || owner!=Environment.CurrentManagedThreadId || !Source(ref tiles,out var src,out int from))return false;
        fixed(Tile* addr=&src[from])
        fixed(TileSurfaceData* data=cells)
            if(cover!(addr,tiles.Length,data,cells.Length,width)!=1)return false;
        surfaces+=tiles.Length;
        return true;
    }
}
