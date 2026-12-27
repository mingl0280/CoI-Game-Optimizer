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
using Mafi.Core.Entities.Static;
using Mafi.Core.PathFinding;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Trees;
using Vertex= Mafi.Core.Entities.Static.OccupiedTerrainVertexManger.TileVertexData;
using Vertices=Mafi.Collections.Dict<Mafi.Tile2i,Mafi.Core.Entities.Static.OccupiedTerrainVertexManger.TileVertexData>;
using Trees=Mafi.Collections.Dict<Mafi.Core.Terrain.Trees.TreeId,Mafi.Core.Terrain.Trees.TreeData>;
using Stumps=Mafi.Collections.Dict<Mafi.Core.Terrain.Trees.TreeId,Mafi.Core.Terrain.Trees.TreeStumpData>;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;

namespace CoISimProfiler;

// Simulation subscribers only. No event batches are combined, sorted or
// delayed. A callback can change a following tile's eligibility synchronously.
internal static partial class HeightServices
{
    private static int mode,cap;
    private static long tests,hits,lookups,forest,cached,branches,surfaces,ignored;
    private static Negative? occupancy,trees;
    internal static void BeginWindow()
    {
        Slices.BeginWindow();
        tests=hits=lookups=forest=cached=branches=surfaces=ignored=0;
        ServiceGrid.BeginWindow();
    }
    internal static void Select(int mask)
    {
        if((uint)mask>15) throw new ArgumentOutOfRangeException(nameof(mask));
        mode=mask&cap;
        ServiceGrid.Select((mode&1)!=0?ServiceGrid.DirtyCells:0);
        BeginWindow();
    }
    internal static void Reset()
    {
        Slices.Reset();
        mode=cap=0;
        occupancy=trees=null;
        ServiceGrid.Reset();
        BeginWindow();
    }
    internal static string Report()=>
        Slices.Report()+" "+
        $"hs_cap={cap} hs_mode={mode} hs_vtest={tests} hs_vhit={hits} hs_vertex={lookups} hs_tree={forest} hs_thit={cached} hs_stand={branches} hs_surface={surfaces} hs_bare={ignored} "+
        ServiceGrid.Report().Replace("sg_","hs_grid_");

    // b640 Dict increases m_version on insert, overwrite, TryRemove and
    // Clear. A change of either dictionary or version invalidates all
    // negative entries at once. Hash collisions cost a repeated lookup.
    private sealed class Negative
    {
        private readonly ulong[] stamps=new ulong[65536];
        private object? first,second;
        private int va,vb,owner;
        private uint revision;
        private bool allowed;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool Open(object a,int av,object? b,int bv)
        {
            int thread=Environment.CurrentManagedThreadId;
            if(owner!=thread)
            {
                if(owner!=0 || Interlocked.CompareExchange(ref owner,thread,0)!=0) return false;
            }
            bool same=ReferenceEquals(a,first) && ReferenceEquals(b,second);
            if(!same || va!=av || vb!=bv)
            {
                if(!same)
                {
                    allowed=b==null
                        ? ReferenceEquals(VertexComparer((Vertices)a),EqualityComparer<Tile2i>.Default)
                        : ReferenceEquals(TreeComparer((Trees)a),EqualityComparer<TreeId>.Default) &&
                          ReferenceEquals(StumpComparer((Stumps)b),EqualityComparer<TreeId>.Default);
                    first=a;
                    second=b;
                }
                va=av;
                vb=bv;
                if(++revision==0) { Array.Clear(stamps,0,stamps.Length); ++revision; }
            }
            return allowed;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref ulong Cell(Tile2iAndIndex tile,out ulong key)
        {
            key=((ulong)revision<<32)|((uint)tile.Y<<16)|tile.X;
            return ref stamps[(tile.X+257*tile.Y)&65535];
        }
    }

