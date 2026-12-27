using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Terrain.Designation;
using Manager=Mafi.Core.Terrain.Designation.TerrainDesignationsManager;
using Area=Mafi.Core.Terrain.Designation.TerrainDesignation;
using Entries=Mafi.Collections.Dict<Mafi.Tile2i,Mafi.Core.Terrain.Designation.TerrainDesignation>;
using Tile=Mafi.Tile2iAndIndex;
using Tiles=Mafi.Collections.ReadonlyCollections.ReadOnlyArraySlice<Mafi.Tile2iAndIndex>;

namespace CoISimProfiler;

// Fast path for the height event only. A corner has up to four owners.
// A completion event may replace the next owner, even on this same vertex.
internal static partial class RockAreas
{
    private static readonly AccessTools.StructFieldRef<BitMap,ulong[]> words=AccessTools.StructFieldRefAccess<BitMap,ulong[]>("m_data");
    private static readonly AccessTools.FieldRef<Manager,BitMap> presence=AccessTools.FieldRefAccess<Manager,BitMap>("m_designationExistsBitmap");
    private static readonly AccessTools.FieldRef<Manager,int> stride=AccessTools.FieldRefAccess<Manager,int>("m_designationBitmapWidth");
    private static readonly AccessTools.FieldRef<Manager,Entries> map=AccessTools.FieldRefAccess<Manager,Entries>("m_designations");
    private static readonly AccessTools.FieldRef<Manager,Entries> waiting=AccessTools.FieldRefAccess<Manager,Entries>("m_notFulfilledAreas");
    private static readonly AccessTools.FieldRef<Entries,int> generation=AccessTools.FieldRefAccess<Entries,int>("m_version");
    private static readonly AccessTools.FieldRef<Area,DesignationData> coordinates=AccessTools.FieldRefAccess<Area,DesignationData>("<Data>k__BackingField");
    private static Action<Area,Tile,HeightTilesF> update=null!;
    private static Action<Manager,Area> notify=null!;
    private static Action<Manager,Tile,Tile2i,bool> original=null!;
    private static int cap,thread,mode,vertices,probes,hits,changes,miss,slow;
    private static bool entered;
    private static readonly Area?[] cache=new Area?[65536];
    private static readonly int[] stamp=new int[65536];
    private static Entries? last;
    internal static void Begin()
    {
        thread=Environment.CurrentManagedThreadId;
        vertices=probes=hits=changes=miss=slow=0;
        Claims.Begin();
        PageBegin();
    }
    internal static void Select(int requested) { mode=requested&cap; Begin(); }
    internal static void Reset()
    {
        mode=cap=thread=0;
        last=null;
        Claims.Reset();
        PageReset();
        Array.Clear(cache,0,cache.Length);
    }
    internal static string Report()=>
        Claims.Report()+" "+
        PageReport()+" "+
        FormattableString.Invariant(
        $"ra_cap={cap} ra_mode={mode} ra_cells={vertices} ra_lookup={probes} ra_cached={hits} ra_changes={changes} ra_miss={miss} ra_slow={slow}");

