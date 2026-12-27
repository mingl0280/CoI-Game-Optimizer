using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Collections.ImmutableCollections;
using Mafi.Core.Products;
using Mafi.Core.Terrain;
using Layer=Mafi.Core.Terrain.TerrainMaterialThicknessSlim;
using Tile=Mafi.Tile2iAndIndex;
using Receivers=Mafi.Option<Mafi.Event<Mafi.Core.Terrain.MaterialConversionResult>>;

namespace CoISimProfiler;

// b640 only. Install after MaterialWave and ServiceSpan. Keep rate updates,
// Queue[64] rollover, sorting, and all event-bearing tiles in the game body.
internal static class TerrainBurst
{
    private static readonly Type simulation=typeof(TerrainManager).Assembly.GetType(
        "Mafi.Core.Terrain.Physics.TerrainDisruptionSimulator",true)!;
    private static bool available;
    private static int mode,rows,merges,misses,native,events,batches,prepared;
    private static long wait;
    private delegate bool Restore(object simulation,Tile tile,ThicknessTilesF[] rates);
    private static Restore recover=null!;
    private static Planner? worker;

    internal static void Select(int requested)
    {
        if((uint)requested>2) throw new ArgumentOutOfRangeException(nameof(requested));
        mode=available?requested:0;
        BeginWindow();
    }
    internal static void BeginWindow()
    {
        rows=merges=misses=native=events=batches=prepared=0;
        wait=0;
    }
    internal static void Reset()
    {
        Select(0);
        worker?.Dispose();
        worker=null;
        recover=null!;
        available=false;
    }
    internal static string Report()=>FormattableString.Invariant(
        $"tb_cap={(available?1:0)} tb_mode={mode} tb_rows={rows} tb_merge={merges} tb_empty={misses} tb_native={native} tb_call={events} tb_batches={batches} tb_prepared={prepared} tb_wait_ms={wait*1000.0/Stopwatch.Frequency:F4}");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref Layer At(ref TileMaterialLayers l,int i)
    {
        if(i==0) return ref l.First;
        if(i==1) return ref l.Second;
        if(i==2) return ref l.Third;
        return ref l.Fourth;
    }

    private struct Move
    {
        internal const int None=0, Original=-1, Callback=-2;
        // Positive transfer encoded in the same units as Layer.RawData.
        internal int Kind;
        internal uint Delta;
        internal int From,To;
    }

    private struct Input
    {
        internal Tile[] Tiles;
        internal ushort[] Flags;
        internal TileMaterialLayers[] Layers;
        internal ThicknessTilesF[] Dry,Wet;
        internal TerrainMaterialSlimId[] Targets;
        internal Receivers[] Calls;
        internal int Depth,Limit;

        // No world or queue mutations. Map layers may have an overflow chain
        // beyond layer 4. Such a chain is never touched by a direct move.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Classify(int raw,ref Move m)
        {
            m.Kind=Move.Callback;
            if((uint)raw>=(uint)Flags.Length || (uint)raw>=(uint)Layers.Length) return;
            ref var l=ref Layers[raw];
            if(l.Count<=0) return;
            var rates=(Flags[raw]&4)==0?Dry:Wet;
            int from=0,remaining=Depth;
            for(;;)
            {
                uint src=At(ref l,from).RawData;
                int id=(int)(src&255),thickness=(int)(src>>8);
                if((uint)id>=(uint)rates.Length) return;
                int amount=rates[id].Value.RawValue;
                if(amount>0)
                {
                    if((uint)id>=(uint)Calls.Length || Calls[id].HasValue || (uint)id>=(uint)Targets.Length) return;
                    m.Kind=Move.Original;
                    if(thickness<=amount) return;
                    int target=Targets[id].Value;
                    int to=from-1;
                    if(to<0 || (At(ref l,to).RawData&255)!=target)
                    {
                        to=from+1;
                        if(to>=4 || to>=l.Count || thickness>Limit || (At(ref l,to).RawData&255)!=target) return;
                    }
                    if((At(ref l,to).RawData>>8)+amount>0xffffff) return;
                    m.Kind=1;
                    m.Delta=(uint)amount<<8;
                    m.From=from;
                    m.To=to;
                    return;
                }
                remaining-=thickness;
                if(remaining<=0 || ++from>=4 || from>=l.Count) break;
            }
            m.Kind=Move.None;
        }

        internal void Range(int first,int begin,int end,Move[] output)
        {
            for(int i=begin;i<end;i++)
                Classify(Tiles[i].IndexRaw,ref output[i-first]);
        }
    }

