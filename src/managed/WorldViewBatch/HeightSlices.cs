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
using Vertex=Mafi.Core.Entities.Static.OccupiedTerrainVertexManger.TileVertexData;
using Vertices=Mafi.Collections.Dict<Mafi.Tile2i,Mafi.Core.Entities.Static.OccupiedTerrainVertexManger.TileVertexData>;
using Trees=Mafi.Collections.Dict<Mafi.Core.Terrain.Trees.TreeId,Mafi.Core.Terrain.Trees.TreeData>;
using Stumps=Mafi.Collections.Dict<Mafi.Core.Terrain.Trees.TreeId,Mafi.Core.Terrain.Trees.TreeStumpData>;
using Tiles=Mafi.Collections.ReadonlyCollections.ReadOnlyArraySlice<Mafi.Tile2iAndIndex>;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;

namespace CoISimProfiler;

internal static partial class HeightServices
{
    // External callbacks run only on a positive row. Prove the entire
    // batch is negative before replacing any of its original operations.
    // Every miss resumes the original loop, including its synchronous
    // edits to trees, vertex dictionaries or later surfaces.
    internal static class Slices
    {
        private static int enabled,available;
        private static long empty,rows,positive,blocks,sourceTiles,water,scheduled,reservations;
        private static int[] indices=Array.Empty<int>();
        private static Group[] groups=Array.Empty<Group>();
        private static int busy;
        internal static void Reset()
        {
            indices=Array.Empty<int>(); groups=Array.Empty<Group>();
            available=0; Select(false);
        }
        internal static void Select(bool active,int mask=127)
        {
            if((uint)mask>127) throw new ArgumentOutOfRangeException(nameof(mask));
            enabled=active?available&mask:0;
            BeginWindow();
        }
        internal static void BeginWindow()
        {
            empty=rows=positive=blocks=sourceTiles=water=scheduled=reservations=0;
        }
        internal static string Report()=>$"hsl_cap={available} hsl_mode={enabled} hsl_batches={empty} hsl_rows={rows} hsl_partial={positive} hsl_tiles={sourceTiles} hsl_blocks={blocks} hsl_coast={water} hsl_ship={scheduled} hsl_res={reservations}";
        private struct Group { internal int Index; internal ulong Slopes,Clearance; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Collect(int key,ulong steep,ulong height,int[] map,Group[] list,ref int used)
        {
            int slot=map[key];
            if(slot>=used || list[slot].Index!=key)
            {
                map[key]=used;
                list[used++]=new Group{Index=key,Slopes=steep,Clearance=height};
                return;
            }
            ref var g=ref list[slot];
            g.Slopes|=steep;
            g.Clearance|=height;
        }
        // Each 8x8 chunk is added on its first mark. All later operations
        // are commutative ORs, and the game drains the Set only after the
        // entire slice has been processed. No callback crosses this pass.
        internal static bool Grid(TerrainManager terrain,Option<Chunk>[] data,Set<Chunk> changed,Tiles input,
            Action<Option<Chunk>[],int,Set<Chunk>,ulong,ulong> apply)
        {
            if(TileAtlas.Grid(terrain,data,changed,input,apply))return true;
            if((enabled&1)==0 || input.Length<128 || input.Length>1048576 || data.Length>2000000 ||
               Interlocked.CompareExchange(ref busy,1,0)!=0) return false;
            try
            {
                int max=Math.Min(input.Length*4,data.Length);
                if(indices.Length<data.Length) indices=new int[data.Length];
                if(groups.Length<max) groups=new Group[Math.Min(data.Length,max+max/4)];
                int[] map=indices; Group[] list=groups;
                int width=terrain.Chunk8PerWidth;
                var lower=terrain.MinOnLimits; var upper=terrain.MaxOnLimitsExcl;
                int used=0;
                foreach(var tile in input)
                {
                    int x=tile.X,y=tile.Y;
                    if(x<lower.X || y<lower.Y || x>=upper.X || y>=upper.Y) continue;
                    int p=(x>>3)+(y>>3)*width;
                    if((uint)p>=(uint)data.Length) return false;
                    int lx=x&7,ly=y&7;
                    ulong b=1UL<<((ly<<3)|lx);
                    if(lx!=0 && ly!=0)
                    {
                        Collect(p,b|(b>>1)|(b>>8),b|(b>>9),map,list,ref used);
                        continue;
                    }
                    Collect(p,b|(lx==0?0:b>>1)|(ly==0?0:b>>8),b,map,list,ref used);
                    if(lx==0 && x!=0) Collect(p-1,b<<7,ly==0?0:b>>1,map,list,ref used);
                    if(ly==0 && y!=0) Collect(p-width,b<<56,lx==0?0:b<<55,map,list,ref used);
                    if(lx==0 && ly==0 && x!=0 && y!=0) Collect(p-width-1,0,1UL<<63,map,list,ref used);
                }
                for(int i=0;i<used;++i)
                {
                    ref var group=ref list[i];
                    apply(data,group.Index,changed,group.Slopes,group.Clearance);
                }
                blocks+=used; sourceTiles+=input.Length;
                return true;
            }
            finally { Volatile.Write(ref busy,0); }
        }
        private static bool Covered(int n)
        {
            ++empty; rows+=n;
            return true;
        }
        private static bool Hit() { ++positive; return false; }
        private static bool VertexSlice(Vertices map,int version,Lyst<Vertex> work,Tiles tiles)
        {
            var cache=occupancy;
            if(tiles.Length<32 || cache==null || work==null || !cache.Open(map,version,null,0)) return false;
            if(TileAtlas.Ground(map,version,tiles,out int direct))
            {
                work.Clear(); tests+=tiles.Length; hits+=tiles.Length-direct;
                return Covered(tiles.Length);
            }
            int misses=0;
            foreach(var tile in tiles)
            {
                ref var stamp=ref cache.Cell(tile,out ulong key);
                if(stamp==key) continue;
                ++misses;
                if(map.ContainsKey(tile.TileCoord)) return Hit();
                stamp=key;
            }
            // In b640 Clear() exits immediately if m_size is zero. Preserve
            // the first call's possible data release and version increase.
            work.Clear();
            tests+=tiles.Length;
            hits+=tiles.Length-misses;
            return Covered(tiles.Length);
        }
        private static bool TreeSlice(Trees living,int a,Stumps stumps,int b,Tiles tiles)
        {
            var cache=trees;
            if(tiles.Length<32 || cache==null || living.IsEmpty && stumps.IsEmpty || !cache.Open(living,a,stumps,b)) return false;
            if(TileAtlas.Wood(living,a,stumps,b,tiles,out int direct))
            {
                forest+=tiles.Length; cached+=tiles.Length-direct;
                return Covered(tiles.Length);
            }
            int misses=0;
            foreach(var tile in tiles)
            {
                ref var stamp=ref cache.Cell(tile,out ulong key);
                if(stamp==key) continue;
                ++misses;
                var id=new TreeId(tile.TileCoordSlim);
                if(living.ContainsKey(id) || stumps.ContainsKey(id)) return Hit();
                stamp=key;
            }
            forest+=tiles.Length;
            cached+=tiles.Length-misses;
            return Covered(tiles.Length);
        }
        private static bool SurfaceSlice(TileSurfaceData[] cells,int width,Tiles tiles)
        {
            if(tiles.Length<32 || cells==null) return false;
            if(TileAtlas.Bare(cells,width,tiles))
            {
                surfaces+=tiles.Length; ignored+=tiles.Length;
                return Covered(tiles.Length);
            }
            foreach(var tile in tiles)
            {
                int i=tile.IndexRaw;
                if(!Safe(cells,i) || tile.X!=0 && !Safe(cells,i-1) ||
                   tile.Y!=0 && (!Safe(cells,i-width) || tile.X!=0 && !Safe(cells,i-width-1))) return Hit();
            }
            surfaces+=tiles.Length;
            ignored+=tiles.Length;
            return Covered(tiles.Length);
        }

