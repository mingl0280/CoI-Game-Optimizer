using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core.Roads;
using Node=Mafi.Core.PathFinding.VehiclePfNode;
using Edges=Mafi.Collections.ReadonlyCollections.ReadOnlyArraySlice<Mafi.Core.PathFinding.VehiclePfNode.Edge>;
using Tile=Mafi.Tile2iAndIndex;

namespace CoISimProfiler;

// b640. Two independent hot loops. Install after the diagnostic GraphWave
// and MaterialWave probes, without ServiceGrid's old 24-bit sort patch.
internal static class ServiceSpan
{
    internal const int Radix=1, Graph=2;
    private static readonly Type finder=typeof(Node).Assembly.GetType("Mafi.Core.PathFinding.VehiclePathFinder",true)!;
    private static readonly Type recovery=typeof(Node).Assembly.GetType("Mafi.Core.Terrain.Physics.TerrainDisruptionSimulator",true)!;
    private static readonly Type frontier=AccessTools.Inner(finder,"AStarHeap");
    private static Action<object,Node,Fix32> insert=null!;
    private static Action<object,Node,Node,Fix32> meet=null!;
    private static Func<Tile2i,Node,Tile2i,int,Fix32> estimate=null!;
    private static int available,mode;
    private static int sorts,ordered,big,visits,edges,added,updated,found,stock;
    private static long elapsed;
    [ThreadStatic] private static Buffer? tmp;

    internal static void Select(int flags)
    {
        if((flags&~3)!=0) throw new ArgumentOutOfRangeException(nameof(flags));
        mode=flags&available;
        BeginWindow();
    }
    internal static void BeginWindow()
    {
        sorts=ordered=big=visits=edges=added=updated=found=stock=0;
        elapsed=0;
    }
    internal static void Reset()
    {
        mode=available=0;
        tmp=null;
        BeginWindow();
    }
    internal static string Report()=>FormattableString.Invariant(
        $"ss_cap={available} ss_mode={mode} ss_sorts={sorts} ss_radix={ordered} ss_high={big} ss_sort_ms={elapsed*1000.0/Stopwatch.Frequency:F4} ss_nodes={visits} ss_edges={edges} ss_added={added} ss_updated={updated} ss_found={found} ss_stock={stock}");

    private sealed class Buffer
    {
        // 1024 items per update. Most real indices require a 25th bit.
        internal readonly Tile[] A=new Tile[1024],B=new Tile[1024];
        internal readonly int[] Starts=new int[256+256+512+128];
    }
    private static void Prefix(int[] offsets,int from,int to)
    {
        int total=0;
        for(int i=from;i<to;i++) { int n=offsets[i]; offsets[i]=total; total+=n; }
    }
    private static bool TrySort(Tile[] array,int first,int count)
    {
        if(count<80 || count>1024) return false;
        if(LayerCycle.Order(array,first,count,ref big)) return true;
        var scratch=tmp??=new Buffer();
        var bins=scratch.Starts; var a=scratch.A; var b=scratch.B;
        Array.Clear(bins,0,bins.Length);
        int mask=0;
        for(int i=first,end=first+count;i<end;i++)
        {
            int key=array[i].IndexRaw;
            mask|=key;
            bins[key&255]++;
            bins[256+((key>>8)&255)]++;
            bins[512+((key>>16)&511)]++;
            bins[1024+((key>>25)+64)]++;
        }
        Prefix(bins,0,256);
        Prefix(bins,256,512);
        Prefix(bins,512,1024);
        for(int i=first,end=first+count;i<end;i++) a[bins[array[i].IndexRaw&255]++]=array[i];
        for(int i=0;i<count;i++) b[bins[256+((a[i].IndexRaw>>8)&255)]++]=a[i];
        for(int i=0;i<count;i++) a[bins[512+((b[i].IndexRaw>>16)&511)]++]=b[i];
        if((uint)mask>=1u<<24) big++;
        if((uint)mask>=1u<<25)
        {
            Prefix(bins,1024,1152);
            for(int i=0;i<count;i++) b[bins[1024+((a[i].IndexRaw>>25)+64)]++]=a[i];
            a=b;
        }
        // Array.Sort is unstable. Distinguishable tiles sharing a key must
        // run the native sort on the original, untouched source segment.
        for(int i=1;i<count;i++)
            if(a[i-1].IndexRaw==a[i].IndexRaw && (a[i-1].X!=a[i].X || a[i-1].Y!=a[i].Y)) return false;
        Array.Copy(a,0,array,first,count);
        return true;
    }
    internal static void Order(Tile[] array,int first,int count,IComparer<Tile> comparer)
    {
        long start=Stopwatch.GetTimestamp();
        ++sorts;
        if((mode&Radix)!=0 && TrySort(array,first,count)) ++ordered;
        else Array.Sort(array,first,count,comparer);
        elapsed+=Stopwatch.GetTimestamp()-start;
    }
    private static IEnumerable<CodeInstruction> Sort(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        if(c.Count!=113 || c[45].operand is not MethodInfo m || m.Name!="Sort" ||
           m.DeclaringType!=typeof(Array) || (c[44].operand as FieldInfo)?.DeclaringType?.Name!="Tile2iAndIndexByRawIndexComparer")
            throw new NotSupportedException("Unexpected tile update order");
        c[45]=CodeInstruction.Call(typeof(ServiceSpan),nameof(Order)).MoveLabelsFrom(c[45]);
        return c;
    }

