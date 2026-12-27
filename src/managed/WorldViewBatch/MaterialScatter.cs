using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Collections.ImmutableCollections;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Designation;
using Tile=Mafi.Tile2iAndIndex;
using Tiles=Mafi.Collections.ReadonlyCollections.ReadOnlyArraySlice<Mafi.Tile2iAndIndex>;

namespace CoISimProfiler;

// Only simulation-side listeners. Event subscribers, the order of
// designation state changes and all rendering callbacks remain unmodified.
internal static class MaterialScatter
{
    internal const int Land=1,Queue=2,ParallelQueue=4;
    private static int available,flags,groups,accepted,parallel,fallback,heights,soil,soilCalls;
    private static readonly Type recovery=typeof(TerrainManager).Assembly.GetType(
        "Mafi.Core.Terrain.Physics.TerrainDisruptionSimulator",true)!;
    private static readonly AccessTools.StructFieldRef<LystStruct<Tile>,int> length=
        AccessTools.StructFieldRefAccess<LystStruct<Tile>,int>("<Count>k__BackingField");
    private static readonly AccessTools.StructFieldRef<BitMap,ulong[]> bits=
        AccessTools.StructFieldRefAccess<BitMap,ulong[]>("m_data");
    private static readonly ParallelOptions workers=new ParallelOptions{MaxDegreeOfParallelism=4};
    private static readonly Tile[] tmp=new Tile[8192];
    internal static void BeginWindow()=>groups=accepted=parallel=fallback=heights=soil=soilCalls=0;
    internal static void Select(int requested)
    {
        if((uint)requested>7) throw new ArgumentOutOfRangeException(nameof(requested));
        flags=requested&available;
        BeginWindow();
    }
    internal static void Reset()
    {
        available=0;
        Select(0);
    }
    internal static string Report()=>FormattableString.Invariant(
        $"mc_cap={available} mc_mode={flags} mc_groups={groups} mc_accept={accepted} mc_parallel={parallel} mc_fallback={fallback} mc_heights={heights} mc_soil={soil} mc_layers={soilCalls}");

    // The four corners have whole-tile heights. Interpolation over this
    // 4x4 square produces exact 1/16-tile values even for negative slopes.
    private static bool Sample(ref DesignationData d,RelTile2i p,out HeightTilesF result)
    {
        result=default;
        if((uint)p.X>4 || (uint)p.Y>4) return false;
        int a=d.OriginTargetHeight.Value,b=d.PlusYTargetHeight.Value;
        int c=d.PlusXTargetHeight.Value,e=d.PlusXyTargetHeight.Value;
        const int bound=1<<18;
        if((uint)(a+bound)>2*bound || (uint)(b+bound)>2*bound ||
           (uint)(c+bound)>2*bound || (uint)(e+bound)>2*bound) return false;
        int left=a*4+(b-a)*p.Y,right=c*4+(e-c)*p.Y;
        result=new HeightTilesF(Fix32.FromRaw((left*4+(right-left)*p.X)<<6));
        ++heights;
        return true;
    }

    // Run after the original surface test, lazily built farmability
    // lookup and layer enumerator constructor (including Bedrock access).
    // Overflow, bedrock, and incomplete layer runs resume that untouched
    // enumerator. The native algorithm has two independent sums.
    private static bool Top(ref TileMaterialLayers layers,bool[] lookup,ThicknessTilesF limit,out ThicknessTilesF result)
    {
        result=default;
        ++soilCalls;
        int max=limit.Value.RawValue;
        if(max<=0) return false;
        int good=0,bad=0;
        for(int n=0;n<4 && n<layers.Count;n++)
        {
            uint raw=n switch { 0=>layers.First.RawData,1=>layers.Second.RawData,
                2=>layers.Third.RawData,_=>layers.Fourth.RawData };
            int id=(int)(raw&255),h=(int)(raw>>8);
            if((uint)id>=(uint)lookup.Length) return false;
            if(lookup[id])
            {
                if((good+=h)<max) continue;
                result=new ThicknessTilesF(Fix32.FromRaw(max-bad));
            }
            else
            {
                if((bad+=h)<max) continue;
                result=new ThicknessTilesF(Fix32.FromRaw(good));
            }
            ++soil;
            return true;
        }
        return false;
    }

