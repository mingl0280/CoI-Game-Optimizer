using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Designation;
using Area=Mafi.Core.Terrain.Designation.TerrainDesignation;
using Manager=Mafi.Core.Terrain.Designation.TerrainDesignationsManager;
using Tile=Mafi.Tile2iAndIndex;
using PredicateFn=System.Func<Mafi.Core.Terrain.Designation.ITerrainDesignationsManager,Mafi.Tile2iAndIndex,Mafi.HeightTilesF,bool,bool>;

namespace CoISimProfiler;
internal static partial class RockAreas
{
    // For standard mining and dumping the height comparison can completely
    // decide a vertex. Other delegates, occupancy and props still run inside
    // the original update. Never cross a MineFrontier or completion event.
    internal static class Claims
    {
        private const uint Full=0x01ffffff;
        private static readonly AccessTools.FieldRef<Area,uint> mining=AccessTools.FieldRefAccess<Area,uint>("m_tilesFulfilledMiningBitmap");
        private static readonly AccessTools.FieldRef<Area,uint> dumping=AccessTools.FieldRefAccess<Area,uint>("m_tilesFulfilledDumpingBitmap");
        private static readonly AccessTools.FieldRef<Area,uint> fulfilled=AccessTools.FieldRefAccess<Area,uint>("m_tilesFulfilledBitmap");
        private static readonly AccessTools.FieldRef<Area,uint> ocean=AccessTools.FieldRefAccess<Area,uint>("m_isOceanBitmap");
        private static readonly AccessTools.FieldRef<Manager,TerrainManager> terrain=AccessTools.FieldRefAccess<Manager,TerrainManager>("<TerrainManager>k__BackingField");
        private static readonly AccessTools.FieldRef<TerrainManager,TerrainManager.TerrainData> world=AccessTools.FieldRefAccess<TerrainManager,TerrainManager.TerrainData>("m_data");
        private static Func<Area,object> manager=null!;
        private static PredicateFn mine=null!,dump=null!;
        private static PredicateFn? matchedMine,matchedDump;
        private static bool supported;
        internal static bool Enabled;
        private static int hits,writes,transitions,props,occupancy,foreign;
        internal static void Reset()
        {
            Enabled=supported=false;
            matchedMine=matchedDump=null;
            Begin();
        }
        internal static void Begin()=>hits=writes=transitions=props=occupancy=foreign=0;
        internal static void Select(bool on) { Enabled=supported && on; Begin(); }
        internal static string Report()=>$"rc_cap={(supported?1:0)} rc_mode={(Enabled?1:0)} rc_hits={hits} rc_writes={writes} rc_evt={transitions} rc_props={props} rc_occ={occupancy} rc_other={foreign}";
        internal static void Install()
        {
            Reset();
            var module=typeof(Area).Module;
            if(module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b")) return;
            bool Stock(Type t,params string[] names)=>AccessTools.GetDeclaredMethods(t).Where(m=>names.Contains(m.Name))
                .All(m=>(Harmony.GetPatchInfo(m)?.Owners.Count??0)==0);
            var a=(MethodInfo)module.ResolveMethod(0x06009caa)!;
            var b=(MethodInfo)module.ResolveMethod(0x06009cab)!;
            if(a.Name!="isMiningFulfilled" || b.Name!="isDumpingFulfilled" ||
               !Stock(a.DeclaringType!,a.Name,b.Name) ||
               !Stock(typeof(Area),"getMask","setMiningFulfilledAt","setDumpingFulfilledAt","setFulfilledAt","setIsOceanAt","get_Manager") ||
               !Stock(typeof(TerrainManager),"GetHeight","IsOcean") ||
               !Stock(typeof(Manager),"get_TerrainManager")) return;
            var patches=Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(Area),"updateBitmaps"));
            if(patches!=null && (patches.Prefixes.Count+patches.Postfixes.Count+patches.Finalizers.Count!=0 ||
                patches.Transpilers.Any(p=>p.PatchMethod.DeclaringType?.FullName!="CoISimProfiler.MineFrontier"))) return;
            mine=(PredicateFn)a.CreateDelegate(typeof(PredicateFn));
            dump=(PredicateFn)b.CreateDelegate(typeof(PredicateFn));
            var f=AccessTools.Field(typeof(Area),"<Manager>k__BackingField");
            var dm=new DynamicMethod("CSL_AreaOwner",typeof(object),new[]{typeof(Area)},typeof(Claims),true);
            var il=dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldflda,f); il.Emit(OpCodes.Ldfld,AccessTools.Field(f.FieldType,"Value")); il.Emit(OpCodes.Ret);
            manager=(Func<Area,object>)dm.CreateDelegate(typeof(Func<Area,object>));
            supported=true;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Same(PredicateFn current,ref PredicateFn? cached,PredicateFn expected)
        {
            if(ReferenceEquals(current,cached)) return true;
            if(!current.Equals(expected)) return false;
            cached=current;
            return true;
        }
        internal static bool Apply(Manager m,Area d,Tile t,HeightTilesF target,int dx,int dy)
        {
            var p=d.Prototype;
            var a=p.IsFulfilledMiningFn.ValueOrNull;
            var b=p.IsFulfilledDumpingFn.ValueOrNull;
            if((a==null && b==null) || a!=null && !Same(a,ref matchedMine,mine) ||
               b!=null && !Same(b,ref matchedDump,dump) || !ReferenceEquals(m,manager(d)) || m.GetType()!=typeof(Manager))
            { ++foreign; return false; }
            ref var data=ref world(terrain(m));
            int index=t.IndexRaw;
            if((uint)index>=(uint)data.Heights.Length || (uint)index>=(uint)data.Flags.Length) return false;
            int h=data.Heights[index].Value.RawValue,y=target.Value.RawValue;
            if(a!=null && h<=y && dx!=4 && dy!=4) { ++props; return false; }
            if(b!=null && h<y) { ++occupancy; return false; }
            uint bit=1u<<(dx+5*dy);
            bool complete=a==null || h<=y;
            ref uint first=ref mining(d);
            ref uint last=ref fulfilled(d);
            uint next=complete?first|bit:first&~bit;
            uint done=complete?last|bit:last&~bit;
            if((first==Full)!=(next==Full) || (last==Full)!=(done==Full))
            { ++transitions; return false; }
            ref uint water=ref ocean(d);
            ref uint placed=ref dumping(d);
            uint sea=(data.Flags[index]&4)!=0?water|bit:water&~bit;
            if(next!=first || done!=last || sea!=water || (placed&bit)==0)
            {
                first=next; placed|=bit; last=done; water=sea;
                ++writes;
            }
            ++hits;
            return true;
        }
    }
}
