using System;
using System.Linq;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Collections.ImmutableCollections;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Physics;
using Mafi.Core.Utils;
using Tile=Mafi.Tile2iAndIndex;
using Pool=Mafi.Collections.Queueue<Mafi.Tile2iAndIndex>;
using Watch=Mafi.EventNonSaveable<Mafi.Collections.ReadonlyCollections.ReadOnlyArraySlice<Mafi.Core.Terrain.Physics.TerrainCollapse>>;

namespace CoISimProfiler;
internal static partial class RockFlow
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Notice { internal Tile Position; internal int Kind,Pad; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Material { internal int Min,Max,Disrupted,After; }
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct Batch
    {
        internal Tile* Queue;
        internal ushort* Flags;
        internal HeightTilesF* Heights;
        internal TileMaterialLayers* Cells;
        internal ulong* Changed,Suppressed,Deferred;
        internal Material* Types;
        internal byte* Equal;
        internal Tile* Send;
        internal Notice* Messages;
        internal ulong A,B;
        internal int Width,Size,Capacity,Head,Length,Count;
        internal uint Queued,Ignore;
        internal int Pushed,Notices,Emit,Done,Tests,Moved,Skips,Reason;
    }
    internal static unsafe class Native
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Abi(int size,int notice,int material);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void Run(Batch* state);
        [StructLayout(LayoutKind.Sequential)]
        private struct PoolState
        {
            internal TileMaterialLayerOverflow* Links;
            internal int* Stack;
            internal int Length,Space,Count,Capacity,Pops,Pushes;
            internal Tile* Uphill;
            internal int Raised,Slots,Tail,Queued;
            internal fixed int Offsets[8];
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Deep(Batch* state,PoolState* pool,int size);
        private static readonly AccessTools.StructFieldRef<LystStruct<TileMaterialLayerOverflow>,int> linkCount=
            AccessTools.StructFieldRefAccess<LystStruct<TileMaterialLayerOverflow>,int>("<Count>k__BackingField");
        private static readonly AccessTools.StructFieldRef<LystStruct<int>,int> freeCount=
            AccessTools.StructFieldRefAccess<LystStruct<int>,int>("<Count>k__BackingField");
        private static Deep? deep;
        private static bool extended;
        internal static int popped,pushed;
        internal static int raised,queued;
        internal static void Extend(bool enable) { extended=enable && deep!=null; }
        private static Run execute=null!;
        private static bool ready;
        internal static bool Enabled;
        internal static int calls,cells,moves,handed;
        internal static readonly int[] refusals=new int[9];
        internal static void Begin()
        {
            calls=cells=moves=handed=0;
            popped=pushed=raised=queued=0;
            Array.Clear(refusals,0,refusals.Length);
        }
        internal static void Reset()
        {
            ready=Enabled=false;
            execute=null!;
            deep=null;
            extended=false;
            Begin();
        }
        internal static void Select(int request) { Enabled=ready && request!=0; Begin(); }
        internal static string Report()=>
            $"rd_cap={(deep!=null?1:0)} rd_mode={(extended?1:0)} rd_pop={popped} rd_push={pushed} rd_up={raised} rd_add={queued} "+
            $"rn_cap={(ready?1:0)} rn_mode={(Enabled?1:0)} rn_calls={calls} rn_cells={cells} rn_moves={moves} rn_fallback={handed} "+
            string.Join(" ",refusals.Select((v,i)=>"rn_stop"+i+"="+v));
        internal static void Install()
        {
            Reset();
            if(available!=3 || IntPtr.Size!=8 || sizeof(Tile)!=8 || sizeof(TileMaterialLayers)!=24 ||
               sizeof(HeightTilesF)!=4 || ThicknessTilesF.Two.Value.RawValue!=2048 ||
               typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
            bool Clean(Type t,params string[] names)=>AccessTools.GetDeclaredMethods(t)
                .Where(m=>names.Contains(m.Name)).All(m=>(Harmony.GetPatchInfo(m)?.Owners.Count??0)==0);
            if(!Clean(typeof(TerrainManager),"MineMaterial","MineMaterial_RawNoEvents","mineTopLayerRaw","DumpMaterial",
                "dumpMaterialRawInternal","GetSecondLayerSlimOrNoneNoBedrock","addDeferredHeightChange",
                "get_DisruptedMaterialIds","get_MinedProducts","get_TerrainMaterials") ||
               !FleetPatchGuard.PermitsFixedTop(AccessTools.DeclaredMethod(typeof(TerrainManager),"DisruptTopLayer")) ||
               !Clean(typeof(TerrainManager.TerrainData),"PushNewFirstLayer","RemoveFirstLayer_noChecks") ||
               !Clean(typeof(BitMap),"ClearBit","SetBit","SetBitReportChanged") ||
               !Clean(typeof(IRandomExtensions),"TestProbability","NextFloat","NextInt","NextLong","NextDouble") ||
               !Clean(typeof(XorRsr128PlusGenerator),"NextUlong") || !Clean(typeof(Percent),"FromRatio") ||
               !Clean(typeof(TerrainMaterialThicknessSlim),"AsDisruptedIfPossible","get_SlimIdRaw","get_Thickness",
                   "op_Addition","op_Subtraction")) return;
            var abi=WaveGrid.Bind<Abi>("wave_rock_abi");
            execute=WaveGrid.Bind<Run>("wave_rock_run");
            ready=abi(sizeof(Batch),sizeof(Notice),sizeof(Material))==0x6409;
            if(!ready || sizeof(TileMaterialLayerOverflow)!=8 ||
               !Clean(physics,"tryQueueNewUphillTile") ||
               !Clean(typeof(TerrainManager),"get_EightNeighborsDeltas") ||
               !Clean(typeof(Set<Tile>),"Add") ||
               !Clean(typeof(TerrainManager.TerrainData),
               "AddLayerToOverflow","RemoveFirstLayerFromOverflow_noChecks") ||
               !Clean(typeof(LystStruct<int>),"PopLast","Add","get_Count","set_Count","get_IsNotEmpty") ||
               !Clean(typeof(LystStruct<TileMaterialLayerOverflow>),"Add","get_Item","set_Item","get_Count","set_Count")) return;
            var entry=WaveGrid.Bind<Deep>("wave_rock_deep");
            if(entry(null,null,sizeof(PoolState))==0x640a) deep=entry;
        }
        internal static void Process(void* p,ref TerrainManager.TerrainData map,Pool q,Set<Tile> hills,
            Tile[] uphill,int[] offsets)
        {
            if(!extended) { Process(p); return; }
            // A managed suffix can grow either list. Rebind both before every
            // prefix and publish both counts before handing control back.
            ref var links=ref map.MaterialLayersOverflow;
            ref var stack=ref map.MaterialLayersOverflowFreeIndices;
            var l=links.GetBackingArray();
            var f=stack.GetBackingArray();
            ref int n=ref linkCount(ref links);
            ref int m=ref freeCount(ref stack);
            ref int end=ref tail(q);
            ref int size=ref count(q);
            fixed(TileMaterialLayerOverflow* items=l)
            fixed(int* free=f)
            fixed(Tile* wake=uphill)
            {
                var extra=new PoolState{Links=items,Stack=free,Length=n,Space=l?.Length??0,Count=m,Capacity=f?.Length??0,
                    Uphill=offsets.Length==8?wake:null,Tail=end,Slots=((Batch*)p)->Capacity-size};
                for(int j=0;j<offsets.Length;++j) extra.Offsets[j]=offsets[j];
                ++calls;
                    deep!((Batch*)p,&extra,sizeof(PoolState));
                n=extra.Length; m=extra.Count;
                end=extra.Tail;
                size+=extra.Queued;
                for(int j=0;j<extra.Raised;++j) hills.Add(wake[j]);
                raised+=extra.Raised; queued+=extra.Queued;
                popped+=extra.Pops; pushed+=extra.Pushes;
            }
        }
        internal static void Process(void* p) { ++calls; execute((Batch*)p); }
    }

    private sealed partial class Solver
    {
        private static readonly AccessTools.FieldRef<XorRsr128PlusGenerator,ulong> left=
            AccessTools.FieldRefAccess<XorRsr128PlusGenerator,ulong>("m_state0");
        private static readonly AccessTools.FieldRef<XorRsr128PlusGenerator,ulong> right=
            AccessTools.FieldRefAccess<XorRsr128PlusGenerator,ulong>("m_state1");
        private static readonly AccessTools.FieldRef<TerrainManager,BitMap> deferred=
            AccessTools.FieldRefAccess<TerrainManager,BitMap>("m_deferredHeightBitmap");
        private static readonly AccessTools.FieldRef<TerrainManager,Lyst<Tile>> changedTiles=
            AccessTools.FieldRefAccess<TerrainManager,Lyst<Tile>>("m_deferredHeightChangedTiles");
        private static readonly AccessTools.FieldRef<Pool,int> first=AccessTools.FieldRefAccess<Pool,int>("m_head");
        private static readonly AccessTools.FieldRef<object,Set<Tile>> uphillWrite=
            AccessTools.FieldRefAccess<Set<Tile>>(physics,"m_uphillTilesToUpdateWrite");
        private sealed class Store
        {
            internal readonly Material[] Properties;
            internal readonly byte[] Equal;
            internal readonly Lyst<TerrainCollapse> Events;
            internal readonly Watch Listener;
            internal readonly Tile[] Outgoing=new Tile[24000];
            internal readonly Notice[] Notices=new Notice[16000];
            internal readonly Tile[] Wake=new Tile[8000*8];
            internal readonly int[] Neighbors;
            internal Store(Solver solver)
            {
                var t=solver.Terrain;
                T Get<T>(string name)=>(T)AccessTools.Field(physics,name).GetValue(solver.Owner)!;
                Events=Get<Lyst<TerrainCollapse>>("m_pendingCollapses");
                Listener=Get<Watch>("m_collapsed");
                var offsets=new int[8];
                int lengthOfList=0,width=t.TerrainWidth;
                var center=new Tile(2,2,2*width+2);
                foreach(var delta in t.EightNeighborsDeltas)
                {
                    var tile=center+delta;
                    int dx=tile.X-2,dy=tile.Y-2;
                    if(lengthOfList==8 || Math.Abs(dx)>1 || Math.Abs(dy)>1 || (dx==0 && dy==0) ||
                       tile.IndexRaw-center.IndexRaw!=dx+dy*width) { lengthOfList=0; break; }
                    offsets[lengthOfList++]=dx+dy*width;
                }
                Neighbors=lengthOfList==8 && Get<uint>("m_tileMaskIgnoreOrAlreadyQueued")==(solver.Ignore|solver.Queued)?
                    offsets:Array.Empty<int>();
                var post=Get<ImmutableArray<bool>>("m_disruptAfterCollapseCache");
                int length=t.TerrainMaterials.Length;
                if(length>256 || length<1 || length!=t.DisruptedMaterialIds.Length || length!=t.MinedProducts.Length ||
                   length!=post.Length || length!=solver.Ranges.Length)
                {
                    Properties=Array.Empty<Material>();
                    Equal=Array.Empty<byte>();
                    return;
                }
                Properties=new Material[length];
                Equal=new byte[length*length];
                for(int i=0;i<length;i++)
                {
                    var p=solver.Ranges[i];
                    Properties[i]=new Material{Min=p.Min.Value.RawValue,Max=p.Max.Value.RawValue,
                        Disrupted=t.DisruptedMaterialIds[i].Value,After=post[i]?1:0};
                    for(int j=0;j<length;j++)
                        Equal[i*length+j]=(byte)(t.MinedProducts[i]==t.MinedProducts[j]?1:0);
                }
            }
        }
        private Store? store;
        internal unsafe bool NativeLoop(int n)
        {
            if(n<24 || n>8000 || !(Rng is XorRsr128PlusGenerator r) || r.GetType()!=typeof(XorRsr128PlusGenerator))
                return false;
            var a=store??=new Store(this);
            if(a.Properties.Length==0) return false;
            ref var data=ref world(Terrain);
            int size=data.Flags.Length;
            var record=data.ChangedTiles;
            var before=bits(ref record);
            var queueFlags=bits(ref suppressed(Terrain));
            var pending=bits(ref deferred(Terrain));
            int words=(size+63)>>6;
            if(before==null || queueFlags==null || pending==null || before.Length<words ||
               queueFlags.Length<words || pending.Length<words || size<9 || data.Width>=size/2) return false;
            var output=changedTiles(Terrain);
            ref int start=ref first(Pending);
            ref int length=ref count(Pending);
            ref ulong l=ref left(r);
            ref ulong h=ref right(r);
            fixed(ushort* flags=data.Flags)
            fixed(HeightTilesF* heights=data.Heights)
            fixed(TileMaterialLayers* maps=data.MaterialLayers)
            fixed(ulong* clear=queueFlags,edit=before,touched=pending)
            fixed(Material* lookup=a.Properties)
            fixed(byte* recipe=a.Equal)
            fixed(Tile* outgoing=a.Outgoing)
            fixed(Notice* notice=a.Notices)
            {
                var batch=new Batch{Flags=flags,Heights=heights,Cells=maps,Changed=edit,Suppressed=clear,Deferred=touched,
                    Types=lookup,Equal=recipe,Send=outgoing,Messages=notice,Width=data.Width,Size=size,
                    Queued=Queued,Ignore=Ignore,Count=a.Properties.Length,Emit=a.Listener.RegisteredEventsCount>0?1:0};
                while(n>0)
                {
                    var items=content(Pending);
                    fixed(Tile* basePtr=items)
                    {
                        batch.Queue=basePtr;
                        batch.Head=start;
                        batch.Capacity=items.Length;
                        batch.Length=n;
                        batch.A=l;
                        batch.B=h;
                        Native.Process(&batch,ref data,Pending,uphillWrite(Owner),a.Wake,a.Neighbors);
                    }
                    // No observable callbacks in a native prefix. Replay its
                    // unique changed positions in insertion order, including
                    // both transfers, before the very next managed operation.
                    l=batch.A; h=batch.B;
                    start=batch.Head; length-=batch.Done;
                    for(int j=0;j<batch.Pushed;j++) output.Add(outgoing[j]);
                    for(int j=0;j<batch.Notices;j++) a.Events.Add(new TerrainCollapse(notice[j].Position,notice[j].Kind));
                    Native.cells+=batch.Done; Native.moves+=batch.Moved;
                    visits+=batch.Done; processed+=batch.Done-batch.Skips; ignored+=batch.Skips;
                    attempted+=batch.Tests; falls+=batch.Moved;
                    n-=batch.Done;
                    if(n==0) break;
                    ++Native.refusals[batch.Reason];
                    int take=batch.Done<3 && batch.Reason!=8?Math.Min(6,n):1;
                    Execute(take);
                    Native.handed+=take;
                    n-=take;
                }
            }
            return true;
        }
    }
}
