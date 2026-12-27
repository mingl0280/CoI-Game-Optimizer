using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Roads;
using Grid=Mafi.Core.PathFinding.ClearancePathabilityProvider;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Cap=Mafi.Core.PathFinding.ClearancePathabilityProvider.CapabilityChunkData;
using Node=Mafi.Core.PathFinding.VehiclePfNode;
using Edge=Mafi.Core.PathFinding.VehiclePfNode.Edge;
using Open=Mafi.Collections.Heap<Mafi.Core.PathFinding.VehiclePfNode>;
using Item=System.Collections.Generic.KeyValuePair<Mafi.Fix32,Mafi.Core.PathFinding.VehiclePfNode>;

namespace CoISimProfiler;

// Compact only stretches where lazy graph access cannot invoke anyone.
// Every public node is updated immediately. Only the transient binary
// heap is private, and it is restored in its exact original slot order
// before any callback, grow, shortcut, graph rebuild or solver return.
internal static class PathRun
{
    private static int cap,mode,thread,blocks,popped,edges,pushed,reads,writes,slow,grows,completed;
    private static long fastTicks,slowTicks;
    private static bool busy;
    private static long[] heap=Array.Empty<long>();
    private static Node[] nodes=Array.Empty<Node>();
    private delegate Edge[]? Read(Node n,Grid g,out int length);
    private static Read? read;
    internal static void Reset()
    {
        cap=mode=0;busy=false;read=null;
        heap=Array.Empty<long>();nodes=Array.Empty<Node>();
        Begin();thread=0;
    }
    internal static void Select(bool on){mode=on?cap:0;Begin();}
    internal static void Begin()
    {
        thread=Environment.CurrentManagedThreadId;
        blocks=popped=edges=pushed=reads=writes=slow=grows=completed=0;
        fastTicks=slowTicks=0;
    }
    internal static string Report()=>
        $"pfr_cap={cap} pfr_mode={mode} pfr_runs={blocks} pfr_pop={popped} pfr_edges={edges} pfr_push={pushed} pfr_in={reads} pfr_out={writes} pfr_slow={slow} pfr_grow={grows} pfr_done={completed} "+
        FormattableString.Invariant($"pfr_fast_ms={fastTicks*1000d/Stopwatch.Frequency:F4} pfr_slow_ms={slowTicks*1000d/Stopwatch.Frequency:F4}");

