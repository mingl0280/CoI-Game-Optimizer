using System;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Collections.ImmutableCollections;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Generation;
using Mafi.Unity.Particles;
using UnityEngine;
using Tile=Mafi.Tile2iAndIndex;
using Dust=Mafi.Unity.Particles.DustParticlesController;
using Event=Mafi.Collections.Tupple<UnityEngine.Vector3,int,UnityEngine.Color>;
using Events=Mafi.Collections.Lyst<Mafi.Collections.Tupple<UnityEngine.Vector3,int,UnityEngine.Color>>;

namespace CoISimProfiler;

// b640. Workers read only the ordered tile copy, current layer arrays and
// numeric colour table. The simulation thread retains both list identities,
// quality settings, the original swap, and every emission in its Set order.
internal static class DustRange
{
    private static readonly AccessTools.FieldRef<Dust,TerrainManager> terrain=
        AccessTools.FieldRefAccess<Dust,TerrainManager>("m_terrainManager");
    private static readonly AccessTools.FieldRef<Dust,Events> events=
        AccessTools.FieldRefAccess<Dust,Events>("m_dustSpawnsOnSim");
    private static readonly AccessTools.FieldRef<Dust,Set<Tile>> input=
        AccessTools.FieldRefAccess<Dust,Set<Tile>>("m_heightChangedTilesOnSim");
    private static readonly AccessTools.FieldRef<Dust,ImmutableArray<DustinessData>> colors=
        AccessTools.FieldRefAccess<Dust,ImmutableArray<DustinessData>>("m_dustinessPerMaterial");
    private static readonly AccessTools.StructFieldRef<ImmutableArray<DustinessData>,DustinessData[]> table=
        AccessTools.StructFieldRefAccess<ImmutableArray<DustinessData>,DustinessData[]>("m_items");
    private static readonly AccessTools.FieldRef<Dust,float> wet=
        AccessTools.FieldRefAccess<Dust,float>("m_clampedWetnessMult");
    private static readonly AccessTools.FieldRef<TerrainManager,TerrainManager.TerrainData> world=
        AccessTools.FieldRefAccess<TerrainManager,TerrainManager.TerrainData>("m_data");
    private static readonly AccessTools.FieldRef<TerrainManager,Option<ITerrainGenerator>> legacy=
        AccessTools.FieldRefAccess<TerrainManager,Option<ITerrainGenerator>>("m_terrainGeneratorLegacy");
    private static readonly AccessTools.FieldRef<TerrainManager,Option<IWorldRegionMap>> region=
        AccessTools.FieldRefAccess<TerrainManager,Option<IWorldRegionMap>>("m_worldRegionMap");
    private static readonly AccessTools.FieldRef<Events,int> length=AccessTools.FieldRefAccess<Events,int>("m_size");
    private static readonly ParallelOptions pool=new ParallelOptions{MaxDegreeOfParallelism=4};
    private static readonly Action<int> process=Compute;
    private static readonly int[] counts=new int[4],water=new int[4],rock=new int[4];
    private static Tile[] batch=Array.Empty<Tile>();
    private static Event[] outputs=Array.Empty<Event>();
    private static DustinessData[] lut=null!;
    private static TileMaterialLayers[] cells=null!;
    private static ushort[] flags=null!;
    private static HeightTilesF[] heights=null!;
    private static float amount,wetness;
    private static int limit,chunk,count,bedrock;
    private static int cap,mode,owner,calls,rows,emitted,parallel,fallback,oceans,beds;
    private static bool busy;
    internal static void Begin()
    {
        owner=Environment.CurrentManagedThreadId;
        calls=rows=emitted=parallel=fallback=oceans=beds=0;
    }
    internal static void Select(bool on){mode=on?cap:0;Begin();}
    internal static void Reset()
    {
        Begin();owner=mode=cap=0;
        batch=Array.Empty<Tile>();outputs=Array.Empty<Event>();
        Drop();busy=false;
    }
    private static void Drop(){lut=null!;cells=null!;flags=null!;heights=null!;}
    internal static string Report()=>
        $"dur_cap={cap} dur_mode={mode} dur_calls={calls} dur_rows={rows} dur_out={emitted} dur_parallel={parallel} dur_water={oceans} dur_rock={beds} dur_fallback={fallback}";