    private static void Lane(LystStruct<Tile>[] queues,int current,int start,int n,int lane)
    {
        int slot=(current-1-((start+1+lane)&7))&63;
        ref var q=ref queues[slot];
        var data=q.GetBackingArray();
        int p=q.Count;
        for(int i=lane;i<n;i+=8) data[p++]=tmp[i];
        length(ref q)=p;
    }
    private static void Fan(LystStruct<Tile>[] queues,int current,int start,int n)
    {
        Parallel.For(0,4,workers,i=>{
            Lane(queues,current,start,n,i*2);
            Lane(queues,current,start,n,i*2+1);
        });
    }
    private static bool Scatter(Tile[] data,int begin,int count,ref BitMap seen,ref int total,int current,LystStruct<Tile>[] queues)
    {
        if(count<16 || count>tmp.Length || (uint)current>=64 || queues.Length!=64) return false;
        for(int i=0;i<8;i++)
            if(ReferenceEquals(queues[(current-1-i)&63].GetBackingArray(),data)) return false;
        if(LayerCycle.QueueEnabled && count>=32)
        {
            int before=total;
            if(LayerCycle.Enqueue(new Tiles(data,begin,count),ref seen,ref total,current,queues))
            {
                ++groups;
                accepted+=total-before;
                return true;
            }
        }
        var words=bits(ref seen);
        int end=begin+count;
        for(int i=begin;i<end;i++)
            if((uint)data[i].IndexRaw>=(uint)seen.Size) return false;
        // Eight consecutive ranks always land in eight distinct queues.
        // Preserve the exact first occurrence order, including duplicate
        // tiles, before assigning any write-only lane to another thread.
        int n=0;
        for(int i=begin;i<end;i++)
        {
            int id=data[i].IndexRaw;
            ref ulong word=ref words[id>>6];
            ulong mask=1UL<<id;
            if((word&mask)!=0) continue;
            word|=mask;
            tmp[n++]=data[i];
        }
        ++groups;
        accepted+=n;
        int start=total;
        total+=n;
        if(n==0) return true;
        bool ready=n>=8;
        for(int lane=0;ready && lane<8;lane++)
        {
            int slot=(current-1-((start+1+lane)&7))&63;
            ref var q=ref queues[slot];
            var a=q.GetBackingArray();
            if(a==null || a.Length-q.Count<((n+7-lane)>>3)) { ready=false; break; }
            for(int k=0;k<lane;k++)
                if(ReferenceEquals(a,queues[(current-1-((start+1+k)&7))&63].GetBackingArray()))
                { ready=false; break; }
        }
        if(!ready)
        {
            // Preserve every original growth boundary, including empty lists.
            ++fallback;
            for(int i=0;i<n;i++) queues[(current-1-((start+1+i)&7))&63].Add(tmp[i]);
        }
        else if(n>=512 && (flags&ParallelQueue)!=0)
        {
            ++parallel;
            Fan(queues,current,start,n);
        }
        else for(int lane=0;lane<8;lane++) Lane(queues,current,start,n,lane);
        return true;
    }