        private static bool StableOcean(TerrainManager map,ushort[] flags,HeightTilesF[] heights,HeightTilesF threshold,Tiles tiles)
        {
            if(mode==0 || tiles.Length<32 || flags==null || heights==null) return false;
            foreach(var tile in tiles)
            {
                int i=tile.IndexRaw;
                if((uint)i>=(uint)flags.Length || (uint)i>=(uint)heights.Length) return false;
                int value=flags[i];
                if(heights[i]>=threshold)
                {
                    if((value&4)!=0) return Hit();
                    continue;
                }
                if((value&4)!=0) continue;
                if((value&1)!=0) return Hit();
                foreach(var delta in map.FourSideNeighborsDeltas)
                {
                    int j=i+delta.IndexDelta;
                    if((uint)j>=(uint)flags.Length || (flags[j]&4)!=0) return Hit();
                }
            }
            water+=tiles.Length;
            return Covered(tiles.Length);
        }
        private static bool Unreserved(ulong[] words,Tiles tiles)
        {
            if(mode==0 || tiles.Length<32 || words==null) return false;
            foreach(var tile in tiles)
            {
                int i=tile.IndexRaw;
                if((uint)(i>>6)>=(uint)words.Length || (words[i>>6]&(1UL<<i))!=0) return Hit();
            }
            reservations+=tiles.Length;
            return Covered(tiles.Length);
        }

