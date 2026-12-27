using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Collections.ImmutableCollections;
using Mafi.Core.Products;
using Mafi.Core.Terrain;
using Areas=Mafi.Core.Terrain.Designation.TerrainDesignationsManager;
using Layer=Mafi.Core.Terrain.TerrainMaterialThicknessSlim;
using Tiles=Mafi.Collections.ReadonlyCollections.ReadOnlyArraySlice<Mafi.Tile2iAndIndex>;

namespace CoISimProfiler;

// Only simulator-side subscribers. No change to the material event,
// its recipient list, or the terrain renderer.
internal static class MaterialWave
{
    internal const int Queue=1, AreasFilter=2, Merge=4;
    private static int mode,tiles,queued,visits,skips,attempted,merged,largest,high;
    private static long queueTicks,areaTicks;
    private static readonly Type recovery=typeof(TerrainManager).Assembly.GetType(
        "Mafi.Core.Terrain.Physics.TerrainDisruptionSimulator",true)!;
    internal static void Select(int options)
    {
        if((options&~7)!=0) throw new ArgumentOutOfRangeException(nameof(options));
        mode=options;
        BeginWindow();
    }
    internal static void BeginWindow()
    {
        tiles=queued=visits=skips=attempted=merged=largest=high=0;
        queueTicks=areaTicks=0;
    }
    internal static void Reset()=>Select(0);
    internal static string Report()=>FormattableString.Invariant(
        $"mt_mode={mode} mt_tiles={tiles} mt_queued={queued} mt_visits={visits} mt_skips={skips} mt_try={attempted} mt_merge={merged} mt_peak={largest} mt_sample={high} mt_queue_ms={queueTicks*1000.0/Stopwatch.Frequency:F4} mt_areas_ms={areaTicks*1000.0/Stopwatch.Frequency:F4}");

    private static void StartQueue(Tiles __0,out long __state)
    {
        tiles+=__0.Length;
        if(__0.Length>0)
        {
            largest=Math.Max(largest,__0.Length);
            high=Math.Max(high,__0[__0.Length-1].IndexRaw);
        }
        __state=Stopwatch.GetTimestamp();
    }
    private static void StartAreas(Tiles __0,out long __state)
    {
        visits+=__0.Length;
        __state=Stopwatch.GetTimestamp();
    }
    private static void StopQueue(long __state)=>queueTicks+=Stopwatch.GetTimestamp()-__state;
    private static void StopAreas(long __state)=>areaTicks+=Stopwatch.GetTimestamp()-__state;

    private static bool Enqueue(Tiles input,ref BitMap seen,ref int total,int current,LystStruct<Tile2iAndIndex>[] queues)
    {
        int before=total;
        if(LayerCycle.Enqueue(input,ref seen,ref total,current,queues))
        {
            queued+=total-before;
            return true;
        }
        if((mode&Queue)==0 || input.Length<8 || (uint)current>=64 || queues.Length!=64) return false;
        int initial=total;
        foreach(var tile in input)
        {
            if(!seen.SetBitReportChanged(tile.IndexRaw)) continue;
            int slot=(current-1-((++total)&7))&63;
            queues[slot].Add(tile);
        }
        queued+=total-initial;
        return true;
    }
    private static IEnumerable<CodeInstruction> QueueLoop(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=14 || (c[9].operand as MethodInfo)?.Name!="tryQueueNewTile")
            throw new NotSupportedException("Material queue");
        var original=generator.DefineLabel();
        c[0].labels.Add(original);
        c.InsertRange(0,new[]{new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.LoadField(recovery,"m_isTileInQueue",true),
            new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.LoadField(recovery,"m_tilesInQueueCount",true),
            new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.LoadField(recovery,"m_currentQueueIndex"),
            new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.LoadField(recovery,"m_updatesQueue"),
            CodeInstruction.Call(typeof(MaterialWave),nameof(Enqueue)),new CodeInstruction(OpCodes.Brfalse,original),
            new CodeInstruction(OpCodes.Ret)});
        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Set(ref BitMap map,int index)=>(uint)index<(uint)map.Size && map.IsSet(index);

