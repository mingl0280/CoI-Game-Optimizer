using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Manager=Mafi.Core.PathFinding.VehiclesConnectivityManager;
using Cap=Mafi.Core.PathFinding.ClearancePathabilityProvider.CapabilityChunkData;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Node=Mafi.Core.PathFinding.VehiclePfNode;
using Edge=Mafi.Core.PathFinding.VehiclePfNode.Edge;

namespace CoISimProfiler;

// Component ids are often the very same live root. Certify the root
// once per adjacency scan, drop the proof after every real Union, and
// retain the original number, order, component ids and budgets of all
// stack entries. Already-visited stack tails are consumed only at the
// point where stock PopLast was about to visit those exact nodes.
internal static class DfsStrip
{
    private static readonly Type entry=AccessTools.Inner(typeof(Manager),"DfsEntry");
    private static readonly AccessTools.FieldRef<Cap,Chunk> parent=AccessTools.FieldRefAccess<Cap,Chunk>("Parent");
    private static readonly Type uf=typeof(Node).Assembly.GetType("Mafi.Core.PathFinding.UnionFind",true)!;
    private static Func<object,int,bool> self=null!;
    private static Action<object,int,int> union=null!;
    private static int available,mode,lists,edges,reused,push,other,pops,runs,largest;
    internal static void BeginWindow()=>lists=edges=reused=push=other=pops=runs=largest=0;
    internal static void Select(int requested)
    {
        if((uint)requested>3) throw new ArgumentOutOfRangeException(nameof(requested));
        mode=available&requested;
        BeginWindow();
    }
    internal static void Reset(){ available=0; Select(0); }
    internal static string Report()=>FormattableString.Invariant(
        $"df_cap={available} df_mode={mode} df_lists={lists} df_edges={edges} df_skip={reused} df_push={push} df_union={other} df_pop={pops} df_runs={runs} df_max={largest}");

