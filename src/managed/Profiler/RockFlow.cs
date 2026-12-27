using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Terrain;
using Tile=Mafi.Tile2iAndIndex;
using Tiles=Mafi.Collections.ReadonlyCollections.ReadOnlyArraySlice<Mafi.Tile2iAndIndex>;
using Queue=Mafi.Collections.Queueue<Mafi.Tile2iAndIndex>;
using Limits=Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.MinMaxPair<Mafi.ThicknessTilesF>>;

namespace CoISimProfiler;

// The order of changed tiles, RNG draws and layer edits is observable. Process
// the actual b640 queue in place. A successful fall can enqueue eight more
// tiles or change one of the next iteration's heights. Never buffer writes.
internal static partial class RockFlow
{
    private static readonly Type physics=typeof(TerrainManager).Module.ResolveType(
        typeof(TerrainManager).Module.ResolveMethod(0x060055bc)!.DeclaringType!.MetadataToken)!;
    private static readonly AccessTools.FieldRef<TerrainManager,TerrainManager.TerrainData> world=
        AccessTools.FieldRefAccess<TerrainManager,TerrainManager.TerrainData>("m_data");
    private static readonly AccessTools.FieldRef<TerrainManager,BitMap> suppressed=
        AccessTools.FieldRefAccess<TerrainManager,BitMap>("m_physicsSuppressedTiles");
    private static readonly AccessTools.StructFieldRef<BitMap,ulong[]> bits=
        AccessTools.StructFieldRefAccess<BitMap,ulong[]>("m_data");
    private static readonly AccessTools.FieldRef<Queue,Tile[]> content=AccessTools.FieldRefAccess<Queue,Tile[]>("m_array");
    private static readonly AccessTools.FieldRef<Queue,int> count=AccessTools.FieldRefAccess<Queue,int>("m_count");
    private static readonly AccessTools.FieldRef<Queue,int> tail=AccessTools.FieldRefAccess<Queue,int>("m_tail");
    private static int available,mode,thread,visits,processed,ignored,added,seen,attempted,falls,offMap,held;
    private static Solver? active;
    internal static void Begin()
    {
        thread=Environment.CurrentManagedThreadId;
        visits=processed=ignored=added=seen=attempted=falls=offMap=held=0;
        Native.Begin();
    }
    internal static void Select(int request) { mode=available&request; Begin(); }
    internal static void Reset()
    {
        active=null; available=mode=thread=0;
        Native.Reset();
    }
    internal static string Report()=>FormattableString.Invariant(
        $"rf_cap={available} rf_mode={mode} rf_queue={visits} rf_cells={processed} rf_ignore={ignored} rf_add={added} rf_batch={seen} rf_call={attempted} rf_fall={falls} rf_edge={offMap} rf_held={held}");

