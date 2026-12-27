using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using Mafi.Unity.Entities;
using Mafi.Unity.InstancedRendering.Products;

namespace CoISimProfiler;

internal static partial class WorldView
{
    private sealed class Counter
    {
        internal long Ticks;
        internal int Calls;
        internal readonly string Key;
        internal Counter(Type type)
        {
            var name=type.Name.Split('`')[0];
            if(type.IsGenericType) name+="_"+string.Join("_",type.GetGenericArguments().Select(x=>x.Name));
            Key=new string(name.Select(c=>char.IsLetterOrDigit(c)?c:'_').ToArray());
        }
    }

    private static readonly Dictionary<Type,Counter> Updaters=new Dictionary<Type,Counter>();
    private static readonly Dictionary<Type,Counter> Dynamic=new Dictionary<Type,Counter>();
    private static long mbStart,mbTicks;
    private static int mbCount,skip;
    private static void ClearDetail()
    {
        mbStart=mbTicks=mbCount=skip=0;
        foreach(var counter in Updaters.Values) { counter.Calls=0; counter.Ticks=0; }
        foreach(var counter in Dynamic.Values) { counter.Calls=0; counter.Ticks=0; }
    }

    private static void StartMb()=>mbStart=Stopwatch.GetTimestamp();
    private static void EndMb()=>mbTicks+=Stopwatch.GetTimestamp()-mbStart;
    private static Counter GetCounter(Dictionary<Type,Counter> group,Type type)
    {
        if(!group.TryGetValue(type,out var counter)) group.Add(type,counter=new Counter(type));
        return counter;
    }

    // One sample in 17 across the flattened stream. Keep assertions and
    // delegate invocation order. Never add these ticks to the full loop.
    private static void Single(IEntityMbWithSimUpdateEnd mb)
    {
        ++mbCount;
        if(++skip<17) { mb.SimUpdateEnd(); return; }
        skip=0;
        var c=GetCounter(Dynamic,mb.GetType());
        ++c.Calls;
        long t=Stopwatch.GetTimestamp();
        mb.SimUpdateEnd();
        c.Ticks+=Stopwatch.GetTimestamp()-t;
    }

    private static void Group(IEntityMbUpdater updater)
    {
        var c=GetCounter(Updaters,updater.GetType());
        ++c.Calls;
        long t=Stopwatch.GetTimestamp();
        updater.SimEndUpdate();
        c.Ticks+=Stopwatch.GetTimestamp()-t;
    }

    private static string DetailReport(double ms)
    {
        var s=new StringBuilder(FormattableString.Invariant($" wv_mb_calls={mbCount} wv_mb_ms={mbTicks*ms:F4}"));
        void Append(string name,Dictionary<Type,Counter> group)
        {
            foreach(var c in group.Values)
                s.Append(FormattableString.Invariant($" wv_{name}_{c.Key}_n={c.Calls} wv_{name}_{c.Key}_ms={c.Ticks*ms:F4}"));
        }
        Append("part",Dynamic);
        Append("full",Updaters);
        return s.ToString();
    }

    private static IEnumerable<CodeInstruction> MeasureMb(IEnumerable<CodeInstruction> instructions)
    {
        var list=instructions.ToList();
        var type=typeof(WorldView);
        if(list.Count!=32 || (list[14].operand as MethodInfo)?.Name!="SimUpdateEnd" ||
           (list[27].operand as MethodInfo)?.Name!="SimEndUpdate" ||
           (list[19].operand as FieldInfo)?.Name!="m_updaters")
            throw new NotSupportedException("Changed MB renderer dispatch");
        list[14]=CodeInstruction.Call(type,nameof(Single)).MoveLabelsFrom(list[14]);
        list[27]=CodeInstruction.Call(type,nameof(Group)).MoveLabelsFrom(list[27]);
        list.Insert(18,CodeInstruction.Call(type,nameof(EndMb)).MoveLabelsFrom(list[18]));
        list.Insert(0,CodeInstruction.Call(type,nameof(StartMb)));
        return list;
    }
    private static void InstallDetail(Harmony h)
    {
        var type=typeof(ProductsRenderer).Assembly.GetType("Mafi.Unity.Entities.MbBasedEntitiesRenderer",true)!;
        var method=AccessTools.DeclaredMethod(type,"updateSimEnd");
        if(Harmony.GetPatchInfo(method)?.Owners.Count>0) return;
        h.Patch(method,transpiler:new HarmonyMethod(typeof(WorldView),nameof(MeasureMb)));
    }
}
