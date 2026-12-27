using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Designation;
using Manager=Mafi.Core.Terrain.Designation.TerrainDesignationsManager;
using Area=Mafi.Core.Terrain.Designation.TerrainDesignation;
using Tile=Mafi.Tile2iAndIndex;
using Tiles=Mafi.Collections.ReadonlyCollections.ReadOnlyArraySlice<Mafi.Tile2iAndIndex>;
using Entries=Mafi.Collections.Dict<Mafi.Tile2i,Mafi.Core.Terrain.Designation.TerrainDesignation>;
using Test=System.Func<Mafi.Core.Terrain.Designation.ITerrainDesignationsManager,Mafi.Tile2iAndIndex,Mafi.HeightTilesF,bool,bool>;

namespace CoISimProfiler;

internal static partial class RockAreas
{
    // Reuse only the immutable delegate kind on an exact live owner.
    // All four mutable bitmaps and the current target are read together
    // on every visit. A single change returns to Pass.Visit in-place.
    private struct PageLine
    {
        internal Area? Item;
        internal int Slot,Epoch,Rule;
    }
    private delegate bool Proof(Area item,Manager manager,int x,int y,int dx,int dy,int h,int wet,int rule);
    private static Proof? test;
    private static Test? pageMine,pageDump;
    private static Entries? pageTable;
    private static PageLine[] lines=Array.Empty<PageLine>();
    private static readonly AccessTools.FieldRef<Manager,TerrainManager> pageMap=
        AccessTools.FieldRefAccess<Manager,TerrainManager>("<TerrainManager>k__BackingField");
    private static readonly AccessTools.FieldRef<TerrainManager,TerrainManager.TerrainData> pageData=
        AccessTools.FieldRefAccess<TerrainManager,TerrainManager.TerrainData>("m_data");
    private static bool pageOn;
    private static int passCount,proven,returned,filled,ordinary;
    internal static void PageBegin()
    {
        passCount=proven=returned=filled=ordinary=0;
    }
    internal static void PageReset()
    {
        test=null; pageMine=pageDump=null; pageTable=null;
        lines=Array.Empty<PageLine>();
        pageOn=false;
        PageBegin();
    }
    internal static void PageSelect(bool value)
    {
        PageBegin();
        pageOn=false;
        if(!value || !Claims.Enabled || cap!=1) return;
        if(test==null)
        {
            var module=typeof(Area).Module;
            if(module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
               !AccessTools.Field(typeof(Area),"Prototype").IsInitOnly ||
               !AccessTools.Field(typeof(TerrainDesignationProto),"IsFulfilledMiningFn").IsInitOnly ||
               !AccessTools.Field(typeof(TerrainDesignationProto),"IsFulfilledDumpingFn").IsInitOnly) return;
            pageMine=(Test)((MethodInfo)module.ResolveMethod(0x06009caa)!).CreateDelegate(typeof(Test));
            pageDump=(Test)((MethodInfo)module.ResolveMethod(0x06009cab)!).CreateDelegate(typeof(Test));
            lines=new PageLine[65536];
            test=BindPage();
        }
        pageOn=true;
    }
    internal static string PageReport()=>
        $"ap_mode={(pageOn?1:0)} ap_batches={passCount} ap_proof={proven} ap_visit={returned} ap_load={filled} ap_stock={ordinary}";