    // Optional second reader, one rendezvous per sorted chunk. The worker
    // holds no references to a world between batches and never calls Mafi.
    private sealed class Planner : IDisposable
    {
        private readonly AutoResetEvent go=new AutoResetEvent(false),done=new AutoResetEvent(false);
        private readonly Thread thread;
        private volatile bool stop;
        private bool failed;
        private Input input;
        private int first,mid,end;
        internal readonly Move[] Moves=new Move[1024];
        internal Planner()
        {
            thread=new Thread(Run){IsBackground=true,Name="CoISimLab.MaterialPlan"};
            thread.Start();
        }
        private void Run()
        {
            while(true)
            {
                go.WaitOne();
                if(stop) return;
                try { input.Range(first,mid,end,Moves); }
                catch(Exception) { failed=true; }
                finally { input=default; done.Set(); }
            }
        }
        internal bool Plan(ref Input q,int a,int b)
        {
            first=a;
            end=b;
            mid=a+((b-a)>>1);
            failed=false;
            input=q;
            go.Set();
            try { q.Range(first,first,mid,Moves); }
            finally
            {
                long start=Stopwatch.GetTimestamp();
                done.WaitOne();
                wait+=Stopwatch.GetTimestamp()-start;
            }
            return !failed;
        }
        public void Dispose()
        {
            stop=true;
            go.Set();
            thread.Join();
            go.Dispose();
            done.Dispose();
        }
    }

    private static int Sweep(object owner,Tile[] sorted,int first,int end,int start,ref int count,
        ulong[] inQueue,ushort[] flags,TileMaterialLayers[] layers,ulong[] changed,ulong[] pending,
        Lyst<Tile> deferred,ThicknessTilesF[] dry,ThicknessTilesF[] wet,TerrainMaterialSlimId[] targets,
        Receivers[] callbacks,ThicknessTilesF depth,ThicknessTilesF limit)
    {
        var q=new Input{Tiles=sorted,Flags=flags,Layers=layers,Dry=dry,Wet=wet,Targets=targets,
            Calls=callbacks,Depth=depth.Value.RawValue,Limit=limit.Value.RawValue};
        Move[]? plan=null;
        if(mode==2 && first==start && end-first>=512 && end-first<=1024)
        {
            var p=worker??=new Planner();
            if(p.Plan(ref q,first,end))
            {
                plan=p.Moves;
                ++batches;
            }
        }
        Move m=default;
        int prev=-1;
        for(int i=first;i<end;++i)
        {
            var tile=sorted[i];
            int raw=tile.IndexRaw;
            if(plan!=null && raw<=prev) plan=null; // Duplicate or unsorted input: re-read.
            if(plan==null) q.Classify(raw,ref m);
            else
            {
                m=plan[i-first];
                prev=raw;
                ++prepared;
            }
            ++rows;
            if(m.Kind==Move.Callback)
            {
                // The original IL handles this tile, including the decrement
                // and callback. Re-enter with fresh arrays and no saved plan.
                ++events;
                return i;
            }
            int word=raw>>6;
            ulong mask=1UL<<raw;
            inQueue[word]&=~mask;
            --count;
            if(m.Kind==Move.None) { ++misses; continue; }
            if(m.Kind==Move.Original)
            {
                ++native;
                recover(owner,tile,(flags[raw]&4)==0?dry:wet);
                continue;
            }
            ref var l=ref layers[raw];
            ref Layer src=ref At(ref l,m.From);
            ref Layer dst=ref At(ref l,m.To);
            src=new Layer(src.RawData-m.Delta);
            dst=new Layer(dst.RawData+m.Delta);
            changed[word]|=mask;
            if((pending[word]&mask)==0)
            {
                pending[word]|=mask;
                deferred.Add(tile);
            }
            ++merges;
        }
        return end;
    }