    // Read the current bitmap for each tile. An accepted change may
    // synchronously create or remove a designation for the next tile.
    private static bool Relevant(ref BitMap map,int width,Tile2iAndIndex tile)
    {
        if((mode&AreasFilter)==0) return true;
        int i=(tile.X>>2)+(tile.Y>>2)*width;
        if(Set(ref map,i)) return true;
        if((tile.X&3)==0)
        {
            if(Set(ref map,i-1)) return true;
            if((tile.Y&3)==0 && Set(ref map,i-width-1)) return true;
        }
        if((tile.Y&3)==0 && Set(ref map,i-width)) return true;
        ++skips;
        return false;
    }
    private static IEnumerable<CodeInstruction> AreaLoop(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=15 || (c[10].operand as MethodInfo)?.Name!="tileChangedInternal")
            throw new NotSupportedException("Material areas");
        var next=generator.DefineLabel();
        c[11].labels.Add(next);
        c.InsertRange(7,new[]{new CodeInstruction(OpCodes.Ldarg_0),
            CodeInstruction.LoadField(typeof(Areas),"m_nonTerraformingDesignationsBitmap",true),
            new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.LoadField(typeof(Areas),"m_designationBitmapWidth"),
            new CodeInstruction(OpCodes.Ldloc_1),CodeInstruction.Call(typeof(MaterialWave),nameof(Relevant)),
            new CodeInstruction(OpCodes.Brfalse,next)});
        return c;
    }

    // Transfer within the layer array only when the entire converted
    // amount fits in an existing neighbor. No layer split, deletion or
    // overflow handling is delegated to this path.
    private static bool Move(ref TileMaterialLayers layers,ThicknessTilesF[] rates,
        ImmutableArray<TerrainMaterialSlimId> targets,ThicknessTilesF depth,ThicknessTilesF limit,
        out Layer prior,out ThicknessTilesF amount)
    {
        ++attempted;
        prior=default;
        amount=default;
        int index=0,remaining=depth.Value.RawValue;
        if(layers.Count<=0) return false;
        while(true)
        {
            prior=At(ref layers,index);
            amount=rates[prior.RawData&255];
            if(amount.Value.RawValue>0) break;
            remaining-=(int)(prior.RawData>>8);
            if(remaining<=0 || ++index>=4 || index>=layers.Count) return false;
        }
        var target=targets[(int)(prior.RawData&255)];
        int n=amount.Value.RawValue;
        ref Layer source=ref At(ref layers,index);
        uint original=source.RawData;
        int thickness=(int)(original>>8);
        if(thickness<=n) return false;
        int to=index-1;
        if(to<0 || (At(ref layers,to).RawData&255)!=target.Value)
        {
            to=index+1;
            if(to>=4 || to>=layers.Count || thickness>limit.Value.RawValue ||
               (At(ref layers,to).RawData&255)!=target.Value) return false;
        }
        ref Layer destination=ref At(ref layers,to);
        if((destination.RawData>>8)+n>0xffffff) return false;
        uint delta=(uint)n<<8;
        source=new Layer(original-delta);
        destination=new Layer(destination.RawData+delta);
        ++merged;
        return true;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref Layer At(ref TileMaterialLayers layers,int index)
    {
        if(index==0) return ref layers.First;
        if(index==1) return ref layers.Second;
        if(index==2) return ref layers.Third;
        return ref layers.Fourth;
    }

    private static IEnumerable<CodeInstruction> Recovery(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=97 || (c[47].operand as MethodInfo)?.Name!="ConvertMaterialInFirstLayer" ||
           (c[56].operand as MethodInfo)?.Name!="ConvertMaterialInSecondLayer" ||
           (c[73].operand as MethodInfo)?.Name!="ConvertMaterialInFourthLayer" ||
           (c[46].operand as FieldInfo)?.Name!="MAX_THICKNESS_TO_MERGE" ||
           (c[45].opcode!=OpCodes.Ldloc_3) || (c[44].operand as LocalBuilder)?.LocalIndex!=4 ||
           (c[75].operand as LocalBuilder)?.LocalIndex!=8) throw new NotSupportedException("Recovery merge");
        var map=typeof(TerrainManager);
        var data=AccessTools.Inner(map,"TerrainData");
        var original=generator.DefineLabel();
        var finish=generator.DefineLabel();
        c[0].labels.Add(original);
        c[76].labels.Add(finish);
        c.InsertRange(0,new[]{
            CodeInstruction.LoadField(typeof(MaterialWave),nameof(mode)),new CodeInstruction(OpCodes.Ldc_I4_4),
            new CodeInstruction(OpCodes.And),new CodeInstruction(OpCodes.Brfalse,original),
            new CodeInstruction(OpCodes.Ldarg_0),c[1].Clone(),CodeInstruction.LoadField(map,"m_data",true),
            CodeInstruction.LoadField(data,"MaterialLayers"),new CodeInstruction(OpCodes.Ldarg_1),c[6].Clone(),
            new CodeInstruction(OpCodes.Ldelema,typeof(TileMaterialLayers)),new CodeInstruction(OpCodes.Ldarg_2),
            new CodeInstruction(OpCodes.Ldarg_0),c[1].Clone(),c[30].Clone(),CodeInstruction.LoadField(recovery,"MAX_RECOVERY_DEPTH"),
            c[46].Clone(),new CodeInstruction(OpCodes.Ldloca_S,(byte)2),new CodeInstruction(OpCodes.Ldloca_S,(byte)3),
            CodeInstruction.Call(typeof(MaterialWave),nameof(Move)),
            new CodeInstruction(OpCodes.Brfalse,original),
            new CodeInstruction(OpCodes.Ldarg_0),c[1].Clone(),CodeInstruction.LoadField(map,"m_data",true),
            CodeInstruction.LoadField(data,"ChangedTiles",true),new CodeInstruction(OpCodes.Ldarg_1),c[6].Clone(),
            new CodeInstruction(OpCodes.Call,AccessTools.DeclaredMethod(typeof(BitMap),"SetBit")),
            new CodeInstruction(OpCodes.Ldarg_0),c[1].Clone(),new CodeInstruction(OpCodes.Ldarg_1),
            CodeInstruction.Call(map,"addDeferredMaterialChange"),CodeInstruction.LoadField(typeof(ThicknessTilesF),"Zero"),
            new CodeInstruction(OpCodes.Br,finish)});
        return c;
    }

    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(TerrainManager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))
            throw new NotSupportedException("Unknown material wave");
        var map=typeof(TerrainManager);
        foreach(var v in new (Type type,string name,int size)[]{
            (recovery,"tryQueueNewTileBatch",41),(recovery,"tryQueueNewTile",80),(recovery,"recoverTile",295),
            (recovery,"getLayerIndexToRecover",306),(recovery,"getLayer",68),
            (typeof(Areas),"onMaterialChangedBatch",42),(typeof(Areas),"tileChangedInternal",113),
            (typeof(Areas),"onTileChanged",171),(typeof(Areas),"designationOriginToIndex",25),
            (typeof(Mafi.Core.Terrain.Designation.TerrainDesignation),"GetOrigin",24),
            (map,"ConvertMaterialInFirstLayer",108),(map,"ConvertMaterialInSecondLayer",108),
            (map,"ConvertMaterialInThirdLayer",108),(map,"ConvertMaterialInFourthLayer",106),
            (map,"convertMaterialInFirstLayer",218),(map,"convertMaterialInSecondLayer",407),
            (map,"convertMaterialInThirdLayer",407),(map,"convertMaterialInFourthLayer",329),
            (map,"get_TileLayersData",17),(map,"addDeferredMaterialChange",35)})
        {
            var m=AccessTools.DeclaredMethod(v.type,v.name);
            if(m==null || m.GetMethodBody()?.GetILAsByteArray()?.Length!=v.size || Harmony.GetPatchInfo(m)?.Owners.Count>0)
                throw new NotSupportedException("Changed material target "+v.name);
        }
        var self=typeof(MaterialWave);
        h.Patch(AccessTools.DeclaredMethod(recovery,"tryQueueNewTileBatch"),new HarmonyMethod(self,nameof(StartQueue)),
            new HarmonyMethod(self,nameof(StopQueue)),new HarmonyMethod(self,nameof(QueueLoop)));
        h.Patch(AccessTools.DeclaredMethod(typeof(Areas),"onMaterialChangedBatch"),new HarmonyMethod(self,nameof(StartAreas)),
            new HarmonyMethod(self,nameof(StopAreas)),new HarmonyMethod(self,nameof(AreaLoop)));
        h.Patch(AccessTools.DeclaredMethod(recovery,"recoverTile"),transpiler:new HarmonyMethod(self,nameof(Recovery)));
    }
}