    private static class Page<T> where T:struct
    {
        internal delegate Node Read(ref T value,out int id);
        private delegate T New(Node n,Tile2iSlim tile,int id);
        private static readonly Read read=Reader();
        private static readonly New make=Constructor();
        private static Read Reader()
        {
            var m=new DynamicMethod("DF_Read",typeof(Node),
                new[]{typeof(T).MakeByRefType(),typeof(int).MakeByRefType()},typeof(T),true);
            var il=m.GetILGenerator();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld,AccessTools.DeclaredField(typeof(T),"ComponentId"));
            il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld,AccessTools.DeclaredField(typeof(T),"Node"));
            il.Emit(OpCodes.Ret);
            return (Read)m.CreateDelegate(typeof(Read));
        }
        private static New Constructor()
        {
            var args=new[]{typeof(Node),typeof(Tile2iSlim),typeof(int)};
            var m=new DynamicMethod("DF_Make",typeof(T),args,typeof(T),true);
            var il=m.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Newobj,AccessTools.Constructor(typeof(T),args));
            il.Emit(OpCodes.Ret);
            return (New)m.CreateDelegate(typeof(New));
        }
        // Do not peek across the first destroyed, dirty, not-yet-visited
        // or differently labelled item. Those can rebuild the graph,
        // touch a path-halving record, or charge the simulation budget.
        internal static void Trim(T[] rows,ref int n,ref int t,object forest,int generation,ref BitMap dirty,int caps)
        {
            int before=n,proof=-1;
            while(n>0)
            {
                int next=t==0?rows.Length-1:t-1;
                var node=read(ref rows[next],out int id);
                if(node==null || node.ComponentGeneration!=generation || node.IsDestroyed) break;
                if(id!=-1 && (id!=node.ComponentId || proof!=id && !self(forest,id))) break;
                var owner=node.ParentChunk;
                int index=parent(owner).ChunkIndex.Value*caps+owner.CapabilityIndex;
                if((uint)index>=(uint)dirty.Size || dirty.IsSet(index)) break;
                proof=id;
                rows[next]=default;
                t=next;
                --n;
            }
            if(before!=n) { pops+=before-n; ++runs; largest=Math.Max(largest,before-n); }
        }
        internal static void Neighbors(Queueue<T> stack,ref T[] rows,ref int size,ref int t,object forest,int generation,
            ref LystStruct<Edge> links,int component,ref int budget)
        {
            int n=links.Count;
            var items=links.GetBackingArray();
            ++lists;
            edges+=n;
            bool proof=false;
            for(int k=0;k<n;k++)
            {
                var next=items[k].Node;
                if(next.IsDestroyed) continue;
                if(next.ComponentGeneration==generation)
                {
                    int id=next.ComponentId;
                    if(component==id && (proof || self(forest,id))) { proof=true; ++reused; continue; }
                    union(forest,component,id);
                    proof=false;
                    ++other;
                    continue;
                }
                var value=make(next,next.Area.Origin.AsSlim,component);
                if((uint)size>=(uint)rows.Length || (uint)t>=(uint)rows.Length)
                {
                    stack.Enqueue(value);
                }
                else
                {
                    rows[t]=value;
                    if(++t==rows.Length) t=0;
                    ++size;
                }
                --budget;
                ++push;
            }
        }
    }

    private static bool Live(long value,int id)=>value<0 && unchecked((int)value)==id;
    private static Func<object,int,bool> BindRoot()
    {
        var field=AccessTools.DeclaredField(uf,"m_entries");
        var list=AccessTools.DeclaredField(field.FieldType,"m_data");
        var array=AccessTools.DeclaredField(list.FieldType,"m_items");
        var item=array.FieldType.GetElementType()!;
        var method=new DynamicMethod("DF_Root",typeof(bool),new[]{typeof(object),typeof(int)},uf,true);
        var il=method.GetILGenerator();
        var failed=il.DefineLabel();
        void Store()
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass,uf);
            il.Emit(OpCodes.Ldflda,field);
        }
        il.Emit(OpCodes.Ldarg_1);
        Store();
        il.Emit(OpCodes.Call,AccessTools.PropertyGetter(field.FieldType,"HighestUsedCount"));
        il.Emit(OpCodes.Bge_Un,failed);
        Store();
        il.Emit(OpCodes.Ldflda,list);
        il.Emit(OpCodes.Ldfld,array);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldelema,item);
        il.Emit(OpCodes.Ldfld,AccessTools.DeclaredField(item,"m_data"));
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call,AccessTools.DeclaredMethod(typeof(DfsStrip),nameof(Live)));
        il.Emit(OpCodes.Ret);
        il.MarkLabel(failed);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        return (Func<object,int,bool>)method.CreateDelegate(typeof(Func<object,int,bool>));
    }
    private static Action<object,int,int> BindUnion()
    {
        var method=new DynamicMethod("DF_Union",null,new[]{typeof(object),typeof(int),typeof(int)},uf,true);
        var il=method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass,uf);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt,AccessTools.DeclaredMethod(uf,"Union"));
        il.Emit(OpCodes.Ret);
        return (Action<object,int,int>)method.CreateDelegate(typeof(Action<object,int,int>));
    }
    private static IEnumerable<CodeInstruction> Use(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=466 || (c[15].operand as MethodInfo)?.Name!="PopLast" ||
           (c[299].operand as MethodInfo)?.Name!="get_CurrentNeighbors" ||
           (c[320].operand as FieldInfo)?.Name!="m_activeUFs" || (c[325].operand as MethodInfo)?.Name!="get_ComponentId" ||
           (c[337].operand as MethodInfo)?.Name!="Enqueue" || (c[350].operand as MethodInfo)?.Name!="AreRoadNetworkConnectionsNearby" ||
           c[298].opcode!=OpCodes.Ldloc_S || c[347].opcode!=OpCodes.Ldarg_0 ||
           c[375].opcode!=OpCodes.Ldarg_0 || c[172].opcode!=OpCodes.Br ||
           (c[171].operand as MethodInfo)?.Name!="Union" || c[172].labels.Count!=0)
            throw new NotSupportedException("Dfs layout");
        Type page=typeof(Page<>).MakeGenericType(entry);
        void Inject(int i,int bit,string name,int target)
        {
            var original=generator.DefineLabel();
            var done=generator.DefineLabel();
            var gate=CodeInstruction.LoadField(typeof(DfsStrip),nameof(mode)).MoveLabelsFrom(c[i]);
            c[i].labels.Add(original);
            c[target].labels.Add(done);
            var add=new List<CodeInstruction>{gate,new CodeInstruction(OpCodes.Ldc_I4,bit),
                new CodeInstruction(OpCodes.And),new CodeInstruction(OpCodes.Brfalse,original)};
            void Field(string field,bool address=false)
            {
                add.Add(new CodeInstruction(OpCodes.Ldarg_0));
                add.Add(CodeInstruction.LoadField(typeof(Manager),field,address));
            }
            var queue=typeof(Queueue<>).MakeGenericType(entry);
            if(bit==1) Field("m_dfsStack");
            foreach(string field in new[]{"m_array","m_count","m_tail"})
            {
                Field("m_dfsStack");
                add.Add(CodeInstruction.LoadField(queue,field,bit==1 || field!="m_array"));
            }
            Field("m_activeUFs");
            Field("m_dfsActiveCapability");
            add.Add(new CodeInstruction(OpCodes.Ldelem_Ref));
            Field("m_dfsGeneration");
            if(bit==1)
            {
                add.Add(c[298].Clone());
                add.Add(CodeInstruction.LoadField(typeof(Node),"m_neighbors",true));
                add.Add(c[323].Clone());
                add.Add(new CodeInstruction(OpCodes.Ldarg_1));
            }
            else
            {
                Field("m_dirtyChunks",true);
                Field("m_capabilityCount");
            }
            add.Add(new CodeInstruction(OpCodes.Call,AccessTools.DeclaredMethod(page,name)));
            if(bit==1) add.Add(new CodeInstruction(OpCodes.Br,done));
            c.InsertRange(i,add);
        }
        // Bind the loop continuation before earlier inserts shift its offset.
        var end=c[375];
        Inject(298,1,"Neighbors",347);
        // Only check the tail after a real duplicate. Following any
        // fresh push, the top of the stack is unvisited by construction.
        Inject(172,2,"Trim",c.IndexOf(end));
        return c;
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Manager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        var queue=typeof(Queueue<>).MakeGenericType(entry);
        var dfs=AccessTools.DeclaredMethod(typeof(Manager),"continueDfs");
        if(dfs.GetMethodBody()?.GetILAsByteArray()?.Length!=1379 ||
           Harmony.GetPatchInfo(dfs)?.Transpilers.Count>0 ||
           AccessTools.DeclaredMethod(queue,"incVersion").GetMethodBody()?.GetILAsByteArray()?.Length!=1) return;
        foreach(var (type,name) in new[]{(typeof(Node),"get_CurrentNeighbors"),(typeof(Node),"get_IsDestroyed"),
            (typeof(Node),"get_ComponentGeneration"),(typeof(Node),"get_ComponentId"),
            (typeof(Manager),"getEncodedIndex"),(typeof(BitMap),"IsSet"),(queue,"PopLast"),
            (queue,"moveBack"),(queue,"moveNext"),(queue,"Enqueue"),(queue,"incVersion")})
            if(Harmony.GetPatchInfo(AccessTools.DeclaredMethod(type,name))?.Owners.Count>0) return;
        foreach(string name in new[]{"Union","FindRoot"})
        {
            var p=Harmony.GetPatchInfo(AccessTools.DeclaredMethod(uf,name));
            if(p!=null && (p.Prefixes.Count+p.Postfixes.Count+p.Finalizers.Count!=0 ||
               p.Transpilers.Any(x=>x.PatchMethod.DeclaringType!=typeof(ConnectivityWave)))) return;
        }
        if(AccessTools.GetDeclaredMethods(AccessTools.Inner(uf,"Entry")).Any(m=>Harmony.GetPatchInfo(m)?.Owners.Count>0) ||
           Harmony.GetPatchInfo(AccessTools.Constructor(entry,new[]{typeof(Node),typeof(Tile2iSlim),typeof(int)}))?.Owners.Count>0) return;
        self=BindRoot();
        union=BindUnion();
        h.Patch(dfs,transpiler:new HarmonyMethod(typeof(DfsStrip),nameof(Use)));
        available=3;
    }
}