    // Convert exactly as estPathCost. Its additional tie breaker is
    // roundHalfUp(truncate(cross * 2^20 / (length*32)) / 2^10).
    // Use the original path for coordinates, overflow or divisors outside
    // the proven range, preserving its saturation and log behavior.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Fix32 Cost(Tile2i a,Node node,Tile2i b,int length)
    {
        var c=node.Area.CenterCoord;
        if((uint)(a.X|a.Y|b.X|b.Y|c.X|c.Y)<=65535 && (uint)length<(1u<<26))
        {
            int x=b.X-c.X,y=b.Y-c.Y;
            int manhattan=(Math.Abs(x)+Math.Abs(y))<<10;
            if(length==0) return Fix32.FromRaw(manhattan);
            long cross=Math.Abs((long)x*(b.Y-a.Y)-(long)y*(b.X-a.X));
            long extra=((cross<<6)+length)/(length<<1);
            if(extra<=int.MaxValue) return Fix32.FromRaw(unchecked(manhattan+(int)extra));
        }
        ++stock;
        return estimate(a,node,b,length);
    }

    // Process only the edge slice returned by the game's lazy graph.
    // Heap tie handling, shortcut paths, chunk rebuild budget and the
    // stopping test all remain in the original search. Same-frontier
    // improvements update the parent but do not reinsert a visited node.
    internal static void Expand(object search,Node from,Edges slice,object open,Tile2i start,Tile2i end,int length)
    {
        ++visits;
        edges+=slice.Length;
        int baseCost=from.CurrentCost.RawValue;
        bool forward=from.IsVisitedFromStart;
        Tile2i a=forward?start:end,b=forward?end:start;
        for(int i=0;i<slice.Length;i++)
        {
            var e=slice[i];
            var n=e.Node;
            int cost=unchecked(baseCost+e.Distance.RawValue);
            if(n.IsProcessed || n.IsVisited)
            {
                if(n.IsVisitedFromStart!=forward)
                {
                    ++found;
                    meet(search,from,n,e.Distance);
                }
                else if(!n.IsProcessed && cost<n.CurrentCost.RawValue)
                {
                    ++updated;
                    n.TrySetParent(from,Fix32.FromRaw(cost),default);
                }
                continue;
            }
            ++added;
            n.TrySetParent(from,Fix32.FromRaw(cost),default);
            var key=Fix32.FromRaw(unchecked(cost+Cost(a,n,b,length).RawValue));
            insert(open,n,key);
        }
    }
    private static IEnumerable<CodeInstruction> Loop(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=376 || (c[155].operand as MethodInfo)?.Name!="GetAllValidNeighbors" ||
           (c[162].operand as MethodInfo)?.Name!="Add" || (c[177].operand as MethodInfo)?.Name!="extendPathAndHandleResult" ||
           (c[183].operand as MethodInfo)?.Name!="get_RecomputedChunksCount" ||
           (c[154].operand as LocalBuilder)?.LocalType!=typeof(Node) ||
           (c[156].operand as LocalBuilder)?.LocalType!=typeof(Edges))
            throw new NotSupportedException("Unexpected search sweep");
        var original=generator.DefineLabel();
        var next=generator.DefineLabel();
        c[163].labels.Add(original);
        c[181].labels.Add(next);
        c.InsertRange(163,new[]{
            CodeInstruction.LoadField(typeof(ServiceSpan),nameof(mode)),new CodeInstruction(OpCodes.Ldc_I4_2),
            new CodeInstruction(OpCodes.And),new CodeInstruction(OpCodes.Brfalse,original),
            new CodeInstruction(OpCodes.Ldarg_0),c[154].Clone(),new CodeInstruction(OpCodes.Ldloc,c[156].operand),
            new CodeInstruction(OpCodes.Ldarg_0),c[148].Clone(),
            new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.LoadField(finder,"<DistanceEstimationStartCoord>k__BackingField"),
            new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.LoadField(finder,"<DistanceEstimationGoalCoord>k__BackingField"),
            new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.LoadField(finder,"m_distanceEstimationStartToGoalLengthSqr"),
            CodeInstruction.Call(typeof(ServiceSpan),nameof(Expand)),new CodeInstruction(OpCodes.Br,next)
        });
        return c;
    }

    // Bind private instance types without reflection in the search loop.
    private static T Bind<T>(Type owner,string name,bool road) where T:Delegate
    {
        var signature=typeof(T).GetMethod("Invoke")!.GetParameters().Select(x=>x.ParameterType).ToArray();
        var dm=new DynamicMethod("CSL_SS_"+name,null,signature,owner,true);
        var il=dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass,owner);
        for(int i=1;i<signature.Length;i++) il.Emit(OpCodes.Ldarg_S,(byte)i);
        if(road) il.Emit(OpCodes.Ldsfld,AccessTools.Field(typeof(Option<RoadGraphPath>),"None"));
        il.Emit(OpCodes.Callvirt,AccessTools.DeclaredMethod(owner,name));
        il.Emit(OpCodes.Ret);
        return (T)dm.CreateDelegate(typeof(T));
    }

    private static bool Native(Type t,string name,int size)
    {
        var m=AccessTools.DeclaredMethod(t,name);
        return m!=null && m.GetMethodBody()?.GetILAsByteArray()?.Length==size && !(Harmony.GetPatchInfo(m)?.Owners.Count>0);
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Node).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        if(Native(recovery,"Update",300) && Native(AccessTools.Inner(recovery,"Tile2iAndIndexByRawIndexComparer"),"Compare",19))
        {
            h.Patch(AccessTools.DeclaredMethod(recovery,"Update"),transpiler:new HarmonyMethod(typeof(ServiceSpan),nameof(Sort)));
            available|=Radix;
        }
        if(!Native(finder,"continuePathFinding",1163) || !Native(finder,"estPathCost",96) ||
           !Native(finder,"extendPathAndHandleResult",98) || !Native(finder,"extendPath",211) ||
           !Native(typeof(Node),"TrySetParent",54)) return;
        insert=Bind<Action<object,Node,Fix32>>(frontier,"Insert",false);
        meet=Bind<Action<object,Node,Node,Fix32>>(finder,"extendPathAndHandleResult",true);
        estimate=(Func<Tile2i,Node,Tile2i,int,Fix32>)AccessTools.DeclaredMethod(finder,"estPathCost")
            .CreateDelegate(typeof(Func<Tile2i,Node,Tile2i,int,Fix32>));
        h.Patch(AccessTools.DeclaredMethod(finder,"continuePathFinding"),
            transpiler:new HarmonyMethod(typeof(ServiceSpan),nameof(Loop)));
        available|=Graph;
    }
}
