using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Roads;
using Grid=Mafi.Core.PathFinding.ClearancePathabilityProvider;
using Node=Mafi.Core.PathFinding.VehiclePfNode;
using Open=Mafi.Collections.Heap<Mafi.Core.PathFinding.VehiclePfNode>;
using Item=System.Collections.Generic.KeyValuePair<Mafi.Fix32,Mafi.Core.PathFinding.VehiclePfNode>;

namespace CoISimProfiler;

// b640. Compact a straight run of ordinary A* expansions into one operation.
// A heap tie, a parent improvement or one lazy neighbor query can change
// the next pop. Only independent post-search clearing runs on other cores.
internal static class PathStrip
{
    internal const int Search=1,Clear=2,ParallelClear=4;
    private static int available,flags,runs,visits,edges,pushes,meets,roads,recomputed,clears,nodes,parallel,bounded;
    private static readonly Type finder=typeof(Node).Assembly.GetType("Mafi.Core.PathFinding.VehiclePathFinder",true)!;
    private static readonly Type frontier=AccessTools.Inner(finder,"AStarHeap");
    internal static void Select(int requested)
    {
        if((uint)requested>7) throw new ArgumentOutOfRangeException(nameof(requested));
        flags=requested&available;
        BeginWindow();
    }
    internal static void BeginWindow()=>runs=visits=edges=pushes=meets=roads=recomputed=clears=nodes=parallel=bounded=0;
    internal static void Reset() { available=0; Select(0); }
    internal static string Report()=>FormattableString.Invariant(
        $"ps_cap={available} ps_mode={flags} ps_runs={runs} ps_pop={visits} ps_edges={edges} ps_push={pushes} ps_meet={meets} ps_road={roads} ps_dirty={recomputed} ps_reset={clears} ps_nodes={nodes} ps_parallel={parallel} ps_bounded={bounded}");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Node Pop(Item[] a,ref int count)
    {
        int n=--count;
        var picked=a[0].Value;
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
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Push(Open open,Item[] a,ref int count,Node node,int key)
    {
        int i=count;
        if(i+1>=a.Length) { open.Push(Fix32.FromRaw(key),node); return; }
        while(i>0)
        {
            int j=(i-1)>>1;
            var parent=a[j];
            if(key>=parent.Key.RawValue) break;
            a[i]=parent;
            i=j;
        }
        a[i]=new Item(Fix32.FromRaw(key),node);
        ++count;
    }

    // The outer loop has charged the first node already. A block ends on
    // a meeting, a graph rebuild, a possible shortcut, or either budget.
    // Leave the original stop/road handling intact at that exact node.
    internal static Node Walk(Grid grid,Open open,ref Item[] a,ref int count,ref int forward,ref int reverse,
        ref LystStruct<Node> processed,Tile2i start,Tile2i goal,int length,ref int budget,ref int guard,
        ref int chunks,ref int steps,ref Fix32 best,ref Option<Node> found,ref Option<Node> other,
        ref Option<RoadGraphPath> road,Fix32 shortcut)
    {
        ++runs;
        if(shortcut.RawValue!=int.MaxValue) ++bounded;
        for(;;)
        {
            var from=Pop(a,ref count);
            bool dir=from.IsVisitedFromStart;
            if(dir) --forward; else --reverse;
            ++visits;
            var neighbors=from.GetAllValidNeighbors();
            from.SetIsProcessed();
            processed.Add(from);
            edges+=neighbors.Length;
            int prior=from.CurrentCost.RawValue;
            for(int i=0;i<neighbors.Length;i++)
            {
                var e=neighbors[i];
                var to=e.Node;
                int cost=unchecked(prior+e.Distance.RawValue);
                if(to.IsProcessed || to.IsVisited)
                {
                    if(to.IsVisitedFromStart!=dir)
                    {
                        int total=unchecked(cost+to.CurrentCost.RawValue);
                        if(total<best.RawValue)
                        {
                            ++meets;
                            best=Fix32.FromRaw(total);
                            found=from;
                            other=to;
                            road=default;
                        }
                    }
                    else if(!to.IsProcessed && cost<to.CurrentCost.RawValue)
                        to.TrySetParent(from,Fix32.FromRaw(cost),default);
                    continue;
                }
                to.TrySetParent(from,Fix32.FromRaw(cost),default);
                var estimate=dir?ServiceSpan.Cost(start,to,goal,length):ServiceSpan.Cost(goal,to,start,length);
                Push(open,a,ref count,to,unchecked(cost+estimate.RawValue));
                ++pushes;
                to.SetIsVisited();
                if(dir) ++forward; else ++reverse;
            }
            int delta=grid.RecomputedChunksCount-chunks;
            budget-=delta*25;
            chunks=grid.RecomputedChunksCount;
            if(delta!=0) { ++recomputed; return from; }
            if(found.HasValue || budget<=0 || guard<=0 || forward==0 || reverse==0 || count==0 ||
               a[0].Key.RawValue>=shortcut.RawValue) return from;
            if(grid.AreRoadNetworkConnectionsNearby(from)) { ++roads; return from; }
            --budget;
            --guard;
            ++steps;
        }
    }

    private static IEnumerable<CodeInstruction> Loop(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        int post=c.FindIndex(180,x=>(x.operand as MethodInfo)?.Name=="get_RecomputedChunksCount");
        if(post<=180 || post+18>=c.Count || (c[post+14].operand as MethodInfo)?.Name!="get_RecomputedChunksCount" ||
           (c[149].operand as MethodInfo)?.Name!="PopMin" || c[153].opcode!=OpCodes.Stloc_S ||
           (c[153].operand as LocalBuilder)?.LocalIndex!=6 || (c[123].operand as MethodInfo)?.Name!="get_IsNotEmpty" ||
           (c[53].operand as MethodInfo)?.Name!="get_HasValue" || (c[131].operand as MethodInfo)?.Name!="PeekMinKey" ||
           (c[post+17].operand as FieldInfo)?.Name!="m_foundPathNode") throw new NotSupportedException("A* path block");
        int resume=post+16;
        var original=generator.DefineLabel();
        var finish=generator.DefineLabel();
        var gate=CodeInstruction.LoadField(typeof(PathStrip),nameof(flags)).MoveLabelsFrom(c[147]);
        c[147].labels.Add(original);
        c[resume].labels.Add(finish);
        var add=new List<CodeInstruction>{gate,new CodeInstruction(OpCodes.Ldc_I4_1),
            new CodeInstruction(OpCodes.And),new CodeInstruction(OpCodes.Brfalse,original)};
        // Defer pending road scans and closest-goal logic to the stock code.
        foreach(int index in new[]{30,51})
        {
            for(int k=0;k<3;k++) add.Add(c[index+k].Clone());
            add.Add(new CodeInstruction(OpCodes.Brtrue,original));
        }
        // No new shortcuts until a road scan. When the next heap minimum
        // ties or exceeds the shortcut minimum, return before the next
        // charge so the original loop handles that shortcut in order.
        var bounded=generator.DefineLabel();
        var enter=generator.DefineLabel();
        var limit=generator.DeclareLocal(typeof(Fix32));
        for(int k=121;k<124;k++) add.Add(c[k].Clone());
        add.Add(new CodeInstruction(OpCodes.Brtrue,bounded));
        add.Add(CodeInstruction.LoadField(typeof(Fix32),nameof(Fix32.MaxValue)));
        add.Add(new CodeInstruction(OpCodes.Br,enter));
        add.Add(c[129].Clone().WithLabels(bounded));
        add.Add(c[130].Clone());
        add.Add(c[131].Clone());
        add.Add(new CodeInstruction(OpCodes.Stloc,limit).WithLabels(enter));
        void Field(string name,bool addr=true)
        {
            add.Add(new CodeInstruction(OpCodes.Ldarg_0));
            add.Add(CodeInstruction.LoadField(finder,name,addr));
        }
        void QueueField(string name,bool addr=true)
        {
            Field("m_toProcessList",false);
            add.Add(CodeInstruction.LoadField(frontier,name,addr));
        }
        Field("ClearancePathabilityProvider",false);
        QueueField("m_heap",false);
        foreach(string f in new[]{"m_heap","<Count>k__BackingField"})
        {
            QueueField("m_heap",false);
            add.Add(CodeInstruction.LoadField(typeof(Open),f,true));
        }
        QueueField("<VisitedFromStartSetSize>k__BackingField");
        QueueField("<VisitedFromGoalSetSize>k__BackingField");
        Field("m_processedList");
        Field("<DistanceEstimationStartCoord>k__BackingField",false);
        Field("<DistanceEstimationGoalCoord>k__BackingField",false);
        Field("m_distanceEstimationStartToGoalLengthSqr",false);
        add.Add(new CodeInstruction(OpCodes.Ldarg_1));
        add.Add(new CodeInstruction(OpCodes.Ldloca_S,(byte)2));
        add.Add(new CodeInstruction(OpCodes.Ldloca_S,(byte)0));
        Field("<TotalStepsCount>k__BackingField");
        Field("m_currentLowestPathCost");
        Field("m_foundPathNode");
        Field("m_foundPathNbr");
        Field("m_foundPathConnectingRoad");
        add.Add(new CodeInstruction(OpCodes.Ldloc,limit));
        add.Add(CodeInstruction.Call(typeof(PathRun),nameof(PathRun.Walk)));
        add.Add(c[153].Clone());
        add.Add(new CodeInstruction(OpCodes.Br,finish));
        c.InsertRange(147,add);
        return c;
    }
    internal static void Record(int n,int seen,int added,int matches,bool finished,bool cut,bool connected)
    {
        visits+=n;edges+=seen;pushes+=added;meets+=matches;
        if(finished){++runs;if(cut)++bounded;if(connected)++roads;}
    }

    // Stable coordinate partition: even duplicate references are always
    // cleared by one lane. Clear writes four node-local fields, no callbacks.
    // If connectivity is disabled clearNode may queue chunk destruction;
    // preserve that original ordered path.
    private static void Portion(Item[] heap,int n,Node[] rows,int count,int lane)
    {
        for(int i=0;i<n;i++)
        {
            Node x=heap[i].Value;
            if((lane<0 || ((x.Area.Origin.X>>3)&1)==lane) && !x.IsDestroyed) x.Clear();
        }
        for(int i=0;i<count;i++)
        {
            Node x=rows[i];
            if((lane<0 || ((x.Area.Origin.X>>3)&1)==lane) && !x.IsDestroyed) x.Clear();
        }
    }
    private static void Fork(Item[] heap,int n,Node[] rows,int count)
    {
        Parallel.Invoke(()=>Portion(heap,n,rows,count,0),()=>Portion(heap,n,rows,count,1));
    }
    private static void Clean(Item[] heap,int n,ref LystStruct<Node> processed)
    {
        ++clears;
        int count=processed.Count;
        nodes+=count+n;
        var rows=processed.GetBackingArray();
        if((flags&ParallelClear)!=0 && count+n>=2048)
        {
            ++parallel;
            Fork(heap,n,rows,count);
        }
        else Portion(heap,n,rows,count,-1);
    }
    private static IEnumerable<CodeInstruction> ClearLoop(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=99 || (c[11].operand as MethodInfo)?.Name!="clearNode" ||
           (c[17].operand as MethodInfo)?.Name!="Clear" || (c[35].operand as FieldInfo)?.Name!="s_disabled")
            throw new NotSupportedException("A* reset");
        var original=generator.DefineLabel();
        var finish=generator.DefineLabel();
        c[0].labels.Add(original);
        c[32].labels.Add(finish);
        c.InsertRange(0,new[]{
            CodeInstruction.LoadField(typeof(PathStrip),nameof(flags)),new CodeInstruction(OpCodes.Ldc_I4_2),
            new CodeInstruction(OpCodes.And),new CodeInstruction(OpCodes.Brfalse,original),c[35].Clone(),
            new CodeInstruction(OpCodes.Brtrue,original),c[0].Clone(),c[1].Clone(),CodeInstruction.LoadField(frontier,"m_heap"),
            CodeInstruction.LoadField(typeof(Open),"m_heap"),c[0].Clone(),c[1].Clone(),CodeInstruction.LoadField(frontier,"m_heap"),
            CodeInstruction.LoadField(typeof(Open),"<Count>k__BackingField"),c[18].Clone(),c[19].Clone(),
            CodeInstruction.Call(typeof(PathStrip),nameof(Clean)),c[15].Clone(),c[16].Clone(),c[17].Clone(),
            new CodeInstruction(OpCodes.Br,finish)
        });
        return c;
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Node).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        var search=AccessTools.DeclaredMethod(finder,"continuePathFinding");
        var clear=AccessTools.DeclaredMethod(finder,"ResetState");
        bool Native(Type t,string method)=>!(Harmony.GetPatchInfo(AccessTools.DeclaredMethod(t,method))?.Owners.Count>0);
        var info=Harmony.GetPatchInfo(search);
        if(info!=null && info.Transpilers.Count==1 && info.Transpilers[0].PatchMethod.DeclaringType==typeof(ServiceSpan) &&
           info.Prefixes.Count==0 && info.Postfixes.Count==0 && Native(typeof(Node),"SetIsProcessed") &&
           Native(typeof(Node),"SetIsVisited") && Native(typeof(Node),"TrySetParent") &&
           Native(finder,"extendPathAndHandleResult") && Native(finder,"extendPath") &&
           AccessTools.GetDeclaredMethods(typeof(Grid)).Where(m=>m.Name=="AreRoadNetworkConnectionsNearby")
               .All(m=>!(Harmony.GetPatchInfo(m)?.Owners.Count>0)) &&
           new[]{"Insert","PopMin"}.All(name=>{
               var p=Harmony.GetPatchInfo(AccessTools.DeclaredMethod(frontier,name));
               return p==null || p.Prefixes.Count==0 && p.Postfixes.Count==0 &&
                   p.Transpilers.All(t=>t.PatchMethod.DeclaringType==typeof(GraphWave));
           }))
        {
            h.Patch(search,transpiler:new HarmonyMethod(typeof(PathStrip),nameof(Loop)){priority=Priority.Last});
            available|=Search;
        }
        if(!(Harmony.GetPatchInfo(clear)?.Owners.Count>0) && Native(finder,"clearNode") &&
           Native(typeof(Node),"Clear") && Native(typeof(Node),"get_IsDestroyed"))
        {
            h.Patch(clear,transpiler:new HarmonyMethod(typeof(PathStrip),nameof(ClearLoop)));
            available|=Clear|ParallelClear;
        }
    }
}
