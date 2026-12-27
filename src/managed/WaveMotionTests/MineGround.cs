using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Core.Terrain.Designation;
using Entries=Mafi.Collections.Dict<Mafi.Tile2i,Mafi.Core.Terrain.Designation.TerrainDesignation>;

namespace CoISimProfiler;

// ATD's unassigned diggers enumerate the whole world's mining dictionary.
// Keep only positions whose bitmap isn't fully mined, in the exact b640
// dictionary slot order. All remaining ATD predicates and stock scoring
// run normally, including claims, reachability and live tower coverage.
internal static class MineGround
{
    private static readonly Type Self=typeof(MineGround),Mining=typeof(TerrainMiningManager),Bits=typeof(MineFrontier);
    private static readonly AccessTools.FieldRef<TerrainMiningManager,Entries> Dict=
        AccessTools.FieldRefAccess<TerrainMiningManager,Entries>("m_miningDesignations");
    private static readonly AccessTools.FieldRef<Entries,int> Version=AccessTools.FieldRefAccess<Entries,int>("m_version");
    private static readonly Func<Entries,Tile2i,int> Find=(Func<Entries,Tile2i,int>)
        AccessTools.DeclaredMethod(typeof(Entries),"findEntry").CreateDelegate(typeof(Func<Entries,Tile2i,int>));
    private static readonly List<TerrainDesignation> Ready=new List<TerrainDesignation>();
    private static Entries? cached;
    private static bool installed;
    private static int stamp,epoch,observed,owner,mode,queries,builds,checks,flips,errors,events,updates;
    private static long seen,scanned,skipped;
    internal static void Select(int mask)
    {
        if((uint)mask>1)throw new ArgumentOutOfRangeException(nameof(mask));
        mode=installed?mask:0;queries=builds=checks=flips=events=updates=0;scanned=skipped=0;
    }
    internal static void Reset()
    {
        installed=false;
        Select(0);cached=null;owner=errors=stamp=0;observed=Volatile.Read(ref epoch);seen=0;Ready.Clear();
    }
    internal static string Report()=>$"mg_mode={mode} mg_queries={queries} mg_build={builds} mg_checks={checks} "+
        $"mg_changes={flips} mg_events={events} mg_updates={updates} mg_map={cached?.Count??0} mg_open={Ready.Count} "+
        $"mg_scanned={scanned} mg_skip={skipped} mg_mismatch={errors}";
    internal static void Install(Harmony h)
    {
        Reset();
        var a=ModCompatibility.Atd;
        if(a==null)return;
        if(!AtdBuild.Known(a.ManifestModule.ModuleVersionId) ||
           Mining.Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))
            throw new NotSupportedException("World mine version");
        var d=typeof(TerrainDesignation);
        var map=AccessTools.DeclaredMethod(d,"updateBitmaps");
        if(Harmony.GetPatchInfo(map)?.Transpilers.Any(p=>p.PatchMethod.DeclaringType==Bits && p.PatchMethod.Name=="Watch")!=true)
            throw new InvalidOperationException("Install MineFrontier first");
        var host=a.GetType("AutoTerrainDesignations.AutoDepthDesignation+DefaultMine",true)!;
        MethodInfo Guard(Type t,string name,int size)
        {
            var method=AccessTools.DeclaredMethod(t,name);
            if(method?.GetMethodBody()?.GetILAsByteArray()?.Length!=size || Harmony.GetPatchInfo(method)?.Owners.Count>0)
                throw new NotSupportedException("Changed world mine "+name);
            return method;
        }
        var select=Guard(host,"TrySelect",118);
        Guard(Mining,"get_MiningDesignations",12);
        var added=Guard(Mining,"designationAdded",61);
        var removed=Guard(Mining,"designationRemoved",61);
        foreach(string name in new[]{"get_IsDestroyed","get_IsMiningNotFulfilled","get_OriginTileCoord","IsReadyToBeMined"})
            foreach(var m in AccessTools.GetDeclaredMethods(d).Where(x=>x.Name==name))
                if(Harmony.GetPatchInfo(m)?.Owners.Count>0)throw new NotSupportedException("Modified designation "+name);
        h.Patch(AccessTools.DeclaredMethod(Bits,"Changed"),prefix:new HarmonyMethod(Self,nameof(Change)));
        h.Patch(AccessTools.DeclaredMethod(Bits,"Invalidate"),prefix:new HarmonyMethod(Self,nameof(Expire)));
        h.Patch(added,postfix:new HarmonyMethod(Self,nameof(Added)));
        h.Patch(removed,prefix:new HarmonyMethod(Self,nameof(BeforeRemove)),postfix:new HarmonyMethod(Self,nameof(Removed)));
        h.Patch(select,transpiler:new HarmonyMethod(Self,nameof(Translate)));
        installed=true;
    }
    private static IEnumerable<CodeInstruction> Translate(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        var get=AccessTools.Method(typeof(ITerrainMiningManager),"get_MiningDesignations");
        var op=c.Single(i=>i.Calls(get));
        op.opcode=OpCodes.Call;op.operand=AccessTools.DeclaredMethod(Self,nameof(Source));
        return c;
    }
    private static void Expire()=>Interlocked.Increment(ref epoch);
    private static bool Owned()
    {
        if(owner!=Thread.CurrentThread.ManagedThreadId){Expire();return false;}
        return observed==Volatile.Read(ref epoch);
    }
    private static void Change(TerrainDesignation __0)
    {
        var map=cached;
        if(map==null || !Owned() || stamp!=Version(map))return;
        ++events;
        if(!map.TryGetValue(__0.OriginTileCoord,out var d) || !ReferenceEquals(d,__0))return;
        Update(map,d,d.IsMiningNotFulfilled);
    }
    private static void Update(Entries map,TerrainDesignation d,bool active)
    {
        int key=Find(map,d.OriginTileCoord);
        int l=0,r=Ready.Count;
        while(l<r)
        {
            int middle=l+((r-l)>>1);
            int previous=Find(map,Ready[middle].OriginTileCoord);
            if(previous<0 || key<0){Expire();return;}
            if(previous<key)l=middle+1;
            else r=middle;
        }
        if((l<Ready.Count && ReferenceEquals(Ready[l],d))==active)return;
        if(active)Ready.Insert(l,d);
        else Ready.RemoveAt(l);
        ++flips;
    }
    private static void Added(TerrainMiningManager __instance,TerrainDesignation __0)
    {
        var map=cached;
        if(map==null || !ReferenceEquals(map,Dict(__instance)) || !Owned() || Version(map)!=unchecked(stamp+1))return;
        if(!map.TryGetValue(__0.OriginTileCoord,out var d) || !ReferenceEquals(d,__0))return;
        if(d.IsMiningNotFulfilled)Update(map,d,true);
        stamp=Version(map);++updates;
    }
    private static void BeforeRemove(TerrainMiningManager __instance,TerrainDesignation __0,out bool __state)
    {
        __state=false;
        var map=cached;
        if(map==null || !ReferenceEquals(map,Dict(__instance)) || !Owned() || stamp!=Version(map))return;
        if(!map.TryGetValue(__0.OriginTileCoord,out var d) || !ReferenceEquals(d,__0))return;
        if(d.IsMiningNotFulfilled)Update(map,d,false);
        __state=true;
    }
    private static void Removed(TerrainMiningManager __instance,bool __state)
    {
        var map=cached;
        if(!__state || map==null || !ReferenceEquals(map,Dict(__instance)))return;
        if(Version(map)!=unchecked(stamp+1)){Expire();return;}
        stamp=Version(map);++updates;
    }
    private static bool Validate(Entries map)
    {
        ++checks;
        int i=0;
        foreach(var d in map.Values)
        {
            if(!d.IsMiningNotFulfilled)continue;
            if(i>=Ready.Count || !ReferenceEquals(d,Ready[i++]))return false;
        }
        return i==Ready.Count;
    }
    internal static IEnumerable<TerrainDesignation> Source(ITerrainMiningManager manager)
    {
        if(mode==0 || errors!=0 || !(manager is TerrainMiningManager real) || real.GetType()!=Mining)
            return manager.MiningDesignations;
        int thread=Thread.CurrentThread.ManagedThreadId;
        var map=Dict(real);
        int version=Version(map),current=Volatile.Read(ref epoch);
        if(thread!=owner || !ReferenceEquals(cached,map) || stamp!=version || current!=observed)
        {
            cached=null;Ready.Clear();owner=thread;observed=current;
            foreach(var d in map.Values)if(d.IsMiningNotFulfilled)Ready.Add(d);
            if(Version(map)!=version || current!=Volatile.Read(ref epoch))return map.Values;
            cached=map;stamp=version;++builds;
        }
        ++queries;
        if((++seen&255)==0 && !Validate(map))
        {
            ++errors;cached=null;return map.Values;
        }
        scanned+=Ready.Count;skipped+=map.Count-Ready.Count;
        return Ready;
    }
}