        // b640 Lyst.Add invokes an empty incVersion after each insertion.
        // Leave all growths to the original loop so allocator behavior,
        // capacity and exception order on those calls stay unchanged.
        private static bool AppendShips(Tile2i[] data,ref int length,Tiles tiles)
        {
            if(mode==0 || tiles.Length<32 || data==null || (uint)length>(uint)data.Length || data.Length-length<tiles.Length)
                return false;
            int index=length;
            foreach(var tile in tiles) data[index++]=tile.TileCoord;
            length=index;
            scheduled+=tiles.Length;
            return Covered(tiles.Length);
        }
        private static IEnumerable<CodeInstruction> Coast(IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod,ILGenerator generator)
        {
            var code=instructions.ToList();
            var type=__originalMethod.DeclaringType!;
            int flag=type==typeof(OceanTerrainManager)?16:type==typeof(StaticEntityOceanReservationManagerV2)?32:64;
            int start=flag==32?5:0;
            var next=generator.DefineLabel();
            if(code.Count!=(flag==16?79:flag==32?49:16) || code[start].opcode!=OpCodes.Ldarga_S)
                throw new InvalidProgramException("Changed coast subscriber");
            var before=new List<CodeInstruction>();
            void I(OpCode op,object? value=null)=>before.Add(new CodeInstruction(op,value));
            I(OpCodes.Ldsfld,AccessTools.Field(typeof(Slices),nameof(enabled)));
            I(OpCodes.Ldc_I4,flag); I(OpCodes.And); I(OpCodes.Brfalse,next);
            I(OpCodes.Ldarg_0);
            string helper;
            if(flag==16)
            {
                var data=AccessTools.Field(typeof(TerrainManager),"m_data");
                var manager=AccessTools.Field(type,"m_terrainManager");
                I(OpCodes.Ldfld,manager);
                foreach(string field in new[]{"Flags","Heights"})
                {
                    I(OpCodes.Ldarg_0); I(OpCodes.Ldfld,manager);
                    I(OpCodes.Ldflda,data); I(OpCodes.Ldfld,AccessTools.Field(data.FieldType,field));
                }
                I(OpCodes.Ldsfld,AccessTools.Field(type,"OCEAN_THRESHOLD"));
                helper=nameof(StableOcean);
            }
            else if(flag==32)
            {
                var bitmap=AccessTools.Field(type,"m_globalOccupiedBitmap");
                I(OpCodes.Ldflda,bitmap);
                I(OpCodes.Ldfld,AccessTools.Field(bitmap.FieldType,"m_data"));
                helper=nameof(Unreserved);
            }
            else
            {
                var field=AccessTools.Field(type,"m_changedTiles");
                I(OpCodes.Ldfld,field);
                I(OpCodes.Ldfld,AccessTools.Field(field.FieldType,"m_items"));
                I(OpCodes.Ldarg_0); I(OpCodes.Ldfld,field);
                I(OpCodes.Ldflda,AccessTools.Field(field.FieldType,"m_size"));
                helper=nameof(AppendShips);
            }
            I(OpCodes.Ldarg_1);
            I(OpCodes.Call,AccessTools.DeclaredMethod(typeof(Slices),helper));
            I(OpCodes.Brfalse,next); I(OpCodes.Ret);
            before[0].MoveLabelsFrom(code[start]);
            code[start].labels.Add(next);
            code.InsertRange(start,before);
            return code;
        }