    private sealed partial class Solver
    {
        internal readonly object Owner;
        internal readonly TerrainManager Terrain;
        internal readonly Queue Pending;
        internal readonly uint Ignore,Queued;
        internal readonly IRandom Rng;
        internal readonly Limits Ranges;
        internal readonly Action<Tile,int> Original;
        internal readonly Func<Tile,Tile,ThicknessTilesF,bool> Move;
        internal readonly Action<Tile> Uphill,Push;
        internal readonly Action<Tile,HeightTilesF> Boundary;
        internal readonly HeightTilesF Cap;
        internal Solver(object owner)
        {
            Owner=owner;
            T Get<T>(string k)=>(T)AccessTools.Field(physics,k).GetValue(owner)!;
            T Call<T>(string k) where T:Delegate=>(T)Delegate.CreateDelegate(typeof(T),owner,AccessTools.DeclaredMethod(physics,k));
            Terrain=Get<TerrainManager>("m_terrainManager");
            Pending=Get<Queue>("m_tilesToUpdate");
            Ignore=Get<uint>("m_tileMaskIgnore");
            Queued=Get<uint>("m_tileMaskAlreadyQueued");
            Rng=Get<IRandom>("m_random");
            Ranges=Get<Limits>("m_collapseHeightDiffsCache");
            Cap=Get<HeightTilesF>("MAX_HEIGHT_AT_BOUNDARY");
            Original=Call<Action<Tile,int>>("<Update>g__processTile|56_0");
            Move=Call<Func<Tile,Tile,ThicknessTilesF,bool>>("simulateTerrainFall");
            Uphill=Call<Action<Tile>>("tryQueueNewUphillTile");
            Push=Call<Action<Tile>>("tryQueueNewTile");
            Boundary=Call<Action<Tile,HeightTilesF>>("enforceMaxHeight");
        }
        internal bool Valid()
        {
            ref var d=ref world(Terrain);
            return Ignore!=0 && Queued!=0 && (Queued&~65535u)==0 && (Queued&d.SavedFlagsMask)==0 &&
                d.Width>2 && d.Width==Terrain.TerrainWidth && d.Flags!=null && d.Heights!=null &&
                d.Flags.Length==d.Heights.Length && d.Flags.Length==d.MaterialLayers.Length && Pending!=null && Rng!=null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Sample(Tile center,int i,int delta,ushort[] flags,HeightTilesF[] heights,
            ref int lo,ref int hi,ref int l,ref int h)
        {
            int f=flags[i];
            if((f&Ignore)!=0)
            {
                if((f&1)!=0) Boundary(center,Cap);
                return;
            }
            int y=heights[i].Value.RawValue;
            if(y<lo) { lo=y; l=delta; }
            else if(y>hi) { hi=y; h=delta; }
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Tile At(Tile c,int delta,int width)
        {
            int dy=delta>1 ? 1 : delta< -1 ? -1 : 0;
            return new Tile((ushort)(c.X+delta-dy*width),(ushort)(c.Y+dy),c.IndexRaw+delta);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Slide(Tile from,Tile to,int amount,TileMaterialLayers[] layers)
        {
            // Thin dissimilar layers only reduce the effective difference.
            // If already below the live minimum, no RNG or event is due.
            uint top=layers[from.IndexRaw].First.RawData;
            if(top!=0 && amount>=0 && amount<=Ranges[(int)(top&255)].Min.Value.RawValue)
            { ++held; return false; }
            ++attempted;
            bool moved=Move(from,to,new ThicknessTilesF(Fix32.FromRaw(amount)));
            if(moved) ++falls;
            return moved;
        }

        internal void Execute(int n)
        {
            ref var map=ref world(Terrain);
            int w=map.Width;
            var flags=map.Flags;
            var heights=map.Heights;
            var layers=map.MaterialLayers;
            var q=Pending;
            visits+=n;
            for(int k=0;k<n;k++)
            {
                // Re-read backing storage after the uphill propagation below.
                Tile c=q.Dequeue();
                int i=c.IndexRaw;
                if((uint)i>=(uint)flags.Length)
                {
                    ++offMap;
                    Terrain.HasAnyTileFlagSet(c.Index,Queued);
                    continue;
                }
                uint f=flags[i];
                if((f&Queued)==0) { ++ignored; continue; }
                flags[i]=(ushort)(f&~Queued);
                if((f&Ignore)!=0) { ++ignored; continue; }
                if(i<=w || i>=flags.Length-w-1 || c.X==0 || c.X>=w-1)
                {
                    ++offMap;
                    Original(c,-1);
                    continue;
                }
                ++processed;
                int y=heights[i].Value.RawValue,lo=y,hi=y,l=0,h=0;
                Sample(c,i-1,-1,flags,heights,ref lo,ref hi,ref l,ref h);
                Sample(c,i+1,1,flags,heights,ref lo,ref hi,ref l,ref h);
                Sample(c,i-w,-w,flags,heights,ref lo,ref hi,ref l,ref h);
                Sample(c,i+w,w,flags,heights,ref lo,ref hi,ref l,ref h);
                if(Rng.TestProbability(.3f))
                {
                    Sample(c,i-w-1,-w-1,flags,heights,ref lo,ref hi,ref l,ref h);
                    Sample(c,i+w-1,w-1,flags,heights,ref lo,ref hi,ref l,ref h);
                    Sample(c,i-w+1,1-w,flags,heights,ref lo,ref hi,ref l,ref h);
                    Sample(c,i+w+1,w+1,flags,heights,ref lo,ref hi,ref l,ref h);
                }
                bool moved=l!=0 && Slide(c,At(c,l,w),unchecked(y-lo),layers);
                if(h!=0) moved|=Slide(At(c,h,w),c,unchecked(hi-y),layers);
                if(!moved || !Rng.TestProbability(.05f)) continue;
                var level=heights[i];
                foreach(var diff in Terrain.EightNeighborsDeltas)
                {
                    var t=c+diff;
                    if(heights[t.IndexRaw]>level) Uphill(t); else Push(t);
                }
            }
        }
        internal void Receive(Tiles tiles,ulong[] skip)
        {
            var flags=world(Terrain).Flags;
            uint mask=Ignore|Queued;
            var q=Pending;
            var row=content(q);
            ref int length=ref count(q);
            ref int end=ref tail(q);
            foreach(var c in tiles)
            {
                ++seen;
                int i=c.IndexRaw;
                if((uint)i>=(uint)flags.Length)
                {
                    if(!suppressed(Terrain).ClearBitReportChanged(i)) Push(c);
                    continue;
                }
                ref ulong word=ref skip[i>>6];
                ulong bit=1UL<<i;
                if((word&bit)!=0) { word&=~bit; continue; }
                var f=flags[i];
                if((f&mask)!=0) continue;
                if(length==row.Length)
                {
                    q.Enqueue(c);
                    row=content(q);
                }
                else
                {
                    row[end]=c;
                    if(++end==row.Length) end=0;
                    ++length;
                }
                flags[i]=(ushort)(f|Queued);
                ++added;
            }
        }
    }
    private static Solver? Bind(object owner)
    {
        var a=active;
        if(a==null || !ReferenceEquals(a.Owner,owner)) a=active=new Solver(owner);
        return a.Valid()?a:null;
    }
    private static bool Advance(object owner,int n)
    {
        if((mode&1)==0 || n<=0 || thread!=Environment.CurrentManagedThreadId) return false;
        var a=Bind(owner);
        if(a==null || n>a.Pending.Count) return false;
        if(Native.Enabled && a.NativeLoop(n)) return true;
        a.Execute(n);
        return true;
    }
    private static bool Enqueue(object __instance,Tiles __0)
    {
        if((mode&2)==0 || thread!=Environment.CurrentManagedThreadId) return true;
        var a=Bind(__instance);
        if(a==null) return true;
        var skip=bits(ref suppressed(a.Terrain));
        if(skip==null || skip.Length*64<world(a.Terrain).Flags.Length) return true;
        a.Receive(__0,skip);
        return false;
    }
    private static IEnumerable<CodeInstruction> Replace(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        // Keep cap evolution, all ten uphill levels and collapse publication.
        var c=instructions.ToList();
        int k=c.FindIndex(i=>(i.operand as MethodInfo)?.Name=="Dequeue");
        int a=k-5,b=c.FindIndex(k,i=>i.opcode==OpCodes.Blt)+1;
        if(k<5 || c[a].opcode!=OpCodes.Ldc_I4_0 || c[a+1].opcode!=OpCodes.Stloc_2 ||
           b<=k || c[b].opcode!=OpCodes.Ldc_I4_0 || c[b-2].opcode!=OpCodes.Ldloc_1)
            throw new NotSupportedException("Physics batch loop");
        var done=generator.DefineLabel();
        c[b].labels.Add(done);
        c.InsertRange(a,new[]{new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[a]),new CodeInstruction(OpCodes.Ldloc_1),
            CodeInstruction.Call(typeof(RockFlow),nameof(Advance)),new CodeInstruction(OpCodes.Brtrue,done)});
        return c;
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(physics.FullName!="Mafi.Core.Terrain.Physics.TerrainPhysicsSimulator" ||
            physics.Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b")) return;
        bool Clean(Type t,params string[] keys)=>t.GetMethods(AccessTools.allDeclared)
            .Where(m=>keys.Contains(m.Name)).All(m=>(Harmony.GetPatchInfo(m)?.Owners.Count??0)==0);
        if(!Clean(physics,"Update","<Update>g__processTile|56_0","<processSolidHeightChange>g__processTile|58_0",
            "processSolidHeightChange","tryQueueNewTileBatch","tryQueueNewTile","simulateTerrainFall") ||
           !Clean(typeof(TerrainManager),"GetHeight","HasAnyTileFlagSet","GetFirstLayerSlim","GetFirstLayerSlimOrNoneNoBedrock",
               "IsOnMapBoundary","ClearTileFlagsNoEvents","SetTileFlagsNoEvents","ConsumePhysicsQueueSuppressionAt") ||
           !Clean(typeof(TileFlagReporter),"SetFlagNoEvents","ClearFlagNoEvents") || !Clean(typeof(Queue),"Enqueue","Dequeue")) return;
        h.Patch(AccessTools.DeclaredMethod(physics,"Update"),transpiler:new HarmonyMethod(typeof(RockFlow),nameof(Replace)));
        h.Patch(AccessTools.DeclaredMethod(physics,"tryQueueNewTileBatch"),prefix:new HarmonyMethod(typeof(RockFlow),nameof(Enqueue)));
        available=3;
    }
}
