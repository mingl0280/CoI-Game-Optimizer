using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Numerics;
using Mafi.Core.Buildings.Mine;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Designation;
using Mafi.Core.Vehicles.Excavators;
using Row=Mafi.Core.Terrain.Designation.TerrainDesignation;

namespace CoISimProfiler;

// Narrow only the b640 DefaultMine.TrySelect query. The original captured
// predicate and game scorer still decide every possible winner in original
// dictionary order. Never reuse assignment, reachability or score state.
internal static class MineRank
{
    private static readonly Type Self=typeof(MineRank);
    private static readonly AccessTools.FieldRef<List<Row>,int> Version=
        AccessTools.FieldRefAccess<List<Row>,int>("_version");
    private static readonly List<Polygon2iFast?> Areas=new List<Polygon2iFast?>();
    private static readonly List<Row> Outside=new List<Row>();
    private static readonly Dictionary<Tile2i,bool> Memo=new Dictionary<Tile2i,bool>();
    private static List<Row>? current;
    private static bool installed;
    private static int stamp,mode,queries,changes,builds,errors,checks,shadow,products,occupied;
    private static long rows,removed,pruned,accepted,calls;
    internal static void Select(int flags)
    {
        if((uint)flags>3)throw new ArgumentOutOfRangeException(nameof(flags));
        mode=installed?flags:0;
        queries=changes=builds=checks=products=occupied=0;
        rows=removed=pruned=accepted=calls=0;
    }
    internal static void Reset()
    {
        installed=false;
        Select(0);current=null;stamp=errors=shadow=0;
        Outside.Clear();Areas.Clear();Memo.Clear();
    }
    internal static string Report()=>$"mr_mode={mode} mr_queries={queries} mr_areas={Areas.Count} mr_towers={changes} "+
        $"mr_build={builds} mr_product={products} mr_rows={rows} mr_covered={removed} mr_pruned={pruned} mr_calls={calls} "+
        $"mr_pass={accepted} mr_jobs={occupied} mr_checks={checks} mr_mismatch={errors}";
    internal static void Install(Harmony h)
    {
        Reset();
        var atd=ModCompatibility.Atd;
        if(atd==null)return;
        var host=atd.GetType("AutoTerrainDesignations.AutoDepthDesignation+DefaultMine",true)!;
        var where=AccessTools.DeclaredMethod(host,"TrySelect");
        if(!AtdBuild.Known(atd.ManifestModule.ModuleVersionId) ||
           typeof(Row).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b") ||
           Harmony.GetPatchInfo(where)?.Transpilers.Any(p=>p.PatchMethod.DeclaringType==typeof(MineGround))!=true)
            throw new NotSupportedException("Install MineGround b640 first");
        void Pin(Type type,params string[] names)
        {
            foreach(var n in names)
            {
                var found=AccessTools.GetDeclaredMethods(type).Where(m=>m.Name==n).ToArray();
                if(found.Length==0 || found.Any(m=>(Harmony.GetPatchInfo(m)?.Owners.Count??0)!=0))
                    throw new NotSupportedException("Changed ranking callback "+type.Name+"."+n);
            }
        }
        var manager=typeof(TerrainDesignationsManager);
        var scorer=manager.GetNestedType("DesignationScorer",BindingFlags.NonPublic)!;
        Pin(scorer,"ScorePartial","ScoreRest");
        Pin(manager,"tryFindBestDesignation");
        Pin(typeof(Row),"get_IsDestroyed","IsReadyToBeMined","CanBeAssigned","get_CenterTileCoord",
            "get_Penalty","get_UnreachableVehiclesCount","get_OriginTileCoord","CountFulfilledTiles");
        Pin(host,"IsOutsideTowers");
        Pin(host.GetNestedType("<>c__DisplayClass30_0",BindingFlags.NonPublic)!,"<IsOutsideTowers>b__0");
        Pin(host.GetNestedType("<>c__DisplayClass31_0",BindingFlags.NonPublic)!,"<TrySelect>b__0");
        Pin(typeof(MineTowersManager),"get_Towers");
        Pin(typeof(MineTower),"get_Area");
        Pin(typeof(PolygonTerrainArea2i),"ContainsTile");
        Pin(typeof(Polygon2iFast),"ContainsWithPerimeter");
        Pin(typeof(Excavator),"get_PrioritizedProduct");
        var target=AccessTools.DeclaredMethod(manager,"TryFindBestReadyToFulfill");
        var hooks=Harmony.GetPatchInfo(target);
        if(hooks!=null && hooks.Prefixes.Concat(hooks.Postfixes).Concat(hooks.Transpilers).Concat(hooks.Finalizers)
           .Any(p=>p.PatchMethod.DeclaringType!=typeof(JobProbe)))
            throw new NotSupportedException("Changed designation scorer");
        h.Patch(where,transpiler:new HarmonyMethod(Self,nameof(Translate)){priority=Priority.Last});
        installed=true;
    }
    private static IEnumerable<CodeInstruction> Translate(IEnumerable<CodeInstruction> instructions,MethodBase original)
    {
        var c=instructions.ToList();
        if(!c.Any(i=>i.Calls(AccessTools.DeclaredMethod(typeof(MineGround),"Source"))))return c;
        var site=c.Single(i=>i.operand is MethodInfo m && m.DeclaringType==typeof(Enumerable) && m.Name=="Where");
        var towers=AccessTools.Field(original.DeclaringType,"m_towers");
        if(site.opcode!=OpCodes.Call || towers?.FieldType!=typeof(MineTowersManager))
            throw new NotSupportedException("Unknown global mine filter");
        c.InsertRange(c.IndexOf(site),new[]{new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(site),
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldfld,towers)});
        site.operand=AccessTools.DeclaredMethod(Self,nameof(Narrow));
        return c;
    }
    private static bool Covered(Tile2i center)
    {
        if(Memo.TryGetValue(center,out bool value))return value;
        for(int i=0;i<Areas.Count;++i)
        {
            var polygon=Areas[i];
            if(polygon!=null && polygon.ContainsWithPerimeter(center.Vector2i)){value=true;break;}
        }
        Memo.Add(center,value);
        return value;
    }
    private static List<Row> Project(List<Row> list,MineTowersManager manager)
    {
        // ContainsTile reads exactly Area.PolygonFast and center.Vector2i.
        // Polygon2iFast owns immutable edges. A replacement with identical
        // bounds still changes the identity and invalidates all old answers.
        var towers=manager.Towers;
        bool dirty=Areas.Count!=towers.Count;
        int count=towers.Count;
        if(Areas.Count>count)Areas.RemoveRange(count,Areas.Count-count);
        for(int i=0;i<count;++i)
        {
            var t=towers[i];
            var p=t.IsDestroyed?null:t.Area.PolygonFast.ValueOrNull;
            if(i>=Areas.Count)Areas.Add(p);
            else if(!ReferenceEquals(p,Areas[i])){Areas[i]=p;dirty=true;}
        }
        int version=Version(list);
        if(dirty || !ReferenceEquals(current,list)){Memo.Clear();++changes;}
        if(dirty || !ReferenceEquals(current,list) || stamp!=version)
        {
            current=null;
            Outside.Clear();
            foreach(var d in list)if(!Covered(d.CenterTileCoord))Outside.Add(d);
            current=list;stamp=version;++builds;
        }
        if((++shadow&127)==0)
        {
            ++checks;
            int pos=0;
            foreach(var d in list)
            {
                bool covered=false;
                for(int k=0;k<count;++k)
                    if(!towers[k].IsDestroyed && towers[k].Area.ContainsTile(d.CenterTileCoord)){covered=true;break;}
                if(!covered && (pos>=Outside.Count || !ReferenceEquals(Outside[pos++],d))){++errors;return list;}
            }
            if(pos!=Outside.Count){++errors;return list;}
        }
        removed+=list.Count-Outside.Count;
        return Outside;
    }
    private static IEnumerable<Row> Narrow(IEnumerable<Row> items,Func<Row,bool> test,Excavator excavator,MineTowersManager towers)
    {
        if(mode==0 || errors!=0 || items.GetType()!=typeof(List<Row>))return items.Where(test);
        var list=(List<Row>)items;
        ++queries;rows+=list.Count;
        if((mode&1)!=0 && towers.GetType()==typeof(MineTowersManager))list=Project(list,towers);
        bool preferred=excavator.PrioritizedProduct.HasValue;
        if(preferred)++products;
        if((mode&2)==0 || errors!=0 || preferred)return list.Where(test);
        return Scan(list,test,excavator.GroundPositionTile2i-new RelTile2i(2,2));
    }
    private static IEnumerable<Row> Scan(List<Row> list,Func<Row,bool> test,Tile2i position)
    {
        int bound=int.MaxValue;
        bool any=false;
        foreach(var d in list)
        {
            // b640 no-tower partial, with enough headroom that no integer
            // arithmetic or Q10 intermediate saturates. For other inputs
            // retain the original predicate and never tighten the bound.
            var origin=d.OriginTileCoord;
            long x=(long)position.X-origin.X,y=(long)position.Y-origin.Y;
            int penalty=d.Penalty,count=d.UnreachableVehiclesCount;
            long distance=Math.Abs(x)+Math.Abs(y);
            bool safe=distance<=1000000 && penalty>=-250000 && penalty<=250000 && count<=10000;
            long partial=distance/2+penalty+50L*count;
            if(safe && partial>bound){++pruned;continue;}
            ++calls;
            if(!test(d))continue;
            if(!any){any=true;++occupied;}
            ++accepted;
            yield return d;
            // Given a true predicate the incumbent is now no worse than
            // partial + 12 (integer (25 - popcount) / 2). If this row had
            // already lost on partial alone that same inequality holds.
            // Test equality normally to retain the origin tie-break.
            if(safe)bound=Math.Min(bound,(int)partial+12);
        }
    }
}
