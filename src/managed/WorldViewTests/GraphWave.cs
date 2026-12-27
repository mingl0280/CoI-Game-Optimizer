using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Mafi;
using Mafi.Core.PathFinding;
using Grid=Mafi.Core.PathFinding.ClearancePathabilityProvider;
using Cap=Mafi.Core.PathFinding.ClearancePathabilityProvider.CapabilityChunkData;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Node=Mafi.Core.PathFinding.VehiclePfNode;
using Heap=Mafi.Collections.Heap<Mafi.Core.PathFinding.VehiclePfNode>;
using Item=System.Collections.Generic.KeyValuePair<Mafi.Fix32,Mafi.Core.PathFinding.VehiclePfNode>;

namespace CoISimProfiler;

// Keep the game's A* search order, allocations, time accounting and
// lazy graph updates. Change only the heap stores and clean-edge proof.
internal static class GraphWave
{
    internal const int Frontier=1, Neighbors=2;
    private static int mode,pushes,pops,ready,checks;
    private static readonly Type finder=typeof(Node).Assembly.GetType("Mafi.Core.PathFinding.VehiclePathFinder",true)!;
    private static readonly Type queue=AccessTools.Inner(finder,"AStarHeap");
    private static readonly Type manager=typeof(Node).Assembly.GetType("Mafi.Core.PathFinding.VehiclePathFindingManager",true)!;
    private static readonly string[] labels={"init","search","rebuild","result","reset","seed","goals","connect","road"};
    private static readonly long[] ticks=new long[labels.Length];
    private static readonly int[] calls=new int[labels.Length];
    private static readonly AccessTools.FieldRef<Heap,Item[]> backing=AccessTools.FieldRefAccess<Heap,Item[]>("m_heap");
    private static readonly AccessTools.FieldRef<Heap,int> size=AccessTools.FieldRefAccess<Heap,int>("<Count>k__BackingField");
    private static readonly AccessTools.FieldRef<Cap,Chunk> chunk=AccessTools.FieldRefAccess<Cap,Chunk>("Parent");
    private static readonly AccessTools.FieldRef<Chunk,bool> sim=AccessTools.FieldRefAccess<Chunk,bool>("m_simEnsuredAllNeighbors");
    private static readonly AccessTools.FieldRef<Chunk,Option<Cap>[]> pf=AccessTools.FieldRefAccess<Chunk,Option<Cap>[]>("m_pfData");
    private static readonly AccessTools.FieldRef<Grid,int> depth=AccessTools.FieldRefAccess<Grid,int>("m_nonDetScopeDepth");

    internal static void Select(int mask)
    {
        if((mask&~3)!=0) throw new ArgumentOutOfRangeException(nameof(mask));
        mode=mask;
        BeginWindow();
    }
    internal static void BeginWindow()
    {
        Array.Clear(ticks,0,ticks.Length);
        Array.Clear(calls,0,calls.Length);
        pushes=pops=ready=checks=0;
    }
    internal static void Reset()=>Select(0);
    internal static string Report()
    {
        var b=new StringBuilder(FormattableString.Invariant(
            $"gw_mode={mode} gw_push={pushes} gw_pop={pops} gw_checks={checks} gw_ready={ready}"));
        for(int i=0;i<labels.Length;i++)
            if(calls[i]!=0) b.Append(FormattableString.Invariant(
                $" gw_{labels[i]}_n={calls[i]} gw_{labels[i]}_ms={ticks[i]*1000.0/Stopwatch.Frequency:F4}"));
        return b.ToString();
    }
    private static void End(long t,int k)
    {
        ticks[k]+=Stopwatch.GetTimestamp()-t;
        ++calls[k];
    }
    // Timings nested under sp_pfTasks. connect is part of init,
    // road is part of search. No per-node timer on the normal loop.
    private static IEnumerable<CodeInstruction> Trace(IEnumerable<CodeInstruction> instructions,ILGenerator generator,
        MethodBase __originalMethod)
    {
        var c=instructions.ToList();
        var t=generator.DeclareLocal(typeof(long));
        var points=__originalMethod.Name switch {
            "updatePathFindingTasks"=>new (int at,string method,int tag)[]{(55,"SetResult",3),(58,"ResetState",4),
                (64,"startTask",0),(151,"ContinueVehiclePathFinding",1),(189,"TryExtendGoals",6),
                (290,"TryReconstructFoundPath",2),(638,"TryReconstructFoundPath",2),(700,"MarkRootsAsStaleForRebuild",5),
                (719,"SeedGoalsIfUnassigned",5),(727,"SetResult",3),(739,"ResetState",4)},
            "startTask"=>new (int at,string method,int tag)[]{(43,"ShouldRejectAsDisconnected",7),
                (73,"TryFindClosebyConnectedTile",7)},
            "continueSearchForRoadShortcuts"=>new (int at,string method,int tag)[]{(55,"TrySearchForAllEntrances",8),
                (63,"TrySearchForAllExits",8)},
            _=>throw new NotSupportedException("Graph trace")};
        for(int p=points.Length-1;p>=0;p--)
        {
            var point=points[p];
            var call=c[point.at];
            if((call.operand as MethodInfo)?.Name!=point.method || call.blocks.Count!=0 ||
               c[point.at-1].opcode.OpCodeType==OpCodeType.Prefix)
                throw new NotSupportedException("Graph trace "+point.method);
            c.InsertRange(point.at+1,new[]{new CodeInstruction(OpCodes.Ldloc,t),
                new CodeInstruction(OpCodes.Ldc_I4,point.tag),CodeInstruction.Call(typeof(GraphWave),nameof(End))});
            c.InsertRange(point.at,new[]{CodeInstruction.Call(typeof(Stopwatch),nameof(Stopwatch.GetTimestamp)).MoveLabelsFrom(call),
                new CodeInstruction(OpCodes.Stloc,t)});
        }
        return c;
    }

