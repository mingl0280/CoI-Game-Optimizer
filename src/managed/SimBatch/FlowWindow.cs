using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using UnityEngine;
using CameraFrame=Mafi.Unity.Camera.SimCameraState.Snapshot;

namespace CoISimProfiler;

// b640 publishes immutable camera records until the sync barrier. Reuse
// only the two pure culling predicates at the head of each indicator
// test. Every dirty bit, colour, PrepUpdate, snapshot and index add still
// runs in its original order and at the original render frequency.
internal static class FlowWindow
{
    private struct Cell
    {
        internal Bounds Box;
        internal uint Version;
        internal bool Visible;
    }
    private static readonly AccessTools.FieldRef<CameraFrame,bool> valid=
        AccessTools.FieldRefAccess<CameraFrame,bool>("m_hasPlanes");
    private static readonly AccessTools.FieldRef<CameraFrame,Plane[]> planes=
        AccessTools.FieldRefAccess<CameraFrame,Plane[]>("m_planes");
    private static int mode,cap,lease,frames,changes,rows,hits,shown,misses;
    private static long colors,flow;
    private static uint version;
    private static float cutoff,margin;
    private static Vector3 eye;
    private static bool active;
    private static Plane[] walls=Array.Empty<Plane>();
    private static Cell[] cells=Array.Empty<Cell>();

    internal static void Begin()
    {
        frames=changes=rows=hits=shown=misses=0;
        colors=flow=0;
    }
    internal static void Reset()
    {
        mode=cap=lease=0;version=0;
        cells=Array.Empty<Cell>();walls=Array.Empty<Plane>();
        Begin();
    }
    internal static void Select(bool on){ mode=on?cap:0;Begin(); }
    internal static string Report()
    {
        double ms=1000d/Stopwatch.Frequency;
        return FormattableString.Invariant($"flw_cap={cap} flw_mode={mode} flw_calls={frames} flw_changes={changes} flw_rows={rows} flw_hits={hits} flw_shown={shown} flw_fallback={misses} flw_color_ms={colors*ms:F4} flw_flow_ms={flow*ms:F4}");
    }