    // Emit the b640 no-mutation path of EnsureAllPfNeighbors and obtain
    // the exact current LystStruct array in the same dispatch. No side,
    // capability, edge list, or clean-state memo survives the next pop.
    private static Read Bind()
    {
        var dm=new DynamicMethod("CSL_PathEdges",typeof(Edge[]),
            new[]{typeof(Node),typeof(Grid),typeof(int).MakeByRefType()},typeof(Node),true);
        var il=dm.GetILGenerator();
        var stop=il.DefineLabel();
        var home=il.DeclareLocal(typeof(Chunk));
        var side=il.DeclareLocal(typeof(Chunk));
        var k=il.DeclareLocal(typeof(int));
        var caps=il.DeclareLocal(typeof(Option<Cap>[]));
        var data=il.DeclareLocal(typeof(Cap));
        var end=il.DeclareLocal(typeof(Tile2i));
        void Load(LocalBuilder l)=>il.Emit(OpCodes.Ldloc,l);
        void Save(LocalBuilder l)=>il.Emit(OpCodes.Stloc,l);
        void Field(Type t,string name)=>il.Emit(OpCodes.Ldfld,AccessTools.Field(t,name));
        void Addr(Type t,string name)=>il.Emit(OpCodes.Ldflda,AccessTools.Field(t,name));
        void Require()=>il.Emit(OpCodes.Brfalse,stop);
        void Empty()=>il.Emit(OpCodes.Brtrue,stop);
        void Common(LocalBuilder c)
        {
            Load(c);Require();
            Load(c);Field(typeof(Chunk),"Parent");il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Bne_Un,stop);
            Load(c);Field(typeof(Chunk),"<AllNeighborsEnsured>k__BackingField");Require();
            Load(c);Field(typeof(Chunk),"m_simEnsuredAllNeighbors");Require();
        }
        il.Emit(OpCodes.Ldarg_1);Field(typeof(Grid),"m_nonDetScopeDepth");Empty();
        il.Emit(OpCodes.Ldarg_0);Field(typeof(Node),"ParentChunk");Save(data);
        Load(data);Require();
        Load(data);Field(typeof(Cap),"Parent");Save(home);
        Common(home);
        Load(data);Field(typeof(Cap),"CapabilityIndex");Save(k);
        var area=AccessTools.Field(typeof(Node),"Area").FieldType;
        for(int i=0;i<4;i++)
        {
            var next=il.DefineLabel();
            string axis=i%2==0?"X":"Y";
            if(i==2)
            {
                il.Emit(OpCodes.Ldarg_0);Addr(typeof(Node),"Area");
                il.Emit(OpCodes.Call,AccessTools.PropertyGetter(area,"PlusXyCoordExcl"));Save(end);
            }
            if(i<2)
            {
                il.Emit(OpCodes.Ldarg_0);Addr(typeof(Node),"Area");
                Addr(area,"Origin");
            }
            else il.Emit(OpCodes.Ldloca,end);
            Field(typeof(Tile2i),axis);il.Emit(OpCodes.Ldc_I4_7);il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brtrue,next);
            Load(home);Addr(typeof(Chunk),(i<2?"Minus":"Plus")+axis+"Neighbor");
            Field(typeof(Option<Chunk>),"Value");Save(side);
            Common(side);
            Load(side);il.Emit(OpCodes.Call,AccessTools.PropertyGetter(typeof(Chunk),"IsDirty"));Empty();
            Load(side);Field(typeof(Chunk),"m_pfData");Save(caps);
            Load(caps);Require();
            Load(k);Load(caps);il.Emit(OpCodes.Ldlen);il.Emit(OpCodes.Conv_I4);il.Emit(OpCodes.Bge_Un,stop);
            Load(caps);Load(k);il.Emit(OpCodes.Ldelema,typeof(Option<Cap>));Field(typeof(Option<Cap>),"Value");Save(data);
            Load(data);Require();
            Load(data);Field(typeof(Cap),"Parent");Load(side);il.Emit(OpCodes.Bne_Un,stop);
            Load(data);Field(typeof(Cap),"<IsDirty>k__BackingField");Empty();
            il.MarkLabel(next);
        }
        il.Emit(OpCodes.Ldarg_2);il.Emit(OpCodes.Ldarg_0);Addr(typeof(Node),"m_neighbors");
        Field(typeof(LystStruct<Edge>),"<Count>k__BackingField");il.Emit(OpCodes.Stind_I4);
        il.Emit(OpCodes.Ldarg_0);Addr(typeof(Node),"m_neighbors");Field(typeof(LystStruct<Edge>),"m_items");
        il.Emit(OpCodes.Ret);
        il.MarkLabel(stop);il.Emit(OpCodes.Ldnull);il.Emit(OpCodes.Ret);
        return (Read)dm.CreateDelegate(typeof(Read));
    }

    internal static void Install()
    {
        Reset();
        if(typeof(Node).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))return;
        static bool Clean(Type t,params string[] keys)=>AccessTools.GetDeclaredMethods(t)
            .Where(m=>keys.Contains(m.Name)).All(m=>!(Harmony.GetPatchInfo(m)?.Owners.Count>0));
        var n=AccessTools.DeclaredMethod(typeof(Node),"EnsureAllPfNeighbors");
        var info=Harmony.GetPatchInfo(n);
        if(n.GetMethodBody()?.GetILAsByteArray()?.Length!=199 ||
           info!=null && (info.Prefixes.Count+info.Postfixes.Count+info.Finalizers.Count!=0 ||
           info.Transpilers.Any(p=>p.PatchMethod.Module!=typeof(PathRun).Module ||
           p.PatchMethod.DeclaringType!=typeof(GraphWave) && p.PatchMethod.DeclaringType!=typeof(PathGate))))return;
        if(!Clean(typeof(Node),"GetAllValidNeighbors","SetIsProcessed","SetIsVisited","TrySetParent",
           "get_IsProcessed","get_IsVisited","get_IsVisitedFromStart","get_CurrentCost","get_PathLength",
           "set_IsProcessed","set_IsVisited","set_CurrentCost","set_ParentNodeOnPath","set_RoadConnectionToParent") ||
           !Clean(typeof(Chunk),"GetOrCreatePfData","EnsureAllNeighbors","get_IsDirty","get_AllNeighborsEnsured") ||
           !Clean(typeof(Cap),"EnsureNotDirtyIfNoNodesVisited","get_IsDirty") ||
           !Clean(typeof(Grid),"AreRoadNetworkConnectionsNearby","getContiguousChunkId",
               "assertIsDeterministicPfDataMutation","get_RecomputedChunksCount") ||
           !Clean(typeof(LystStruct<Edge>),"get_BackingArrayAsSlice","get_Count") ||
           !Clean(typeof(LystStruct<Node>),"Add","GetBackingArray","get_Count") ||
           !Clean(typeof(Mafi.Core.Terrain.RectangleTerrainArea2i),"get_PlusXyCoordExcl","get_CenterCoord"))return;
        read=Bind();cap=1;
    }

    // Lower 32 bits are an index into an append-only array of references,
    // never a tie breaker. Equal priorities retain the game's left child.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Entry(int key,int slot)=>((long)key<<32)|(uint)slot;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Cost(long item)=>(int)(item>>32);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pop(long[] a,int n)
    {
        if(n==0)return;
        long last=a[n];
        int key=Cost(last),i=0;
        while(i<n/2)
        {
            int j=i*2+1;
            if(j+1<n && Cost(a[j+1])<Cost(a[j]))++j;
            if(Cost(a[j])>=key)break;
            a[i]=a[j];i=j;
        }
        a[i]=last;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Push(long[] a,int i,int key,int slot)
    {
        while(i>0)
        {
            int parent=(i-1)>>1;
            long other=a[parent];
            if(key>=Cost(other))break;
            a[i]=other;i=parent;
        }
        a[i]=Entry(key,slot);
    }

    internal static Node Walk(Grid grid,Open open,ref Item[] a,ref int count,ref int forward,ref int reverse,
        ref LystStruct<Node> processed,Tile2i start,Tile2i goal,int length,ref int budget,ref int guard,
        ref int chunks,ref int steps,ref Fix32 best,ref Option<Node> found,ref Option<Node> other,
        ref Option<RoadGraphPath> road,Fix32 shortcut)
    {
        if(mode!=0 && !busy && thread==Environment.CurrentManagedThreadId && budget>=4 && guard>=4 &&
           grid.RecomputedChunksCount==chunks && count>0 && count<=a.Length && a.Length<=131072 &&
           (uint)(start.X|start.Y|goal.X|goal.Y)<=65535 && (uint)length<(1u<<26))
        {
            busy=true;
            try
            {
                Node? last=Search(grid,a,ref count,ref forward,ref reverse,ref processed,start,goal,length,
                    ref budget,ref guard,ref steps,ref best,ref found,ref other,ref road,shortcut.RawValue);
                if(last!=null)return last;
            }
            finally{
                busy=false;
            }
        }
        var result=PathStrip.Walk(grid,open,ref a,ref count,ref forward,ref reverse,ref processed,start,goal,length,
            ref budget,ref guard,ref chunks,ref steps,ref best,ref found,ref other,ref road,shortcut);
        return result;
    }
    private static Node? Search(Grid grid,Item[] live,ref int count,ref int forward,ref int reverse,
        ref LystStruct<Node> processed,Tile2i start,Tile2i goal,int length,ref int budget,ref int guard,
        ref int steps,ref Fix32 best,ref Option<Node> found,ref Option<Node> other,
        ref Option<RoadGraphPath> road,int cutoff)
    {
        int max=live.Length;
        int limit=max+Math.Min(16384,budget)*4;
        if(heap.Length<max)heap=new long[max];
        if(nodes.Length<limit)nodes=new Node[Math.Max(limit,4096)];
        var a=heap;var links=nodes;
        int used=count,n=count,peak=count;
        for(int i=0;i<n;i++){a[i]=Entry(live[i].Key.RawValue,i);links[i]=live[i].Value;}
        ++blocks;reads+=n;
        Node? last=null;
        int visits=0,examined=0,added=0,matches=0;
        bool connected=false;
        try
        {
            for(;;)
            {
                var from=links[(int)a[0]];
                var list=read!(from,grid,out int size);
                if(list==null || (uint)size>(uint)list.Length){++slow;break;}
                // The original Push grows just before filling the last slot.
                // Decline the whole expansion if even one edge might grow.
                if(size>max-n || size>links.Length-used){++grows;break;}
                Pop(a,--n);
                bool dir=from.IsVisitedFromStart;
                if(dir)--forward;else --reverse;
                ++visits;
                from.SetIsProcessed();processed.Add(from);
                examined+=size;
                int prior=from.CurrentCost.RawValue;
                for(int i=0;i<size;i++)
                {
                    ref var edge=ref list[i];
                    var to=edge.Node;
                    int cost=unchecked(prior+edge.Distance.RawValue);
                    if(to.IsProcessed || to.IsVisited)
                    {
                        if(dir!=to.IsVisitedFromStart)
                        {
                            int total=unchecked(cost+to.CurrentCost.RawValue);
                            if(total<best.RawValue)
                            {
                                ++matches;best=Fix32.FromRaw(total);found=from;other=to;road=default;
                            }
                        }
                        else if(!to.IsProcessed && cost<to.CurrentCost.RawValue)
                            to.TrySetParent(from,Fix32.FromRaw(cost),default);
                        continue;
                    }
                    to.TrySetParent(from,Fix32.FromRaw(cost),default);
                    var estimate=dir?ServiceSpan.Cost(start,to,goal,length):ServiceSpan.Cost(goal,to,start,length);
                    links[used]=to;
                    Push(a,n++,unchecked(cost+estimate.RawValue),used++);
                    ++added;
                    to.SetIsVisited();
                    if(dir)++forward;else ++reverse;
                }
                if(n>peak)peak=n;
                if(found.HasValue || budget<=0 || guard<=0 || forward==0 || reverse==0 || n==0 ||
                   Cost(a[0])>=cutoff || (connected=grid.AreRoadNetworkConnectionsNearby(from)))
                {
                    last=from;break;
                }
                --budget;--guard;++steps;
            }
        }
        finally
        {
            if(visits!=0)
            {
                for(int i=0;i<n;i++)live[i]=new Item(Fix32.FromRaw(Cost(a[i])),links[(int)a[i]]);
                if(peak>n)Array.Clear(live,n,peak-n);
                count=n;
            }
            Array.Clear(links,0,used);
        }
        if(last!=null)++completed;
        popped+=visits;edges+=examined;pushed+=added;writes+=n;
        PathStrip.Record(visits,examined,added,matches,last!=null,cutoff!=int.MaxValue,connected);
        return last;
    }
}