    private static void Compute(int lane)
    {
        int from=lane*chunk,end=Math.Min(count,from+chunk),write=from,sea=0,baseCount=0;
        counts[lane]=-1;
        var view=lut;var data=cells;var levels=heights;var code=flags;var source=batch;var dest=outputs;
        for(int j=from;j<end;++j)
        {
            var tile=source[j];
            int k=tile.IndexRaw;
            if((uint)k>=(uint)limit)return;
            if((code[k]&4)!=0){++sea;continue;}
            ref var layers=ref data[k];
            DustinessData dust;
            if(layers.Count<=0)
            {
                ++baseCount;
                if((uint)bedrock>=(uint)view.Length)return;
                dust=view[bedrock];
            }
            else
            {
                uint first=layers.First.RawData;
                int id=(int)(first&255);
                if((uint)id>=(uint)view.Length)return;
                dust=view[id];
                if((first>>8)<1024)
                {
                    float a=(first>>8)*(1f/1024f);
                    if(layers.Count==1)
                    {
                        ++baseCount;
                        if((uint)bedrock>=(uint)view.Length)return;
                        dust=view[bedrock].Lerp(dust,a);
                    }
                    else
                    {
                        uint second=layers.Second.RawData;
                        int id2=(int)(second&255);
                        if((uint)id2>=(uint)view.Length)return;
                        float sum=a+(second>>8)*(1f/1024f);
                        if(sum>=1f)dust=view[id2].Lerp(dust,a);
                        else
                        {
                            if(sum==0f)return;
                            int third=layers.Count==2?bedrock:(int)(layers.Third.RawData&255);
                            if(layers.Count==2)++baseCount;
                            if((uint)third>=(uint)view.Length)return;
                            dust=view[third].Lerp(view[id2].Lerp(dust,a/sum),sum);
                        }
                    }
                }
            }
            // Keep both multiplications and b640's double round-to-even.
            float scaled=dust.Dustiness*wetness;
            int n=MafiMath.RoundToInt(amount*scaled);
            if(n<=0)continue;
            int y=levels[k].Value.RawValue;
            if(y>int.MaxValue-512)return;
            var position=new Vector3(tile.X*2f,(y+512)*(1f/512f),tile.Y*2f);
            dest[write++]=Tupple.Create(position,n,dust.DustColor);
        }
        counts[lane]=write-from;
        water[lane]=sea;rock[lane]=baseCount;
    }
    private static bool Prepare(Dust controller,float quality)
    {
        var set=input(controller);var map=terrain(controller);var dest=events(controller);
        int n=set.Count;
        if(n<128 || n>1048576 || dest==null || map==null || map.GetType()!=typeof(TerrainManager))return false;
        ref var data=ref world(map);
        flags=data.Flags;heights=data.Heights;cells=data.MaterialLayers;
        var palette=colors(controller);
        lut=table(ref palette);
        if(flags==null || heights==null || cells==null || lut==null)return false;
        limit=Math.Min(flags.Length,Math.Min(cells.Length,heights.Length));
        amount=quality;wetness=wet(controller);bedrock=-1;
        if(!legacy(map).HasValue && region(map).ValueOrNull is WorldRegionMap local &&
           local.GetType()==typeof(WorldRegionMap) && local.BedrockMaterial!=null)
            bedrock=local.BedrockMaterial.SlimId.Value;
        if(batch.Length<n)
        {
            int size=n+n/4;
            batch=new Tile[size];outputs=new Event[size];
        }
        int i=0;
        foreach(var tile in set)batch[i++]=tile;
        if(i!=n)return false;
        count=n;
        int lanes=n>=1024?4:1;
        chunk=(n+lanes-1)/lanes;
        if(lanes==1)Compute(0);else Parallel.For(0,lanes,pool,process);
        int total=0;
        for(i=0;i<lanes;i++)
        {
            if(counts[i]<0)return false;
            total+=counts[i];
        }
        // No speculative output has touched the controller. Preserve the
        // stock list growth points when the destination is too short.
        dest.Clear();
        var array=dest.GetBackingArray();
        int offset=0;
        for(i=0;i<lanes;i++)
        {
            int begin=i*chunk;
            if(array!=null && array.Length>=total)Array.Copy(outputs,begin,array,offset,counts[i]);
            else for(int j=0;j<counts[i];j++)dest.Add(outputs[begin+j]);
            offset+=counts[i];
            oceans+=water[i];beds+=rock[i];
        }
        if(array!=null && array.Length>=total)length(dest)=total;
        ++calls;rows+=count;emitted+=total;
        if(lanes>1)++parallel;
        return true;
    }
    private static bool Update(Dust __instance,float ___s_particlesPerEmitForQuality)
    {
        if(mode==0 || busy || owner!=Environment.CurrentManagedThreadId)return true;
        busy=true;
        try
        {
            if(Prepare(__instance,___s_particlesPerEmitForQuality))return false;
            ++fallback;return true;
        }
        finally{Drop();busy=false;}
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Dust).Module.ModuleVersionId!=new Guid("d6fd86f8-e18d-414c-b2bb-afece8f0d7b3") ||
           typeof(TerrainManager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b") ||
           ThicknessTilesF.One.Value.RawValue!=1024 || ThicknessTilesF.Half.Value.RawValue!=512)return;
        static bool Clean(Type type,params string[] methods)=>AccessTools.GetDeclaredMethods(type)
            .Where(m=>methods.Contains(m.Name)).All(m=>!(Harmony.GetPatchInfo(m)?.Owners.Count>0));
        if(!Clean(typeof(Dust),"updateEnd","ComputeDustiness","ComputeBaseDustiness") ||
           !Clean(typeof(DustinessData),"Lerp") || !Clean(typeof(TerrainManager),"IsOcean","GetLayersRawData","get_Bedrock","GetHeight") ||
           !Clean(typeof(WorldRegionMap),"get_BedrockMaterial") || !Clean(typeof(MafiMath),"RoundToInt","Lerp") ||
           !Clean(typeof(Tile2i),"get_CornerTile2f") || !Clean(typeof(Tile2f),"ExtendHeight") ||
           !Clean(typeof(Events),"Add","GetBackingArray","Clear","incVersion") ||
           AccessTools.DeclaredMethod(typeof(Events),"incVersion")?.GetMethodBody()?.GetILAsByteArray()?.Length!=1)return;
        var target=AccessTools.DeclaredMethod(typeof(Dust),"updateEnd");
        if(target?.GetMethodBody()?.GetILAsByteArray()?.Length!=213)return;
        h.Patch(target,prefix:new HarmonyMethod(typeof(DustRange),nameof(Update)));
        cap=1;
    }
}