    // Unity's == allows approximate distances. It cannot be used near a
    // culling plane. Compare all bits, including negative zero and NaNs.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool Same(float a,float b)=>*(uint*)&a==*(uint*)&b;
    private static bool Same(Vector3 a,Vector3 b)=>Same(a.x,b.x) && Same(a.y,b.y) && Same(a.z,b.z);
    private static bool Match(Plane[] a)
    {
        if(a.Length!=walls.Length)return false;
        for(int i=0;i<a.Length;i++)
            if(!Same(a[i].normal,walls[i].normal) || !Same(a[i].distance,walls[i].distance))return false;
        return true;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool Match(in Bounds a,in Bounds b)
    {
        fixed(Bounds* x=&a,y=&b)
        {
            var l=(ulong*)x;var r=(ulong*)y;
            return l[0]==r[0] && l[1]==r[1] && l[2]==r[2];
        }
    }
    private static long Now()
    {
        return 0;
    }
    private static Cell[]? Open(CameraFrame c,float radius,int count,ref long stamp)
    {
        long current=Now();colors+=current-stamp;stamp=current;
        if(mode==0)return null;
        if(count<=0 || count>1048576 || Interlocked.CompareExchange(ref lease,1,0)!=0)
        {++misses;return null;}
        var on=valid(c);
        var p=on?planes(c):Array.Empty<Plane>();
        if(p==null || p.Length>32){++misses;Volatile.Write(ref lease,0);return null;}
        if(version==0 || on!=active || !Same(eye,c.CamPos) || !Same(margin,c.CullMarginMeters) ||
           !Same(cutoff,radius) || !Match(p))
        {
            if(unchecked(++version)==0){Array.Clear(cells,0,cells.Length);version=1;}
            active=on;eye=c.CamPos;margin=c.CullMarginMeters;cutoff=radius;
            if(p.Length!=walls.Length)walls=new Plane[p.Length];
            Array.Copy(p,walls,p.Length);
            ++changes;
        }
        if(cells.Length<count)cells=new Cell[count+count/8];
        ++frames;
        return cells;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Test(Cell[] cache,int index,CameraFrame c,in Bounds box,float radius)
    {
        ++rows;
        ref var item=ref cache[index];
        if(item.Version==version && Match(in box,in item.Box))++hits;
        else
        {
            bool ok=!(c.SqrDistanceTo(in box)>radius) && c.IsVisible(in box,0f);
            item.Box=box;item.Visible=ok;item.Version=version;
        }
        if(item.Visible)++shown;
        return item.Visible;
    }
    private static void Close(Cell[]? cache,long stamp)
    {
        flow+=Now()-stamp;
        if(cache!=null)Volatile.Write(ref lease,0);
    }
    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> input,ILGenerator generator)
    {
        var c=input.ToList();
        // Only the prefix of the method can be expanded by BeltVisual or
        // ViewJobs. Anchor in the unmodified suffix of the second pass.
        int b=c.Count-309;
        if(b<0 || c[b+111].opcode!=OpCodes.Ldloc_3 || (c[b+115].operand as FieldInfo)?.Name!="m_transportsWithPipeColorsCache" ||
           (c[b+207].operand as MethodInfo)?.Name!="SqrDistanceForPpmWithMargin" || c[b+209].opcode!=OpCodes.Ldc_I4_0 ||
           (c[b+213].operand as FieldInfo)?.Name!="m_transportsWithFlowIndicatorsCache" ||
           (c[b+223].operand as MethodInfo)?.Name!="get_CachedBounds" || (c[b+227].operand as MethodInfo)?.Name!="SqrDistanceTo" ||
           c[b+229].opcode!=OpCodes.Bgt || (c[b+233].operand as MethodInfo)?.Name!="IsVisible" ||
           c[b+234].opcode!=OpCodes.Brfalse ||
           !c[b+298].labels.Contains((Label)c[b+229].operand) || !c[b+298].labels.Contains((Label)c[b+234].operand) ||
           (c[b+274].operand as MethodInfo)?.Name!="PrepUpdate" || c[b+308].opcode!=OpCodes.Ret)
            throw new NotSupportedException("Unexpected transport flow pass");
        var cache=generator.DeclareLocal(typeof(Cell[]));
        var stamp=generator.DeclareLocal(typeof(long));
        var radius=c[b+228].Clone();
        var stock=generator.DefineLabel();var emit=generator.DefineLabel();
        var first=new CodeInstruction(OpCodes.Ldloc,cache).MoveLabelsFrom(c[b+225]);
        c[b+225].labels.Add(stock);
        c[b+235].labels.Add(emit);
        c.InsertRange(b+308,new[]{
            new CodeInstruction(OpCodes.Ldloc,cache).MoveLabelsFrom(c[b+308]),
            new CodeInstruction(OpCodes.Ldloc,stamp),CodeInstruction.Call(typeof(FlowWindow),nameof(Close))});
        c.InsertRange(b+225,new[]{first,new CodeInstruction(OpCodes.Brfalse,stock),
            new CodeInstruction(OpCodes.Ldloc,cache),c[b+214].Clone(),c[b+225].Clone(),c[b+226].Clone(),c[b+228].Clone(),
            CodeInstruction.Call(typeof(FlowWindow),nameof(Test)),c[b+234].Clone(),new CodeInstruction(OpCodes.Br,emit)});
        c.InsertRange(b+209,new[]{
            c[b+205].Clone().MoveLabelsFrom(c[b+209]),radius,c[b+212].Clone(),c[b+213].Clone(),
            new CodeInstruction(OpCodes.Ldlen),new CodeInstruction(OpCodes.Conv_I4),
            new CodeInstruction(OpCodes.Ldloca,stamp),CodeInstruction.Call(typeof(FlowWindow),nameof(Open)),
            new CodeInstruction(OpCodes.Stloc,cache)});
        c.InsertRange(b+111,new[]{CodeInstruction.Call(typeof(FlowWindow),nameof(Now)).MoveLabelsFrom(c[b+111]),
            new CodeInstruction(OpCodes.Stloc,stamp)});
        return c;
    }
    internal static unsafe void Install(Harmony h)
    {
        Reset();
        if(typeof(CameraFrame).Module.ModuleVersionId!=new Guid("d6fd86f8-e18d-414c-b2bb-afece8f0d7b3") ||
           typeof(Bounds).Module.ModuleVersionId!=new Guid("9bb2d74d-69aa-4d4f-ad80-7ca26a510871") ||
           IntPtr.Size!=8 || sizeof(Bounds)!=24)return;
        var type=typeof(CameraFrame).Assembly.GetType("Mafi.Unity.Factory.Transports.InstancedChunkBasedTransportsRenderer",true)!;
        var target=AccessTools.DeclaredMethod(type,"prepareTransportUpdates");
        var hooks=Harmony.GetPatchInfo(target);
        if(target?.GetMethodBody()?.GetILAsByteArray()?.Length!=922 || (hooks!=null &&
           (hooks.Prefixes.Count+hooks.Postfixes.Count+hooks.Finalizers.Count!=0 ||
            hooks.Transpilers.Any(p=>p.PatchMethod.Module!=typeof(FlowWindow).Module ||
                                     p.PatchMethod.DeclaringType?.FullName!="CoISimProfiler.BeltVisual" &&
                                     p.PatchMethod.DeclaringType?.FullName!="CoISimProfiler.WorldView+ViewJobs"))))return;
        static bool Clean(Type t,params string[] names)=>AccessTools.GetDeclaredMethods(t)
            .Where(m=>names.Contains(m.Name)).All(m=>!(Harmony.GetPatchInfo(m)?.Owners.Count>0));
        if(!Clean(typeof(CameraFrame),
           "SqrDistanceTo",
           "IsVisible","isVisible","get_CamPos","get_CullMarginMeters") ||
           !Clean(typeof(Bounds),"SqrDistance","get_min","get_max","get_center","get_extents") ||
           !Clean(typeof(Plane),"get_normal","get_distance"))return;
        h.Patch(target,transpiler:new HarmonyMethod(typeof(FlowWindow),nameof(Rewrite)){priority=Priority.Last});
        cap=1;
    }
}