    private static IEnumerable<CodeInstruction> Use(IEnumerable<CodeInstruction> instructions,
        MethodBase __originalMethod,ILGenerator generator)
    {
        var c=instructions.ToList();
        bool queue=__originalMethod.DeclaringType==recovery;
        bool farm=__originalMethod.DeclaringType==typeof(FarmableManager);
        if(farm && (c.Count!=130 || (c[77].operand as MethodInfo)?.Name!="EnumerateLayers" ||
           (c[116].operand as LocalBuilder)?.LocalIndex!=6) ||
           (!queue && !farm && c.Count!=51)) throw new NotSupportedException("Material subscriber layout");
        int insertion=farm?82:0;
        var original=generator.DefineLabel();
        var gate=CodeInstruction.LoadField(typeof(MaterialScatter),nameof(flags)).MoveLabelsFrom(c[insertion]);
        c[insertion].labels.Add(original);
        var add=new List<CodeInstruction>{gate,new CodeInstruction(OpCodes.Ldc_I4,queue?Queue:Land),
            new CodeInstruction(OpCodes.And),new CodeInstruction(OpCodes.Brfalse,original)};
        if(queue)
        {
            foreach(string field in new[]{"m_array","m_startIndex","m_count"})
            {
                add.Add(new CodeInstruction(OpCodes.Ldarga_S,(byte)1));
                add.Add(CodeInstruction.LoadField(typeof(Tiles),field));
            }
            foreach(string field in new[]{"m_isTileInQueue","m_tilesInQueueCount","m_currentQueueIndex","m_updatesQueue"})
            {
                add.Add(new CodeInstruction(OpCodes.Ldarg_0));
                add.Add(CodeInstruction.LoadField(recovery,field,field=="m_isTileInQueue" || field=="m_tilesInQueueCount"));
            }
            add.Add(CodeInstruction.Call(typeof(MaterialScatter),nameof(Scatter)));
            add.Add(new CodeInstruction(OpCodes.Brfalse,original));
        }
        else
        {
            var value=generator.DeclareLocal(farm?typeof(ThicknessTilesF):typeof(HeightTilesF));
            if(farm)
            {
                add.Add(c[116].Clone());
                add.Add(CodeInstruction.LoadField(typeof(TerrainLayerEnumerator),"m_layersData",true));
                add.Add(new CodeInstruction(OpCodes.Ldarg_0));
                add.Add(CodeInstruction.LoadField(typeof(FarmableManager),"m_isFarmableLookup",true));
                add.Add(CodeInstruction.LoadField(typeof(ImmutableArray<bool>),"m_items"));
                add.Add(new CodeInstruction(OpCodes.Ldarg_2));
            }
            else
            {
                add.Add(new CodeInstruction(OpCodes.Ldarg_0));
                add.Add(CodeInstruction.LoadField(typeof(TerrainDesignation),"<Data>k__BackingField",true));
                add.Add(new CodeInstruction(OpCodes.Ldarg_1));
            }
            add.Add(new CodeInstruction(OpCodes.Ldloca,value));
            add.Add(CodeInstruction.Call(typeof(MaterialScatter),farm?nameof(Top):nameof(Sample)));
            add.Add(new CodeInstruction(OpCodes.Brfalse,original));
            add.Add(new CodeInstruction(OpCodes.Ldloc,value));
        }
        add.Add(new CodeInstruction(OpCodes.Ret));
        c.InsertRange(insertion,add);
        return c;
    }

    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(TerrainManager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        void Patch(MethodInfo m)=>h.Patch(m,transpiler:new HarmonyMethod(typeof(MaterialScatter),nameof(Use)){priority=Priority.Last});
        var height=AccessTools.DeclaredMethod(typeof(TerrainDesignation),"GetTargetHeightAt",new[]{typeof(RelTile2i)});
        var farm=AccessTools.DeclaredMethod(typeof(FarmableManager),"GetFarmableThickness");
        if(new[]{height,farm,AccessTools.DeclaredMethod(typeof(TerrainDesignation),"get_Data"),
            AccessTools.DeclaredMethod(typeof(TerrainLayerEnumerator),"MoveNext"),
            AccessTools.DeclaredMethod(typeof(TerrainLayerEnumerator),"get_Current")}
            .All(m=>m!=null && !(Harmony.GetPatchInfo(m)?.Owners.Count>0)))
        {
            Patch(height);
            Patch(farm);
            available|=Land;
        }
        var queue=AccessTools.DeclaredMethod(recovery,"tryQueueNewTileBatch");
        var p=Harmony.GetPatchInfo(queue);
        if(p!=null && p.Transpilers.Any(x=>x.PatchMethod.DeclaringType==typeof(EndCompact)) &&
           p.Transpilers.All(x=>x.PatchMethod.DeclaringType==typeof(EndCompact) || x.PatchMethod.DeclaringType==typeof(MaterialWave)) &&
           !(Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(LystStruct<Tile>),"Add"))?.Owners.Count>0))
        {
            Patch(queue);
            available|=Queue|ParallelQueue;
        }
    }
}