        // Splice the proof inside the method so Harmony prefixes and
        // postfixes still observe every call. The existing tile branch
        // and its mutation checks run after any incomplete proof.
        private static IEnumerable<CodeInstruction> Insert(IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod,ILGenerator generator)
        {
            var code=instructions.ToList();
            var type=__originalMethod.DeclaringType!;
            var next=generator.DefineLabel();
            code[0].labels.Add(next);
            int flag=type==typeof(StaticEntitiesTerrainInteractionManager)?2:type==typeof(TreesManager)?4:8;
            var before=new List<CodeInstruction>();
            void I(OpCode op,object? value=null)=>before.Add(new CodeInstruction(op,value));
            void Owner(string field) { I(OpCodes.Ldarg_0); I(OpCodes.Ldfld,AccessTools.Field(type,field)); }
            void Version(Type dict) { I(OpCodes.Dup); I(OpCodes.Ldfld,AccessTools.Field(dict,"m_version")); }
            I(OpCodes.Ldsfld,AccessTools.Field(typeof(Slices),nameof(enabled)));
            I(OpCodes.Ldsfld,AccessTools.Field(typeof(HeightServices),nameof(mode)));
            I(OpCodes.And); I(OpCodes.Ldc_I4,flag); I(OpCodes.And);
            I(OpCodes.Brfalse,next);
            string helper;
            if(flag==2)
            {
                Owner("m_occupiedGroundVertexManger");
                I(OpCodes.Ldfld,AccessTools.Field(typeof(OccupiedTerrainVertexManger),"m_tileVertexData"));
                Version(typeof(Vertices));
                Owner("m_entitiesVertexDataTmp");
                helper=nameof(VertexSlice);
            }
            else if(flag==4)
            {
                Owner("m_trees"); Version(typeof(Trees));
                Owner("m_stumps"); Version(typeof(Stumps));
                helper=nameof(TreeSlice);
            }
            else
            {
                var data=AccessTools.Field(typeof(TerrainManager),"m_data");
                Owner("m_terrainManager");
                I(OpCodes.Ldflda,data);
                I(OpCodes.Ldfld,AccessTools.Field(data.FieldType,"Surfaces"));
                Owner("m_terrainManager");
                I(OpCodes.Callvirt,AccessTools.PropertyGetter(typeof(TerrainManager),"TerrainWidth"));
                helper=nameof(SurfaceSlice);
            }
            I(OpCodes.Ldarg_1);
            I(OpCodes.Call,AccessTools.DeclaredMethod(typeof(Slices),helper));
            I(OpCodes.Brfalse,next); I(OpCodes.Ret);
            before.AddRange(code);
            return before;
        }
        internal static void Install(Harmony h)
        {
            Reset();
            if(cap==0) return;
            available=cap&1;
            void Try(int flag,int token)
            {
                if(flag<16 && (cap&flag)==0) return;
                var target=typeof(TerrainManager).Module.ResolveMethod(0x06000000|token)!;
                if(Harmony.GetPatchInfo(target)?.Owners.Any(id=>id!=h.Id)==true) return;
                h.Patch(target,transpiler:new HarmonyMethod(typeof(Slices),flag<16?nameof(Insert):nameof(Coast)){priority=Priority.Last});
                available|=flag;
            }
            if(Stock(AccessTools.DeclaredMethod(typeof(Lyst<Vertex>),"Clear",Type.EmptyTypes)) &&
               Stock(AccessTools.DeclaredMethod(typeof(Lyst<Vertex>),"Clear",new[]{typeof(bool)})) &&
               Stock(AccessTools.DeclaredMethod(typeof(Vertices),"ContainsKey"))) Try(2,0x9416);
            if(Stock(AccessTools.DeclaredMethod(typeof(Trees),"ContainsKey")) &&
               Stock(AccessTools.DeclaredMethod(typeof(Stumps),"ContainsKey")) &&
               Stock(AccessTools.DeclaredPropertyGetter(typeof(Trees),"IsEmpty")) &&
               Stock(AccessTools.DeclaredPropertyGetter(typeof(Stumps),"IsEmpty"))) Try(4,0x5dee);
            Try(8,0x5402);
            if(Stock(AccessTools.DeclaredMethod(typeof(TerrainManager),"GetHeight",new[]{typeof(Tile2iIndex)})) &&
               Stock(AccessTools.DeclaredMethod(typeof(TerrainManager),"IsOcean",new[]{typeof(Tile2iIndex)})) &&
               Stock(AccessTools.DeclaredMethod(typeof(TerrainManager),"IsOnMapBoundary",new[]{typeof(Tile2iIndex)})) &&
               Stock(AccessTools.DeclaredPropertyGetter(typeof(TerrainManager),"FourSideNeighborsDeltas")) &&
               Stock(AccessTools.DeclaredMethod(typeof(Tile2iAndIndexRel),"op_Addition",new[]{typeof(Tile2iAndIndex),typeof(Tile2iAndIndexRel)})))
                Try(16,0x5131);
            if(Stock(AccessTools.DeclaredMethod(typeof(BitMap),"IsNotSet")) && Stock(AccessTools.DeclaredMethod(typeof(BitMap),"IsSet")) &&
               Stock(AccessTools.DeclaredMethod(typeof(BitMap),"getBitMask")) && Stock(AccessTools.DeclaredMethod(typeof(BitMap),"getBitArrayIndex")))
                Try(32,0x947c);
            var version=AccessTools.DeclaredMethod(typeof(Lyst<Tile2i>),"incVersion");
            if(Stock(version) && version?.GetMethodBody()?.GetILAsByteArray()?.Length==1 &&
               Stock(AccessTools.DeclaredMethod(typeof(Lyst<Tile2i>),"Add",new[]{typeof(Tile2i)})))
                Try(64,0x6b78);
        }
    }
}
