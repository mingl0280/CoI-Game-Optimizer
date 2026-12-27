using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Roads;
using Mafi.Core.Vehicles;
using All=Mafi.Collections.IReadOnlySet<Mafi.Core.Entities.Dynamic.Vehicle>;

namespace CoISimProfiler;

// Keep the game's live occupancy cache and lazy first-observer timestamp.
// Refill the existing per-road lists at that point, preserving roster
// order. Recycle storage only for keys that actually leave or enter the
// map. All later observers, including removal checks, use the stock cache.
internal static class FleetTraffic
{
    private static readonly Type Self=typeof(FleetTraffic),Host=typeof(RoadsManager);
    private static int active,refresh,ships,stayed,created,returned;
    private static Action? clear;
    internal static string Report()=>$"traf_mode={active} traf_refresh={refresh} traf_cars={ships} traf_same={stayed} "+
        $"traf_new={created} traf_return={returned} "+FleetRoadIndex.Report();
    internal static void Reset()
    {
        clear?.Invoke();clear=null;
        active=refresh=ships=stayed=created=returned=0;
        FleetRoadIndex.Reset();
    }
    internal static void Install(Harmony h,int mode=2)
    {
        if(mode!=1 && mode!=2)throw new ArgumentOutOfRangeException(nameof(mode));
        Reset();
        var method=AccessTools.DeclaredMethod(Host,"rebuildVehicleLocationCacheIfNeeded");
        var datum=Host.GetNestedType("CachedVehicle",BindingFlags.NonPublic)!;
        if(!datum.IsValueType || AccessTools.Constructor(datum,new[]{typeof(DrivingEntity)})==null ||
           AccessTools.DeclaredField(Host,"m_vehiclesPerEntity")==null || AccessTools.DeclaredField(Host,"s_drivingEntityListPool")==null)
            throw new NotSupportedException("Unknown b640 traffic layout");
        FleetRoadIndex.Install(h);FleetRoadIndex.Select(1);
        active=mode;
        if(mode==1)return;
        clear=(Action)AccessTools.DeclaredMethod(Self,nameof(Release)).MakeGenericMethod(datum).CreateDelegate(typeof(Action));
        h.Patch(method,transpiler:new HarmonyMethod(Self,nameof(Rewrite)){priority=Priority.Last});
    }
    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        if(!c.Any(i=>i.Calls(AccessTools.DeclaredMethod(typeof(FleetRoadIndex),nameof(FleetRoadIndex.Candidates)))))return c;
        if(c.Count!=85 || c[7].opcode!=OpCodes.Ret || c[8].opcode!=OpCodes.Ldarg_0 ||
           !c[8].labels.Contains((Label)c[6].operand) || c[79].opcode!=OpCodes.Ldarg_0 ||
           (c[9].operand as FieldInfo)?.Name!="m_vehiclesPerEntity" ||
           (c[17].operand as FieldInfo)?.Name!="s_drivingEntityListPool" ||
           (c[32].operand as FieldInfo)?.Name!="m_vehiclesManager" ||
           (c[34].operand as MethodInfo)?.Name!="get_AllVehicles" ||
           !(c[68].operand is ConstructorInfo ctor) || ctor.DeclaringType!=Host.GetNestedType("CachedVehicle",BindingFlags.NonPublic))
            throw new NotSupportedException("Unknown b640 traffic loop");
        var block=new List<CodeInstruction>{new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[8]),
            new CodeInstruction(OpCodes.Ldfld,c[9].operand),new CodeInstruction(OpCodes.Ldsfld,c[17].operand),
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldfld,c[32].operand),
            new CodeInstruction(OpCodes.Callvirt,c[33].operand),new CodeInstruction(OpCodes.Callvirt,c[34].operand),
            new CodeInstruction(OpCodes.Call,AccessTools.DeclaredMethod(Self,nameof(Fill)).MakeGenericMethod(ctor.DeclaringType!))};
        c.RemoveRange(8,71);
        c.InsertRange(8,block);
        return c;
    }
    private static class Roads<T> where T:struct
    {
        internal struct Last
        {
            internal EntityId Key;
            internal Lyst<T> List;
        }
        internal static Dict<EntityId,Lyst<T>>? Table;
        internal static Last[] Previous=Array.Empty<Last>();
        internal static int Valid,Version;
        internal static readonly AccessTools.FieldRef<Dict<EntityId,Lyst<T>>,int> Stamp=
            AccessTools.FieldRefAccess<Dict<EntityId,Lyst<T>>,int>("m_version");
        internal static readonly List<EntityId> Free=new List<EntityId>();
        internal static readonly Func<DrivingEntity,T> Create=Build();
        private static Func<DrivingEntity,T> Build()
        {
            var body=new DynamicMethod("CSL_OriginalVehicleLocation",typeof(T),new[]{typeof(DrivingEntity)},Self,true);
            var il=body.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Newobj,AccessTools.Constructor(typeof(T),new[]{typeof(DrivingEntity)}));
            il.Emit(OpCodes.Ret);
            return (Func<DrivingEntity,T>)body.CreateDelegate(typeof(Func<DrivingEntity,T>));
        }
    }
    private static void Release<T>() where T:struct
    {
        Roads<T>.Table=null;Roads<T>.Previous=Array.Empty<Roads<T>.Last>();Roads<T>.Valid=0;Roads<T>.Free.Clear();
    }
    private static void Fill<T>(Dict<EntityId,Lyst<T>> table,ObjectPool<Lyst<T>> pool,All all) where T:struct
    {
        int valid=ReferenceEquals(table,Roads<T>.Table) && Roads<T>.Version==Roads<T>.Stamp(table)?Roads<T>.Valid:0;
        Roads<T>.Valid=0;
        Roads<T>.Table=table;
        var rows=Roads<T>.Previous;
        if(rows.Length<all.Count)rows=Roads<T>.Previous=new Roads<T>.Last[all.Count+32];
        if(rows.Length!=0 && rows[0].List==null)valid=0;
        foreach(var list in table.Values)list.Clear();
        int used=0,n=0;
        using(var source=FleetRoadIndex.Candidates(all))
        while(source.MoveNext())
        {
            var v=source.Current;
            var road=v.CurrentRoadEntity;
            if(!road.HasValue)continue;
            var id=road.Value.Id;
            ref var row=ref rows[n];
            Lyst<T> list;
            if(n<valid && row.Key==id){list=row.List;++stayed;}
            else
            {
                if(!table.TryGetValue(id,out list))
                {
                    list=pool.GetInstance();table[id]=list;++created;
                }
                row.Key=id;row.List=list;
            }
            if(list.Count==0)++used;
            list.Add(Roads<T>.Create(v));
            ++n;
        }
        if(used!=table.Count)
        {
            var free=Roads<T>.Free;
            free.Clear();
            foreach(var item in table)if(item.Value.Count==0)free.Add(item.Key);
            foreach(var id in free)
            {
                if(!table.TryRemove(id,out var list))throw new InvalidOperationException("Lost traffic cache key");
                pool.ReturnInstance(list);++returned;
            }
        }
        if(valid>n)Array.Clear(rows,n,valid-n);
        Roads<T>.Version=Roads<T>.Stamp(table);
        Roads<T>.Valid=n;
        ++refresh;ships+=n;
    }
}
