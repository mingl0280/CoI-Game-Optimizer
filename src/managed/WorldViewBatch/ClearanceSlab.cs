using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.PathFinding;
using Mafi.Core.Terrain;
using Mafi.Core;
using Grid=Mafi.Core.PathFinding.ClearancePathabilityProvider;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Cap=Mafi.Core.PathFinding.ClearancePathabilityProvider.CapabilityChunkData;
using Node=Mafi.Core.PathFinding.VehiclePfNode;
using Provider=Mafi.Core.Vehicles.VehicleSurfaceProvider;
using Entries=Mafi.Collections.Dict<Mafi.Tile2i,Mafi.Core.Vehicles.VehicleSurfaceProvider.SurfaceHeights>;
using Row=Mafi.Numerics.UInt128;

namespace CoISimProfiler;

// b640. Once a dirty 8x8 square and its positive halo are free of
// vehicle surfaces, steepness depends only on terrain and ocean bits.
// No valid occupancy at a dirty coordinate implies infinite clearance.
// Keep the pathability pass, navigation budget and all observer sites.
internal static unsafe class ClearanceSlab
{
    private static int available,mode,thread,calls,accepted,ground,empty,rows,writes,surfaces,occupied,other,pages,created;
    private static int linked,proposed,touching;
    private static Action<Node,Node> connect=null!;
    internal static bool Footprints=>(mode&4)!=0 && Environment.CurrentManagedThreadId==thread;
    private static readonly byte[] first=Enumerable.Range(0,256).Select(x=>(byte)(x==0?8:Enumerable.Range(0,8).First(j=>(x&(1<<j))!=0))).ToArray();
    private delegate bool Plain(Entries entries,int version,int w,int n,int x,int y);
    private static readonly Plain clearBlock=(Plain)AccessTools.DeclaredMethod(typeof(SurfaceBlocks),"Empty").CreateDelegate(typeof(Plain));
    private static readonly AccessTools.FieldRef<Provider,Entries> table=AccessTools.FieldRefAccess<Provider,Entries>("m_surfaceHeights");
    private static readonly AccessTools.FieldRef<Entries,int> version=AccessTools.FieldRefAccess<Entries,int>("m_version");
    private static class Data<T> where T:unmanaged
    {
        internal static readonly AccessTools.FieldRef<TerrainOccupancyManager,T[]> Read=
            AccessTools.FieldRefAccess<TerrainOccupancyManager,T[]>("m_data");
    }