    private static IEnumerable<CodeInstruction> Chunk(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=113 || c[50].opcode!=OpCodes.Ldloc_S || c[51].opcode!=OpCodes.Ldloc_S ||
           (c[58].operand as MethodInfo)?.Name!="ClearBit" || (c[69].operand as MethodInfo)?.Name!="IsOcean" ||
           (c[80].operand as MethodInfo)?.Name!="recoverTile" || c[88].opcode!=OpCodes.Blt ||
           c[89].opcode!=OpCodes.Ldloc_3 || c[50].labels.Count!=1)
            throw new NotSupportedException("Disruption chunk");
        var body=generator.DefineLabel();
        var finish=generator.DefineLabel();
        var map=typeof(TerrainManager);
        var data=AccessTools.Inner(map,"TerrainData");
        CodeInstruction Field(Type t,string name,bool addr=false)=>CodeInstruction.LoadField(t,name,addr);
        CodeInstruction Self()=>new CodeInstruction(OpCodes.Ldarg_0);
        CodeInstruction Terrain()=>Field(simulation,"m_terrainManager");
        CodeInstruction Data()=>Field(map,"m_data",true);
        CodeInstruction Bits()=>Field(typeof(BitMap),"m_data");
        var gate=Field(typeof(TerrainBurst),nameof(mode)).MoveLabelsFrom(c[50]);
        c[50].labels.Add(body);
        c[89].labels.Add(finish);
        c.InsertRange(50,new[]{
            gate,new CodeInstruction(OpCodes.Brfalse,body),
            Self(),c[50].Clone(),c[51].Clone(),c[87].Clone(),Self(),c[47].Clone(),
            Self(),Field(simulation,"m_tilesInQueueCount",true),
            Self(),Field(simulation,"m_isTileInQueue",true),Bits(),
            Self(),Terrain(),Data(),Field(data,"Flags"),
            Self(),Terrain(),Data(),Field(data,"MaterialLayers"),
            Self(),Terrain(),Data(),Field(data,"ChangedTiles",true),Bits(),
            Self(),Terrain(),Field(map,"m_deferredMaterialBitmap",true),Bits(),
            Self(),Terrain(),Field(map,"m_deferredMaterialChangedTiles"),
            Self(),Field(simulation,"m_recoveryPerMaterial"),
            Self(),Field(simulation,"m_recoveryPerMaterialUnderWater"),
            Self(),Terrain(),Field(map,"<RecoveredMaterialIds>k__BackingField",true),
            Field(typeof(ImmutableArray<TerrainMaterialSlimId>),"m_items"),
            Self(),Field(simulation,"m_disruptionRecoveryCallbacks"),
            Field(simulation,"MAX_RECOVERY_DEPTH"),Field(simulation,"MAX_THICKNESS_TO_MERGE"),
            CodeInstruction.Call(typeof(TerrainBurst),nameof(Sweep)),c[48].Clone(),c[51].Clone(),
            c[87].Clone(),new CodeInstruction(OpCodes.Bge,finish)
        });
        return c;
    }

    private static bool Unchanged(MethodInfo m,Type? allowed=null)
    {
        var p=Harmony.GetPatchInfo(m);
        return p==null || (p.Prefixes.Count==0 && p.Postfixes.Count==0 && p.Finalizers.Count==0 &&
            p.Transpilers.All(t=>allowed!=null && t.PatchMethod.DeclaringType==allowed));
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(TerrainManager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        var update=AccessTools.DeclaredMethod(simulation,"Update");
        var tile=AccessTools.DeclaredMethod(simulation,"recoverTile");
        if(!Unchanged(update,typeof(ServiceSpan)) || !Unchanged(tile,typeof(MaterialWave)) ||
           !Unchanged(AccessTools.DeclaredMethod(simulation,"getLayerIndexToRecover")) ||
           !Unchanged(AccessTools.DeclaredMethod(simulation,"getLayer")) ||
           !Unchanged(AccessTools.DeclaredMethod(typeof(TerrainManager),"IsOcean",new[]{typeof(Tile2iIndex)}))) return;
        foreach(string name in new[]{"ConvertMaterialInFirstLayer","ConvertMaterialInSecondLayer",
            "ConvertMaterialInThirdLayer","ConvertMaterialInFourthLayer","convertMaterialInFirstLayer",
            "convertMaterialInSecondLayer","convertMaterialInThirdLayer","convertMaterialInFourthLayer",
            "get_TileLayersData","get_RecoveredMaterialIds","addDeferredMaterialChange"})
            if(!Unchanged(AccessTools.DeclaredMethod(typeof(TerrainManager),name))) return;
        var f=new DynamicMethod("TerrainBurst_Fallback",typeof(bool),new[]{typeof(object),typeof(Tile),
            typeof(ThicknessTilesF[])},typeof(TerrainBurst),true);
        var il=f.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass,simulation);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call,tile);
        il.Emit(OpCodes.Ret);
        recover=(Restore)f.CreateDelegate(typeof(Restore));
        h.Patch(update,transpiler:new HarmonyMethod(typeof(TerrainBurst),nameof(Chunk)){priority=Priority.Last});
        available=true;
    }
}
