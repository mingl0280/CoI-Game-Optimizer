using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Prototypes;
using Mafi.Core.Vehicles;
using Registry=Mafi.Core.Vehicles.VehicleBuffersRegistry;
using Groups=Mafi.Collections.Set<Mafi.Core.Vehicles.VehicleGroupProto>;

namespace CoISimProfiler;

// b640. The random priority draw and every job, construction, capacity,
// assignment and recovery decision stay native. A truck rejected by both
// zone masks need not be copied. Consecutive trucks of the same group can
// reuse the exact membership test until the allowed-group set is edited.
internal static class MatchBands
{
    private static readonly Type record=AccessTools.Inner(typeof(Registry),"TruckData");
    private static readonly Type trucks=typeof(Lyst<>).MakeGenericType(record);
    private static readonly AccessTools.FieldRef<Groups,IEqualityComparer<VehicleGroupProto>> comparer=
        AccessTools.FieldRefAccess<Groups,IEqualityComparer<VehicleGroupProto>>("m_comparer");
    private struct Cell
    {
        internal Groups? Owner;
        internal VehicleGroupProto? Key;
        internal int Version;
        internal bool Member;
    }
    private static readonly Cell[] cells=new Cell[4];
    private static int available,mode,thread,attempts,rows,scans,checkedSets,hit,refused,passes,atd;
    private static long all,inner;
    internal static void BeginWindow()
    {
        thread=Environment.CurrentManagedThreadId;
        attempts=rows=scans=checkedSets=hit=refused=passes=0;
        all=inner=0;
    }
    internal static void Select(int requested)
    {
        if((uint)requested>3) throw new ArgumentOutOfRangeException(nameof(requested));
        mode=requested&available;
        Array.Clear(cells,0,cells.Length);
        BeginWindow();
    }
    internal static void Reset(){ available=atd=0; Select(0); }
    internal static string Report()=>FormattableString.Invariant(
        $"mbd_cap={available} mbd_mode={mode} mbd_atd={atd} mbd_calls={attempts} mbd_pairs={scans} mbd_rows={rows} mbd_zone={passes} mbd_group={checkedSets} mbd_hit={hit} mbd_guard={refused} mbd_pair_ms={all*1000.0/Stopwatch.Frequency:F4} mbd_scan_ms={inner*1000.0/Stopwatch.Frequency:F4}");

    private static void Start(out long __state)
    {
        ++attempts;
        __state=Stopwatch.GetTimestamp();
    }
    private static void Stop(long __state)=>all+=Stopwatch.GetTimestamp()-__state;
    private static long Begin(int size)
    {
        ++scans;
        rows+=size;
        return Stopwatch.GetTimestamp();
    }
    private static void End(long t)=>inner+=Stopwatch.GetTimestamp()-t;
    private static bool Contains(Groups set,VehicleGroupProto group,int version,int side)
    {
        if((mode&2)==0 || thread!=Environment.CurrentManagedThreadId || group is null)
            return set.Contains(group!);
        ++checkedSets;
        ref var last=ref cells[side];
        if(ReferenceEquals(last.Owner,set) && last.Version==version && ReferenceEquals(last.Key,group))
        { ++hit; return last.Member; }
        ref var next=ref cells[side+1];
        if(ReferenceEquals(next.Owner,set) && next.Version==version && ReferenceEquals(next.Key,group))
        { ++hit; return next.Member; }
        bool result=set.Contains(group);
        if(group.GetType()!=typeof(VehicleGroupProto) || set.GetType()!=typeof(Groups) ||
           set.Count>16 || !ReferenceEquals(comparer(set),EqualityComparer<VehicleGroupProto>.Default))
        { ++refused; return result; }
        // Proto.Equals logs if two different references share an id.
        // Keep the real test every time for that malformed case and for
        // any member whose equality may be supplied by another type.
        bool exact=false;
        foreach(var member in set)
        {
            if(member is null || member.GetType()!=typeof(VehicleGroupProto)) { ++refused; return result; }
            if(ReferenceEquals(member,group)) exact=true;
        }
        if(exact!=result) { ++refused; return result; }
        next=last;
        last=new Cell{Owner=set,Version=version,Key=group,Member=result};
        return result;
    }