    // Bubble a single hole. The game's heap compares signed raw integer
    // costs. Equal keys do not move, and the left child wins a tie.
    private static void Push(Heap heap,Fix32 key,Node value)
    {
        ++pushes;
        if((mode&Frontier)==0) { heap.Push(key,value); return; }
        var a=backing(heap);
        ref int count=ref size(heap);
        int i=count;
        if(i+1>=a.Length) { heap.Push(key,value); return; }
        while(i>0)
        {
            int j=(i-1)>>1;
            var parent=a[j];
            if(key.RawValue>=parent.Key.RawValue) break;
            a[i]=parent;
            i=j;
        }
        a[i]=new Item(key,value);
        ++count;
    }

    private static Item Pop(Heap heap)
    {
        ++pops;
        if((mode&Frontier)==0 || heap.Count<=0) return heap.PopMin();
        var a=backing(heap);
        int n=--size(heap);
        var picked=a[0];
        var last=a[n];
        if(n!=0)
        {
            int i=0;
            while(i<(n>>1))
            {
                int j=(i<<1)+1;
                if(j+1<n && a[j+1].Key.RawValue<a[j].Key.RawValue) ++j;
                if(a[j].Key.RawValue>=last.Key.RawValue) break;
                a[i]=a[j];
                i=j;
            }
            a[i]=last;
        }
        a[n]=default;
        return picked;
    }

    private static IEnumerable<CodeInstruction> HeapLoop(IEnumerable<CodeInstruction> instructions,MethodBase __originalMethod)
    {
        var c=instructions.ToList();
        bool insert=__originalMethod.Name=="Insert";
        int index=insert?4:2;
        if(c.Count!=(insert?24:23) || c[index].operand is not MethodInfo op || op.DeclaringType!=typeof(Heap) ||
           op.Name!=(insert?"Push":"PopMin")) throw new NotSupportedException("A* frontier");
        c[index]=CodeInstruction.Call(typeof(GraphWave),insert?nameof(Push):nameof(Pop)).MoveLabelsFrom(c[index]);
        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Clean(Option<Chunk> slot,Grid parent,int capability)
    {
        var other=slot.ValueOrNull;
        if(other==null || !ReferenceEquals(other.Parent,parent) || !other.AllNeighborsEnsured ||
           !sim(other) || other.IsDirty) return false;
        var entries=pf(other);
        if((uint)capability>=(uint)entries.Length) return false;
        var cap=entries[capability].ValueOrNull;
        return cap!=null && ReferenceEquals(chunk(cap),other) && !cap.IsDirty;
    }
    private static bool CleanBoundary(Node node)
    {
        ++checks;
        if((mode&Neighbors)==0) return false;
        var cap=node.ParentChunk;
        var home=chunk(cap);
        if(!home.AllNeighborsEnsured || !sim(home) || depth(home.Parent)!=0) return false;
        int k=cap.CapabilityIndex;
        var origin=node.Area.Origin;
        var end=node.Area.PlusXyCoordExcl;
        if(((origin.X&7)==0 && !Clean(home.MinusXNeighbor,home.Parent,k)) ||
           ((origin.Y&7)==0 && !Clean(home.MinusYNeighbor,home.Parent,k)) ||
           ((end.X&7)==0 && !Clean(home.PlusXNeighbor,home.Parent,k)) ||
           ((end.Y&7)==0 && !Clean(home.PlusYNeighbor,home.Parent,k))) return false;
        ++ready;
        return true;
    }
    private static IEnumerable<CodeInstruction> Guard(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=59 || (c[5].operand as MethodInfo)?.Name!="EnsureAllNeighbors" ||
           (c[57].operand as MethodInfo)?.Name!="EnsureNotDirtyIfNoNodesVisited")
            throw new NotSupportedException("Path boundary");
        var original=generator.DefineLabel();
        c[0].labels.Add(original);
        c.InsertRange(0,new[]{new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.Call(typeof(GraphWave),nameof(CleanBoundary)),
            new CodeInstruction(OpCodes.Brfalse,original),new CodeInstruction(OpCodes.Ret)});
        return c;
    }

    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Node).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))
            throw new NotSupportedException("Unknown path graph");
        foreach(var v in new (Type type,string method,int bytes,string? patch)[]{
            (manager,"updatePathFindingTasks",2420,nameof(Trace)),(manager,"startTask",658,nameof(Trace)),
            (finder,"continueSearchForRoadShortcuts",631,nameof(Trace)),
            (typeof(Chunk),"GetOrCreatePfData",99,null),(typeof(Chunk),"EnsureAllNeighbors",273,null),
            (typeof(Grid),"assertIsDeterministicPfDataMutation",25,null),
            (typeof(Cap),"EnsureNotDirtyIfNoNodesVisited",90,null),
            (queue,"Insert",60,nameof(HeapLoop)),(queue,"PopMin",64,nameof(HeapLoop)),
            (typeof(Node),"EnsureAllPfNeighbors",199,nameof(Guard))})
        {
            var m=AccessTools.DeclaredMethod(v.type,v.method);
            if(m==null || m.GetMethodBody()?.GetILAsByteArray()?.Length!=v.bytes || Harmony.GetPatchInfo(m)?.Owners.Count>0)
                throw new NotSupportedException("Changed graph target "+v.method);
            if(v.patch!=null) h.Patch(m,transpiler:new HarmonyMethod(typeof(GraphWave),v.patch));
        }
    }
}