    internal static void BeginWindow()
    {
        thread=Environment.CurrentManagedThreadId;
        calls=accepted=ground=empty=rows=writes=surfaces=occupied=other=pages=created=0;
        linked=proposed=touching=0;
    }
    internal static void Select(int bits)
    {
        if((uint)bits>31) throw new ArgumentOutOfRangeException(nameof(bits));
        mode=bits&available;
        BeginWindow();
    }
    internal static void Reset(){ available=0; Select(0); thread=0; connect=null!; }
    internal static string Report()=>FormattableString.Invariant(
        $"cls_cap={available} cls_mode={mode} cls_calls={calls} cls_ok={accepted} cls_grade={ground} cls_empty={empty} cls_rows={rows} cls_writes={writes} cls_surface={surfaces} cls_taken={occupied} cls_other={other} cls_pages={pages} cls_nodes={created} cls_link={linked} cls_pairs={proposed} cls_contact={touching}");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Altitude(ushort[] flags,HeightTilesF[] heights,int index)=>
        (flags[index]&4)!=0?0:heights[index].Value.RawValue;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Start(Chunk? chunk,Grid grid,int length)
    {
        if(chunk==null) return -1;
        int i=chunk.ChunkIndex.Value;
        if(!ReferenceEquals(chunk.Parent,grid) || (uint)i>=(uint)(length/12)) return -2;
        return i*12;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Merge(Row[] a,int i,ulong lo,ulong hi,ulong dataLo,ulong dataHi)
    {
        ref var item=ref a[i];
        item=new Row((item.ValueHigh&~hi)|dataHi,(item.ValueLow&~lo)|dataLo);
        ++writes;
    }

    private static void Apply<T>(Chunk chunk,ref ulong steep,ref ulong height,Row[] a,object provider,
        TerrainOccupancyManager manager,ushort[] flags,HeightTilesF[] heights) where T:unmanaged
    {
        if(Environment.CurrentManagedThreadId!=thread) return;
        ulong s=(mode&1)!=0?steep:0, h=(mode&2)!=0?height:0;
        if((s|h)==0) return;
        ++calls;
        var grid=chunk.Parent;
        var map=grid.TerrainManager;
        int w=map.TerrainWidth;
        var origin=chunk.OriginTileAndIndex;
        int x=origin.X,y=origin.Y,pos=origin.IndexRaw;
        if(provider is not Provider p || provider.GetType()!=typeof(Provider) || a==null ||
           heights==null || flags==null || w<9 || w>65536 || heights.Length>134217728 ||
           flags.Length<heights.Length || (x&7)!=0 || (y&7)!=0 || x>w-9 || y>65527 ||
           (long)y*w+x!=pos || (long)pos+8*w+8>=heights.Length)
        { ++other; return; }
        var entries=table(p);
        if(entries==null || !clearBlock(entries,version(entries),w,heights.Length,x,y))
        { ++surfaces; return; }
        int main=Start(chunk,grid,a.Length);
        int left=Start(chunk.MinusXNeighbor.ValueOrNull,grid,a.Length);
        int lower=Start(chunk.MinusYNeighbor.ValueOrNull,grid,a.Length);
        int corner=Start(chunk.MinusXyNeighbor.ValueOrNull,grid,a.Length);
        if(main<0 || left< -1 || lower< -1 || corner< -1 ||
           main==left || main==lower || main==corner || (left>=0 && (left==lower || left==corner)) ||
           (lower>=0 && lower==corner)) { ++other; return; }

        if(h!=0)
        {
            var slots=manager==null?null:Data<T>.Read(manager);
            if(sizeof(T)!=12 || slots==null || !ReferenceEquals(manager!.TerrainManager,map) ||
               slots.Length<=pos+7*w+7) h=0;
            else
            {
                // The first int is EntityId.Value, valid iff positive. Decline
                // the whole height pass before touching any output on a hit.
                fixed(T* ptr=slots)
                {
                    for(int j=0;j<8;++j)
                    {
                        int bits=(int)(h>>(j<<3))&255;
                        while(bits!=0)
                        {
                            int i=pos+j*w+first[bits];
                            if(*(int*)(ptr+i)>0 || Altitude(flags,heights,i)>int.MaxValue-1024)
                            { h=0; ++occupied; break; }
                            bits&=bits-1;
                        }
                        if(h==0) break;
                    }
                }
            }
        }
        // A retained steepness pass must run before a height pass that
        // remains observable. Do not invert them when selecting bit 2 alone.
        if(s==0 && steep!=0) return;
        if((s|h)==0) return;
        byte* grades=stackalloc byte[64];
        int flat=Grid.FLAT_STEEPNESS_DELTA.Value.RawValue;
        int max=Grid.MAX_STEEPNESS_DELTA.Value.RawValue;
        int count=0;
        for(int j=0;j<8;++j)
        {
            int bits=(int)(s>>(j<<3))&255;
            while(bits!=0)
            {
                int k=first[bits],i=pos+j*w+k;
                int center=Altitude(flags,heights,i);
                long dx=Math.Abs((long)center-Altitude(flags,heights,i+1));
                long dy=Math.Abs((long)center-Altitude(flags,heights,i+w));
                long delta=dx>dy?dx:dy;
                if(delta>int.MaxValue) { ++other; return; }
                grades[(j<<3)+k]=(byte)(delta<flat?0:delta<=max?4:12);
                ++count;
                bits&=bits-1;
            }
        }
        ground+=count;
        for(int j=0;j<8;++j)
        {
            int slopes=(int)(s>>(j<<3))&255,tiles=(int)(h>>(j<<3))&255;
            int bits=slopes|tiles;
            if(bits==0) continue;
            ++rows;
            ulong lo=0,hi=0,dataLo=0,dataHi=0;
            while(bits!=0)
            {
                int k=first[bits],bit=1<<k,offset=k*10;
                ulong mask=0,data=0;
                if((slopes&bit)!=0) { mask=12; data=grades[(j<<3)+k]; }
                if((tiles&bit)!=0) { mask|=1008; ++empty; }
                if(k<7) { lo|=mask<<offset; dataLo|=data<<offset; }
                if(k==6) hi|=mask>>4;
                if(k==7) { hi|=mask<<6; dataHi|=data<<6; }
                bits&=bits-1;
            }
            Merge(a,main+j,lo,hi,dataLo,dataHi);
            // Negative neighbors store the first four columns at x=8..11.
            // The ten-bit field at x=8 begins at bit 16 of the high word.
            ulong border=(lo&0xffffffffffUL)<<16,value=(dataLo&0xffffffffffUL)<<16;
            if(border!=0 && left>=0) Merge(a,left+j,0,border,0,value);
            if(j<4)
            {
                if(border!=0 && corner>=0) Merge(a,corner+8+j,0,border,0,value);
                if(lower>=0) Merge(a,lower+8+j,lo,hi,dataLo,dataHi);
            }
        }
        if(s!=0) steep=0;
        if(h!=0) height=0;
        ++accepted;
    }

    private static IEnumerable<CodeInstruction> Dispatch(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=25 || (c[4].operand as MethodInfo)?.Name!="recomputeDirtyPathabilityClearance" ||
           (c[9].operand as MethodInfo)?.Name!="recomputeDirtySteepnessClearance" ||
           (c[14].operand as MethodInfo)?.Name!="recomputeDirtyHeightClearance" ||
           (c[18].operand as MethodInfo)?.Name!="notifyChunkUpdated")
            throw new NotSupportedException("Clearance slab layout");
        var fallback=generator.DefineLabel();
        var gate=CodeInstruction.LoadField(typeof(ClearanceSlab),nameof(mode)).MoveLabelsFrom(c[5]);
        c[5].labels.Add(fallback);
        var patch=new List<CodeInstruction>{gate,new CodeInstruction(OpCodes.Brfalse,fallback),new CodeInstruction(OpCodes.Ldarg_0)};
        foreach(string field in new[]{"m_steepnessDirty","m_heightClearanceDirty"})
        {
            patch.Add(new CodeInstruction(OpCodes.Ldarg_0));
            patch.Add(CodeInstruction.LoadField(typeof(Chunk),field,true));
        }
        void ReadGrid(string field)
        {
            patch.Add(new CodeInstruction(OpCodes.Ldarg_0));
            patch.Add(CodeInstruction.LoadField(typeof(Chunk),"Parent"));
            patch.Add(CodeInstruction.LoadField(typeof(Grid),field));
        }
        ReadGrid("m_chunkPfData");
        ReadGrid("m_vehicleSurfaceProvider");
        ReadGrid("m_occupancyManager");
        foreach(string field in new[]{"Flags","Heights"})
        {
            ReadGrid("TerrainManager");
            patch.Add(CodeInstruction.LoadField(typeof(TerrainManager),"m_data",true));
            patch.Add(CodeInstruction.LoadField(AccessTools.Inner(typeof(TerrainManager),"TerrainData"),field));
        }
        patch.Add(new CodeInstruction(OpCodes.Call,AccessTools.DeclaredMethod(typeof(ClearanceSlab),nameof(Apply))
            .MakeGenericMethod(AccessTools.Inner(typeof(TerrainOccupancyManager),"OccupancyData"))));
        c.InsertRange(5,patch);
        return c;
    }
    // The game grows the rectangle one column, then one row. If both can
    // grow, the new corner must be clear. Consume the same rectangles in
    // y-major order and retain the original node constructor and Add calls.
    private static bool Partition(Cap cap,Chunk chunk,ref LystStruct<Node> nodes,ref byte[] table,ulong mask)
    {
        if((mode&8)==0 || thread!=Environment.CurrentManagedThreadId || nodes.Count!=0 ||
            !BitConverter.IsLittleEndian || table!=null && table.Length!=64) return false;
        var origin=chunk.OriginTileAndIndex.TileCoord;
        ulong* labels=stackalloc ulong[8];
        for(int i=0;i<8;i++) labels[i]=ulong.MaxValue;
        for(int y=0;y<8 && mask!=0;y++)
        {
            int offset=8*y;
            int bits=(int)(mask>>offset)&255;
            while(bits!=0)
            {
                int x=first[bits],w=1,h=1;
                ulong across=1UL<<(offset+x),down=across,area=across;
                for(;;)
                {
                    ulong right=down<<w;
                    bool grow=x+w<8 && (mask&right)==right;
                    if(grow)
                    {
                        area|=right;
                        ++w;
                        across|=across<<1;
                    }
                    ulong top=across<<(h*8);
                    if(y+h<8 && (mask&top)==top)
                    {
                        area|=top;
                        ++h;
                        down|=down<<8;
                    }
                    else if(!grow) break;
                }
                ulong fields=w==8?ulong.MaxValue:((1UL<<(w*8))-1)<<(x*8);
                ulong id=(ulong)nodes.Count*0x0101010101010101UL;
                for(int j=0;j<h;j++) labels[y+j]=(labels[y+j]&~fields)|(id&fields);
                nodes.Add(new Node(cap,new RectangleTerrainArea2i(origin+new RelTile2i(x,y),new RelTile2i(w,h))));
                mask&=~area;
                bits=(int)(mask>>offset)&255;
            }
        }
        table??=new byte[64];
        fixed(byte* data=table) for(int j=0;j<8;j++) ((ulong*)data)[j]=labels[j];
        ++pages;
        created+=nodes.Count;
        return true;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pair(ulong* links,int a,int b)
    {
        if(b==0 || a==b) return;
        if(a<b) links[a-1]|=1UL<<(b-1);
        else links[b-1]|=1UL<<(a-1);
    }

    // The notification preceding this loop can change the graph. Rebuild
    // the 64-cell ownership map from the live rectangles after that callback.
    // Check only the 112 internal cell boundaries. Each adjacent pair still
    // executes the exact original connect method in lexicographic order.
    private static bool Adjacent(Chunk chunk,ref LystStruct<Node> nodes)
    {
        int n=nodes.Count;
        if((mode&16)==0 || n<6 || n>64 || Environment.CurrentManagedThreadId!=thread) return false;
        var items=nodes.GetBackingArray();
        if(items==null || items.Length<n) return false;
        int u=chunk.OriginTileAndIndex.X,v=chunk.OriginTileAndIndex.Y;
        if(u>65527 || v>65527) return false;
        ulong* links=stackalloc ulong[64];
        byte* owners=stackalloc byte[64];
        for(int j=0;j<8;++j) ((ulong*)owners)[j]=0;
        for(int i=0;i<n;++i)
        {
            links[i]=0;
            var item=items[i];
            if(item==null) return false;
            var area=item.Area;
            int x=area.Origin.X-u,y=area.Origin.Y-v,w=area.Size.X,h=area.Size.Y;
            if((uint)x>=8 || (uint)y>=8 || w<=0 || h<=0 || w>8-x || h>8-y) return false;
            for(int py=y;py<y+h;py++)
                for(int px=x;px<x+w;px++)
                {
                    int k=py*8+px;
                    if(owners[k]!=0) return false;
                    owners[k]=(byte)(i+1);
                }
        }
        for(int i=0;i<64;i++)
        {
            int a=owners[i];
            if(a==0) continue;
            if((i&7)!=7) Pair(links,a,owners[i+1]);
            if(i<56) Pair(links,a,owners[i+8]);
        }
        ++linked;
        proposed+=(n*(n-1))>>1;
        for(int i=0;i<n;++i)
        {
            ulong bits=links[i];
            int at=0;
            while(bits!=0)
            {
                if((bits&255)==0) { bits>>=8; at+=8; continue; }
                int j=at+first[(byte)bits];
                connect(items[i],items[j]);
                ++touching;
                bits&=bits-1;
            }
        }
        return true;
    }
    private static IEnumerable<CodeInstruction> Nodes(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=265 || (c[4].operand as MethodInfo)?.Name!="DisconnectAndDestroyAllNodes" ||
           (c[40].operand as MethodInfo)?.Name!="createNodeAt" || (c[158].operand as MethodInfo)?.Name!="set_IsDirty" ||
           c[156].opcode!=OpCodes.Ldarg_0 || (c[164].operand as MethodInfo)?.Name!="notifyPfDataRecomputed" ||
           c[170].opcode!=OpCodes.Ldc_I4_0 || (c[186].operand as MethodInfo)?.Name!="connectNodesIfTouching" ||
           c[205].opcode!=OpCodes.Ldarg_0)
            throw new NotSupportedException("Pathability rectangles");
        var joined=generator.DefineLabel();
        c[205].labels.Add(joined);
        c.InsertRange(170,new[]{new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[170]),
            CodeInstruction.LoadField(typeof(Cap),"Parent"),new CodeInstruction(OpCodes.Ldarg_0),
            CodeInstruction.LoadField(typeof(Cap),"m_nodes",true),CodeInstruction.Call(typeof(ClearanceSlab),nameof(Adjacent)),
            new CodeInstruction(OpCodes.Brtrue,joined)});
        var ready=generator.DefineLabel();
        c[156].labels.Add(ready);
        c.InsertRange(5,new[]{new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldarg_0),
            CodeInstruction.LoadField(typeof(Cap),"Parent"),new CodeInstruction(OpCodes.Ldarg_0),
            CodeInstruction.LoadField(typeof(Cap),"m_nodes",true),new CodeInstruction(OpCodes.Ldarg_0),
            CodeInstruction.LoadField(typeof(Cap),"m_tileToNodeIdx",true),new CodeInstruction(OpCodes.Ldloc_0),
            CodeInstruction.Call(typeof(ClearanceSlab),nameof(Partition)),new CodeInstruction(OpCodes.Brtrue,ready)});
        return c;
    }
    internal static void Install(Harmony harmony)
    {
        Reset();
        if(typeof(Grid).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        var item=AccessTools.Inner(typeof(TerrainOccupancyManager),"OccupancyData");
        if(Marshal.SizeOf(item)!=12 || Marshal.OffsetOf(item,"EntityId")!=IntPtr.Zero ||
           Marshal.OffsetOf(typeof(EntityId),"Value")!=IntPtr.Zero || sizeof(EntityId)!=4) return;
        // A writer-version observer (for example FleetRay) must see each
        // store. Only the local arithmetic-only ServiceGrid pass may coexist.
        foreach(string name in new[]{"updateSteepnessInternal","updateHeightClearanceInternal"})
        {
            var p=Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(Chunk),name));
            if(p==null || p.Owners.Count==0) continue;
            if(p.Owners.Count!=1 || !p.Owners.Contains(harmony.Id) ||
               p.Prefixes.Count+p.Postfixes.Count+p.InnerPrefixes.Count+p.InnerPostfixes.Count+p.Finalizers.Count!=0 ||
               p.Transpilers.Count!=1 || p.Transpilers[0].PatchMethod.DeclaringType!=typeof(ServiceGrid) ||
               p.Transpilers[0].PatchMethod.Name!="Rows") return;
        }
        foreach(var t in new[]{typeof(Grid),typeof(Chunk),typeof(Provider),typeof(Entries),typeof(TerrainManager),
                              typeof(TerrainOccupancyManager),typeof(EntityId)})
            foreach(var m in AccessTools.GetDeclaredMethods(t))
                if(new[]{"RecomputeDirty","recomputeDirtySteepnessClearance","recomputeDirtyHeightClearance",
                    "getEncodedSteepness","getEncodedHeightClearance","GetEntityVehicleSurfaceAt","updateSteepness",
                    "updateHeightClearance","GetHeightOrOceanSurface","GetHeight","GetTileIndex","IsOcean","get_TerrainWidth",
                    "GetHeightClearance","GetClearanceAt","TryGetValue","get_IsValid","getLocalCoord"}.Contains(m.Name) &&
                    Harmony.GetPatchInfo(m)?.Owners.Count>0) return;
        var target=AccessTools.DeclaredMethod(typeof(Chunk),"RecomputeDirty");
        if(target.GetMethodBody()?.GetILAsByteArray()?.Length!=85) return;
        harmony.Patch(target,transpiler:new HarmonyMethod(typeof(ClearanceSlab),nameof(Dispatch)));
        available=3;
        bool Clean(MethodBase? m)=>m!=null && !(Harmony.GetPatchInfo(m)?.Owners.Count>0);
        var bitmap=AccessTools.DeclaredMethod(typeof(Chunk),"computePathabilityBitmap",new[]{typeof(int)});
        if(bitmap?.GetMethodBody()?.GetILAsByteArray()?.Length==203 &&
           AccessTools.GetDeclaredMethods(typeof(PathabilityBitmap)).All(Clean))
        {
            var p=Harmony.GetPatchInfo(bitmap);
            if(Clean(bitmap))
            {
                harmony.Patch(bitmap,transpiler:new HarmonyMethod(typeof(ServiceGrid),"Footprint"));
                available|=4;
            }
            else if(p!.Transpilers.Count==1 && p.Transpilers[0].PatchMethod.DeclaringType==typeof(ServiceGrid)) available|=4;
        }
        var update=AccessTools.DeclaredMethod(typeof(Cap),"recomputePfData",new[]{typeof(PathabilityBitmap)});
        if(update?.GetMethodBody()?.GetILAsByteArray()?.Length==766 && Clean(update) &&
           Clean(AccessTools.DeclaredMethod(typeof(Cap),"createNodeAt")) &&
           Clean(AccessTools.Constructor(typeof(Node),new[]{typeof(Cap),typeof(RectangleTerrainArea2i)})) &&
           AccessTools.GetDeclaredMethods(typeof(PathabilityBitmap)).All(Clean) &&
           AccessTools.GetDeclaredMethods(typeof(LystStruct<Node>)).All(Clean))
        {
            harmony.Patch(update,transpiler:new HarmonyMethod(typeof(ClearanceSlab),nameof(Nodes)));
            available|=8;
            var link=AccessTools.DeclaredMethod(typeof(Cap),"connectNodesIfTouching");
            if(link?.IsStatic==true && Clean(link) && link.GetMethodBody()?.GetILAsByteArray()?.Length==26 &&
               AccessTools.GetDeclaredMethods(typeof(Cap)).Where(m=>m.Name.IndexOf("areNodesTouching",StringComparison.Ordinal)>=0).All(Clean) &&
               Clean(AccessTools.DeclaredMethod(typeof(Node),"ConnectTo")) &&
               Clean(AccessTools.DeclaredMethod(typeof(Node),"insertEdgeOrdered")))
            {
                connect=(Action<Node,Node>)link.CreateDelegate(typeof(Action<Node,Node>));
                available|=16;
            }
        }
    }
}