    private static IEnumerable<CodeInstruction> UseSet(IEnumerable<CodeInstruction> instructions,
        ILGenerator generator,MethodBase __originalMethod)
    {
        var c=instructions.ToList();
        if(c.Count!=48 || (c[42].operand as FieldInfo)?.Name!="m_allowedTrucksCache" ||
           (c[45].operand as FieldInfo)?.Name!="VehicleGroup" || (c[46].operand as MethodInfo)?.Name!="Contains")
            throw new NotSupportedException("Allowed truck groups");
        int side=__originalMethod.DeclaringType==typeof(RegisteredInputBuffer)?0:2;
        c[46]=CodeInstruction.Call(typeof(MatchBands),nameof(Contains));
        c.InsertRange(46,new[]{c[41].Clone(),c[42].Clone(),CodeInstruction.LoadField(typeof(Groups),"m_version"),
            new CodeInstruction(OpCodes.Ldc_I4,side)});
        return c;
    }

    private static IEnumerable<CodeInstruction> Scan(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=1116 || c[360].opcode!=OpCodes.Ldarg_2 || c[364].opcode!=OpCodes.Ldloca_S ||
           (c[365].operand as MethodInfo)?.Name!="get_Current" || (c[368].operand as FieldInfo)?.Name!="ZoneMask" ||
           (c[371].operand as FieldInfo)?.Name!="ZoneMask" || (c[376].operand as FieldInfo)?.Name!="ZoneMask" ||
           (c[649].operand as MethodInfo)?.Name!="MoveNext" || c[650].opcode!=OpCodes.Brtrue ||
           c[651].labels.Count!=0 || c[364].labels.Count==0 || c[364].blocks.Count!=0)
            throw new NotSupportedException("Pair dispatch");
        var iter=((MethodInfo)c[365].operand).DeclaringType!;
        var time=generator.DeclareLocal(typeof(long));
        var item=generator.DeclareLocal(record.MakeByRefType());
        var gate=CodeInstruction.LoadField(typeof(MatchBands),nameof(mode)).MoveLabelsFrom(c[364]);
        var stock=generator.DefineLabel();
        var next=generator.DefineLabel();
        var body=generator.DefineLabel();
        c[364].labels.Add(stock);
        c[648].labels.Add(next);
        c[380].labels.Add(body);
        c.InsertRange(651,new[]{new CodeInstruction(OpCodes.Ldloc,time),
            CodeInstruction.Call(typeof(MatchBands),nameof(End))});
        c.InsertRange(364,new[]{
            gate,new CodeInstruction(OpCodes.Ldc_I4_1),new CodeInstruction(OpCodes.And),new CodeInstruction(OpCodes.Brfalse,stock),
            c[360].Clone(),CodeInstruction.LoadField(trucks,"m_items"),
            c[364].Clone(),CodeInstruction.LoadField(iter,"m_index"),new CodeInstruction(OpCodes.Ldelema,record),
            new CodeInstruction(OpCodes.Stloc,item),new CodeInstruction(OpCodes.Ldloc,item),c[368].Clone(),c[369].Clone(),
            c[370].Clone(),c[371].Clone(),c[375].Clone(),c[376].Clone(),new CodeInstruction(OpCodes.Or),
            c[372].Clone(),new CodeInstruction(OpCodes.And),new CodeInstruction(OpCodes.Brfalse,next),
            new CodeInstruction(OpCodes.Ldloc,item),new CodeInstruction(OpCodes.Ldobj,record),c[366].Clone(),
            CodeInstruction.LoadField(typeof(MatchBands),nameof(passes)),new CodeInstruction(OpCodes.Ldc_I4_1),
            new CodeInstruction(OpCodes.Add),new CodeInstruction(OpCodes.Stsfld,AccessTools.Field(typeof(MatchBands),nameof(passes))),
            new CodeInstruction(OpCodes.Br,body)});
        c.InsertRange(360,new[]{c[360].Clone().MoveLabelsFrom(c[360]),CodeInstruction.LoadField(trucks,"m_size"),
            CodeInstruction.Call(typeof(MatchBands),nameof(Begin)),new CodeInstruction(OpCodes.Stloc,time)});
        return c;
    }
    // ATD 0.15.6 rewrites precisely four endpoint comparisons. The
    // zone gate precedes these reads and preserves every later call.
    // Its input-buffer postfix must see the result even on a cache hit.
    private static bool Compatible(MethodInfo method,int side)
    {
        if(method==null) return false;
        var p=Harmony.GetPatchInfo(method);
        if(p==null || p.Owners.Count==0) return true;
        if(p.Prefixes.Count+p.InnerPrefixes.Count+p.InnerPostfixes.Count+p.Finalizers.Count!=0 ||
            p.Postfixes.Count+p.Transpilers.Count!=1) return false;
        MethodInfo m;
        if(side==1 && p.Transpilers.Count==1) m=p.Transpilers[0].PatchMethod;
        else if(side==2 && method.DeclaringType==typeof(RegisteredInputBuffer) && p.Postfixes.Count==1)
            m=p.Postfixes[0].PatchMethod;
        else return false;
        if(!AtdBuild.Known(m.Module.ModuleVersionId) ||
           m.MetadataToken!=(side==1?AtdBuild.SorterToken(m.Module.ModuleVersionId):AtdBuild.InputToken(m.Module.ModuleVersionId)) ||
           m.Name!=(side==1?"CompareOreSorterMatchingEntity":"InputIsTruckAllowedPostfix") ||
           m.GetMethodBody()?.GetILAsByteArray()?.Length!=(side==1?342:14)) return false;
        atd|=side;
        return true;
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Registry).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        bool Clean(MethodInfo method)=>method!=null && !(Harmony.GetPatchInfo(method)?.Owners.Count>0);
        var scan=AccessTools.DeclaredMethod(typeof(Registry),"tryBalanceBuffers");
        var iter=AccessTools.DeclaredMethod(trucks,"GetEnumerator").ReturnType;
        if(Compatible(scan,1) && Clean(AccessTools.DeclaredMethod(trucks,"get_Item",new[]{typeof(int)})) &&
           Clean(AccessTools.DeclaredMethod(iter,"get_Current")) && scan.GetMethodBody()?.GetILAsByteArray()?.Length==3656)
        {
            h.Patch(scan,new HarmonyMethod(typeof(MatchBands),nameof(Start)),
                new HarmonyMethod(typeof(MatchBands),nameof(Stop)),new HarmonyMethod(typeof(MatchBands),nameof(Scan)){priority=Priority.Low});
            available|=1;
        }
        var methods=new[]{typeof(RegisteredInputBuffer),typeof(RegisteredOutputBuffer)}
            .Select(t=>AccessTools.DeclaredMethod(t,"IsTruckAllowed")).ToArray();
        if(methods.All(m=>Compatible(m,2) && m.GetMethodBody()?.GetILAsByteArray()?.Length==153) &&
           AccessTools.GetDeclaredMethods(typeof(Groups)).All(Clean) &&
           AccessTools.GetDeclaredMethods(typeof(Proto)).Where(m=>m.Name=="GetHashCode" || m.Name=="Equals" ||
               m.Name=="get_Id").All(Clean))
        {
            foreach(var m in methods)
                h.Patch(m,transpiler:new HarmonyMethod(typeof(MatchBands),nameof(UseSet)));
            available|=2;
        }
    }
}