    private struct Pass
    {
        internal Manager Source;
        internal int Columns,Size;
        internal ulong[] Presence;
        internal Entries Table;
        internal int Epoch;
        internal void Read()
        {
            ref var f=ref presence(Source);
            Presence=words(ref f);
            Size=f.Size;
            Columns=stride(Source);
            Table=map(Source);
            Epoch=generation(Table);
            if(!ReferenceEquals(last,Table))
            {
                last=Table;
                Array.Clear(cache,0,cache.Length);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Visit(Tile t,int x,int y)
        {
            int i=(x>>2)+(y>>2)*Columns;
            if((uint)i<(uint)Size && (Presence[i>>6]&(1UL<<i))!=0) Touch(t,x,y,i);
        }

        private void Touch(Tile t,int x,int y,int i)
        {
            ++probes;
            int k=i&65535;
            Area? d=cache[k];
            if(d!=null && stamp[k]==Epoch && coordinates(d).OriginTile.X==x && coordinates(d).OriginTile.Y==y)
                ++hits;
            else
            {
                if(!Table.TryGetValue(new Tile2i(x,y),out d)) { ++miss; return; }
                cache[k]=d;
                stamp[k]=Epoch;
            }
            ref var p=ref coordinates(d);
            int a=p.OriginTargetHeight.Value,b=p.PlusYTargetHeight.Value,c=p.PlusXTargetHeight.Value,e=p.PlusXyTargetHeight.Value;
            const int bound=1<<18;
            if(p.OriginTile.X!=x || p.OriginTile.Y!=y || (uint)(a+bound)>2*bound || (uint)(b+bound)>2*bound ||
               (uint)(c+bound)>2*bound || (uint)(e+bound)>2*bound)
            {
                ++slow;
                original(Source,t,new Tile2i(x,y),false);
            }
            else
            {
                // A whole-height bilinear surface with integer offsets in
                // [0,4] fits the game's fixed point grid without rounding.
                int dy=t.Y-y,left=4*a+(b-a)*dy,right=4*c+(e-c)*dy;
                var target=new HeightTilesF(Fix32.FromRaw((4*left+(right-left)*(t.X-x))<<6));
                if(Claims.Enabled && Claims.Apply(Source,d,t,target,t.X-x,dy)) return;
                bool before=d.IsFulfilled;
                update(d,t,target);
                if(before!=d.IsFulfilled)
                {
                    ++changes;
                    if(d.IsFulfilled) waiting(Source).Remove(d.OriginTileCoord);
                    else waiting(Source)[d.OriginTileCoord]=d;
                    notify(Source,d);
                }
            }
            // Reload after invoking the mod-defined fulfilment predicates.
            Read();
        }
    }
    private static bool Batch(Manager __instance,Tiles __0)
    {
        if(mode==0 || entered || thread!=Environment.CurrentManagedThreadId) return true;
        entered=true;
        try
        {
            var p=new Pass{Source=__instance};
            p.Read();
            if(p.Size<=0 || p.Columns<=0 || p.Presence==null || (p.Size-1)/64>=p.Presence.Length) return true;
            if(TryAreaPage(ref p,__0)) return false;
            vertices+=__0.Length;
            foreach(var t in __0)
            {
                int x=t.X&~3,y=t.Y&~3;
                p.Visit(t,x,y);
                if(x==t.X)
                {
                    p.Visit(t,x-4,y);
                    if(y==t.Y) p.Visit(t,x-4,y-4);
                }
                if(y==t.Y) p.Visit(t,x,y-4);
            }
            return false;
        }
        finally { entered=false; }
    }
    internal static void Install(Harmony h)
    {
        Reset();
        bool Safe(MethodInfo m)
        {
            var p=Harmony.GetPatchInfo(m);
            if(p==null) return true;
            return p.Prefixes.Count+p.Postfixes.Count+p.Finalizers.Count==0 && p.Transpilers.All(x=>
                x.PatchMethod.DeclaringType?.FullName=="CoISimProfiler.MaterialScatter" ||
                x.PatchMethod.DeclaringType?.FullName=="CoISimProfiler.MaterialIndex");
        }
        if(typeof(Manager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           !new[]{"onTileChanged","tileChangedInternal","tryGetDesignationAtOrigin","designationOriginToIndex","onHeightChangedBatch"}
             .All(k=>Safe(AccessTools.DeclaredMethod(typeof(Manager),k))) ||
           !AccessTools.GetDeclaredMethods(typeof(Area)).Where(m=>new[]{"TileChanged","GetOrigin","get_Data","get_OriginTileCoord",
             "get_IsFulfilled","GetTargetHeightAt","ContainsPosition"}.Contains(m.Name)).All(Safe) ||
           !AccessTools.GetDeclaredMethods(typeof(Entries)).All(Safe)) return;
        update=(Action<Area,Tile,HeightTilesF>)AccessTools.DeclaredMethod(typeof(Area),"updateBitmaps")
            .CreateDelegate(typeof(Action<Area,Tile,HeightTilesF>));
        notify=(Action<Manager,Area>)AccessTools.DeclaredMethod(typeof(Manager),"onDesignationFulfilledChanged")
            .CreateDelegate(typeof(Action<Manager,Area>));
        original=(Action<Manager,Tile,Tile2i,bool>)AccessTools.DeclaredMethod(typeof(Manager),"onTileChanged")
            .CreateDelegate(typeof(Action<Manager,Tile,Tile2i,bool>));
        h.Patch(AccessTools.DeclaredMethod(typeof(Manager),"onHeightChangedBatch"),
            prefix:new HarmonyMethod(typeof(RockAreas),nameof(Batch)));
        cap=1;
        Claims.Install();
    }
}