    private static Proof BindPage()
    {
        var f=AccessTools.Field(typeof(Area),"<Manager>k__BackingField");
        var method=new DynamicMethod("CSL_CheckDesignation",typeof(bool),
            new[]{typeof(Area),typeof(Manager),typeof(int),typeof(int),typeof(int),typeof(int),typeof(int),typeof(int),typeof(int)},
            typeof(RockAreas),true);
        var il=method.GetILGenerator();
        var owner=il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Ldflda,f);il.Emit(OpCodes.Ldfld,AccessTools.Field(f.FieldType,"Value"));
        il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Beq,owner);
        il.Emit(OpCodes.Ldc_I4_0);il.Emit(OpCodes.Ret);
        il.MarkLabel(owner);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda,AccessTools.Field(typeof(Area),"<Data>k__BackingField"));
        foreach(var name in new[]{"m_tilesFulfilledMiningBitmap","m_tilesFulfilledDumpingBitmap","m_tilesFulfilledBitmap","m_isOceanBitmap"})
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld,AccessTools.Field(typeof(Area),name));
        }
        for(short j=2;j<=8;j++) il.Emit(OpCodes.Ldarg,j);
        il.Emit(OpCodes.Call,AccessTools.DeclaredMethod(typeof(RockAreas),nameof(PageProof)));
        il.Emit(OpCodes.Ret);
        return (Proof)method.CreateDelegate(typeof(Proof));
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool PageProof(ref DesignationData data,uint mined,uint placed,uint done,uint sea,
        int x,int y,int dx,int dy,int h,int wet,int rule)
    {
        if(data.OriginTile.X!=x || data.OriginTile.Y!=y)return false;
        int a=data.OriginTargetHeight.Value,b=data.PlusYTargetHeight.Value,c=data.PlusXTargetHeight.Value,d=data.PlusXyTargetHeight.Value;
        const int max=1<<18;
        if((uint)(a+max)>2*max || (uint)(b+max)>2*max || (uint)(c+max)>2*max || (uint)(d+max)>2*max)return false;
        int left=4*a+(b-a)*dy,right=4*c+(d-c)*dy;
        int target=(4*left+(right-left)*dx)<<6;
        if((rule&1)!=0 && h<=target && dx!=4 && dy!=4 || (rule&2)!=0 && h<target)return false;
        uint bit=1u<<(dx+5*dy);
        uint good=(rule&1)==0 || h<=target?uint.MaxValue:0;
        uint ocean=wet!=0?uint.MaxValue:0;
        return (((mined^good)|(done^good)|~placed|(sea^ocean))&bit)==0;
    }
    private struct PageReader
    {
        private HeightTilesF[] heights;
        private ushort[] flags;
        internal void Reload(ref Pass p)
        {
            if(!ReferenceEquals(pageTable,p.Table))
            {
                Array.Clear(lines,0,lines.Length);
                pageTable=p.Table;
            }
            ref var data=ref pageData(pageMap(p.Source));
            heights=data.Heights; flags=data.Flags;
        }
        internal static int Kind(Area a)
        {
            var m=a.Prototype.IsFulfilledMiningFn.ValueOrNull;
            var d=a.Prototype.IsFulfilledDumpingFn.ValueOrNull;
            if(m!=null && !m.Equals(pageMine) || d!=null && !d.Equals(pageDump))return 0;
            return (m!=null?1:0)|(d!=null?2:0);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Check(ref Pass p,Tile t,int x,int y)
        {
            int i=(x>>2)+(y>>2)*p.Columns;
            if((uint)i>=(uint)p.Size || (p.Presence[i>>6]&(1UL<<i))==0)return;
            ref var row=ref lines[i&65535];
            var item=row.Item;
            if(item==null || row.Slot!=i || row.Epoch!=p.Epoch)
            {
                if(!p.Table.TryGetValue(new Tile2i(x,y),out item))return;
                row=new PageLine{Slot=i,Item=item,Epoch=p.Epoch,Rule=Kind(item)};
                ++filled;
            }
            int id=t.IndexRaw;
            if(row.Rule!=0 && (uint)id<(uint)heights.Length && (uint)id<(uint)flags.Length &&
                test!(item,p.Source,x,y,t.X-x,t.Y-y,heights[id].Value.RawValue,flags[id]&4,row.Rule))
            {
                ++proven;
                return;
            }
            // Call the older path on every mutation. It retains the
            // completion hook, any recursive changes and the cache refresh.
            ++returned;
            if(row.Rule==0)++ordinary;
            p.Visit(t,x,y);
            Reload(ref p);
        }
    }
    private static bool TryAreaPage(ref Pass p,Tiles tiles)
    {
        if(!pageOn || !Claims.Enabled || p.Source.GetType()!=typeof(Manager) || tiles.Length<16 ||
           pageMap(p.Source)==null || p.Table==null || !p.Table.HasDefaultComparer)return false;
        ++passCount;
        vertices+=tiles.Length;
        var page=new PageReader();
        page.Reload(ref p);
        foreach(var t in tiles)
        {
            int x=t.X&~3,y=t.Y&~3;
            page.Check(ref p,t,x,y);
            if(x==t.X)
            {
                page.Check(ref p,t,x-4,y);
                if(y==t.Y)page.Check(ref p,t,x-4,y-4);
            }
            if(y==t.Y)page.Check(ref p,t,x,y-4);
        }
        return true;
    }
}