    private static readonly AccessTools.FieldRef<Vertices,IEqualityComparer<Tile2i>> VertexComparer=
        AccessTools.FieldRefAccess<Vertices,IEqualityComparer<Tile2i>>("m_comparer");
    private static readonly AccessTools.FieldRef<Trees,IEqualityComparer<TreeId>> TreeComparer=
        AccessTools.FieldRefAccess<Trees,IEqualityComparer<TreeId>>("m_comparer");
    private static readonly AccessTools.FieldRef<Stumps,IEqualityComparer<TreeId>> StumpComparer=
        AccessTools.FieldRefAccess<Stumps,IEqualityComparer<TreeId>>("m_comparer");

    private static bool EmptyVertex(Vertices data,int version,Tile2iAndIndex tile)
    {
        if(data==null || occupancy==null || !occupancy.Open(data,version,null,0)) return false;
        ++tests;
        ref var stamp=ref occupancy.Cell(tile,out ulong key);
        if(stamp==key) { ++hits; return true; }
        if(data.ContainsKey(tile.TileCoord)) { ++lookups; return false; }
        stamp=key;
        return true;
    }

    private static bool BareGround(Trees standing,int a,Stumps stumps,int b,Tile2iAndIndex tile)
    {
        if(standing==null || stumps==null || trees==null || !trees.Open(standing,a,stumps,b)) return false;
        ++forest;
        ref var stamp=ref trees.Cell(tile,out ulong key);
        if(stamp==key) { ++cached; return true; }
        var id=new TreeId(tile.TileCoordSlim);
        if(standing.ContainsKey(id) || stumps.ContainsKey(id)) { ++branches; return false; }
        stamp=key;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Safe(TileSurfaceData[] cells,int i)=>
        (uint)i<(uint)cells.Length && (!cells[i].IsValid || cells[i].IsAutoPlaced);
    private static bool Uncovered(TileSurfaceData[] cells,int width,Tile2iAndIndex tile)
    {
        ++surfaces;
        int i=tile.IndexRaw;
        if(cells==null || !Safe(cells,i) || tile.X!=0 && !Safe(cells,i-1) ||
           tile.Y!=0 && (!Safe(cells,i-width) || tile.X!=0 && !Safe(cells,i-width-1))) return false;
        ++ignored;
        return true;
    }

    private static IEnumerable<CodeInstruction> Filter(IEnumerable<CodeInstruction> instructions,
                                                       MethodBase __originalMethod,ILGenerator generator)
    {
        var c=instructions.ToList();
        var added=new List<CodeInstruction>();
        int flag,start,next;
        var type=__originalMethod.DeclaringType!;
        var slow=generator.DefineLabel();
        var skip=generator.DefineLabel();
        void I(OpCode op,object? value=null)=>added.Add(new CodeInstruction(op,value));
        void Owner(string field)
        {
            I(OpCodes.Ldarg_0);
            I(OpCodes.Ldfld,AccessTools.Field(type,field));
        }
        void Version(Type dict)
        {
            I(OpCodes.Dup);
            I(OpCodes.Ldfld,AccessTools.Field(dict,"m_version"));
        }
        string helper;
        if(type==typeof(StaticEntitiesTerrainInteractionManager))
        {
            // Leave the reusable work-list Clear in place even when empty.
            if(c.Count!=44 || (c[9].operand as MethodInfo)?.Name!="Clear") throw new InvalidProgramException("Vertex loop");
            flag=2; start=10; next=40;
            Owner("m_occupiedGroundVertexManger");
            I(OpCodes.Ldfld,AccessTools.Field(typeof(OccupiedTerrainVertexManger),"m_tileVertexData"));
            Version(typeof(Vertices));
            helper=nameof(EmptyVertex);
        }
        else if(type==typeof(TreesManager))
        {
            if(c.Count!=121 || c[15].opcode!=OpCodes.Stloc_1) throw new InvalidProgramException("Tree loop");
            flag=4; start=16; next=117;
            Owner("m_trees"); Version(typeof(Trees));
            Owner("m_stumps"); Version(typeof(Stumps));
            helper=nameof(BareGround);
        }
        else
        {
            if(c.Count!=54 || c[6].opcode!=OpCodes.Stloc_1) throw new InvalidProgramException("Surface loop");
            flag=8; start=7; next=50;
            var data=AccessTools.Field(typeof(TerrainManager),"m_data");
            Owner("m_terrainManager");
            I(OpCodes.Ldflda,data);
            I(OpCodes.Ldfld,AccessTools.Field(data.FieldType,"Surfaces"));
            Owner("m_terrainManager");
            I(OpCodes.Callvirt,AccessTools.PropertyGetter(typeof(TerrainManager),"TerrainWidth"));
            helper=nameof(Uncovered);
        }
        I(OpCodes.Ldloc_1);
        I(OpCodes.Call,AccessTools.DeclaredMethod(typeof(HeightServices),helper));
        I(OpCodes.Brtrue,skip);
        added.InsertRange(0,new[]{
            CodeInstruction.LoadField(typeof(HeightServices),nameof(mode)).MoveLabelsFrom(c[start]),
            new CodeInstruction(OpCodes.Ldc_I4,flag),new CodeInstruction(OpCodes.And),new CodeInstruction(OpCodes.Brfalse,slow)});
        c[start].labels.Add(slow);
        c[next].labels.Add(skip);
        c.InsertRange(start,added);
        return c;
    }

    private static bool Stock(MethodBase? m)=>m!=null && !(Harmony.GetPatchInfo(m)?.Owners.Count>0);
    internal static void Install(Harmony h)
    {
        Reset();
        var core=typeof(TerrainManager).Module;
        if(core.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Vertices).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        MethodBase Resolve(int id)=>core.ResolveMethod(0x06000000|id)!;
        bool All(params int[] tokens)=>tokens.All(i=>Stock(Resolve(i)));
        var grid=typeof(ClearancePathabilityProvider);
        if(All(0x6992) && Stock(AccessTools.DeclaredMethod(grid,"markSteepnessBitAndTrack")) &&
           Stock(AccessTools.DeclaredMethod(grid,"markClearanceBitAndTrack")) &&
           Stock(AccessTools.DeclaredMethod(typeof(Chunk),"MarkSteepnessDirtyBitOnly")) &&
           Stock(AccessTools.DeclaredMethod(typeof(Chunk),"MarkHeightClearanceDirtyBitOnly")) &&
           Stock(AccessTools.DeclaredMethod(typeof(TerrainManager),"IsOffLimitsOrInvalid")))
        {
            h.Patch(Resolve(0x6992),transpiler:new HarmonyMethod(typeof(ServiceGrid),"BatchLoop"));
            cap|=1;
        }
        var rewrite=new HarmonyMethod(typeof(HeightServices),nameof(Filter));
        if(All(0x9416,0x931b) && Stock(AccessTools.DeclaredMethod(typeof(Vertices),"TryGetValue")))
        {
            occupancy=new Negative();
            h.Patch(Resolve(0x9416),transpiler:rewrite);
            cap|=2;
        }
        if(All(0x5dee) && Stock(AccessTools.DeclaredMethod(typeof(Trees),"TryGetValue")) &&
           Stock(AccessTools.DeclaredMethod(typeof(Stumps),"TryGetValue")))
        {
            trees=new Negative();
            h.Patch(Resolve(0x5dee),transpiler:rewrite);
            cap|=4;
        }
        if(All(0x5402,0x5404,0x5308,0x5463,0x5469) &&
           Stock(AccessTools.DeclaredMethod(typeof(TerrainManager),"GetHeight",new[]{typeof(Tile2iIndex)})))
        {
            h.Patch(Resolve(0x5402),transpiler:rewrite);
            cap|=8;
        }
        Slices.Install(h);
    }
}
