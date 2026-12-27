using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Node=Mafi.Core.PathFinding.VehiclePfNode;

namespace CoISimProfiler;

// Exact b640 union-by-rank fast paths. Only return early when the two
// native path-halving operations have no per-entry changes to commit.
// Distinct roots join in native argument order, including the rank tie.
internal static class ConnectivityWave
{
    private static readonly Type uf=typeof(Node).Assembly.GetType("Mafi.Core.PathFinding.UnionFind",true)!;
    private static readonly Type cm=typeof(Node).Assembly.GetType("Mafi.Core.PathFinding.VehiclesConnectivityManager",true)!;
    private static int available,mode,thread,pairs,noop,joins,lookups,root,hops;
    private static readonly long[] timers=new long[5];
    internal static void BeginWindow()
    {
        thread=Environment.CurrentManagedThreadId;
        pairs=noop=joins=lookups=root=hops=0;
        Array.Clear(timers,0,timers.Length);
    }
    internal static void Select(int requested)
    {
        if((uint)requested>3) throw new ArgumentOutOfRangeException(nameof(requested));
        mode=requested&available;
        BeginWindow();
    }
    internal static void Reset(){available=0; Select(0);}
    internal static string Report()
    {
        double k=1000.0/Stopwatch.Frequency;
        return FormattableString.Invariant(
            $"cw_cap={available} cw_mode={mode} cw_pair={pairs} cw_noop={noop} cw_join={joins} cw_find={lookups} cw_root={root} cw_hop={hops} cw_dirty_ms={timers[0]*k:F4} cw_compact_ms={timers[1]*k:F4} cw_begin_ms={timers[2]*k:F4} cw_seed_ms={timers[3]*k:F4} cw_dfs_ms={timers[4]*k:F4}");
    }
    private static bool Merge(ref long left,ref long right,int i,int j)
    {
        if(thread!=Environment.CurrentManagedThreadId) return false;
        ++pairs;
        long a=left,b=right;
        if(a>=0 || b>=0) return false;
        int pa=unchecked((int)a),pb=unchecked((int)b);
        if(pa==pb && (pa==i || pa==j)) { ++noop; return true; }
        if(pa!=i || pb!=j) return false;
        int x=(int)(a>>32),y=(int)(b>>32);
        if(x==y && x==-1) return false;
        const long mask=-4294967296L;
        if(x<y) left=(a&mask)|(uint)j;
        else
        {
            right=(b&mask)|(uint)i;
            if(x==y) left=a+(1L<<32);
        }
        ++joins;
        return true;
    }
    private static int Candidate(long value,int id,int n)
    {
        if(thread!=Environment.CurrentManagedThreadId) return -1;
        ++lookups;
        int parent=unchecked((int)value);
        if(value>=0 || parent==id) { ++root; return id; }
        return (uint)parent<(uint)n?parent:-1;
    }
    private static bool Direct(long value,int parent)
    {
        if(value>=0 || unchecked((int)value)!=parent) return false;
        ++hops;
        return true;
    }

    private static IEnumerable<CodeInstruction> Fast(IEnumerable<CodeInstruction> instructions,ILGenerator generator,
        MethodBase __originalMethod)
    {
        bool union=__originalMethod.Name=="Union";
        var c=instructions.ToList();
        int i=union?20:9;
        if(c.Count!=(union?96:87) || c[i].opcode!=OpCodes.Ldarg_0 || c[i+1].opcode!=OpCodes.Ldflda ||
           (c[i+1].operand as FieldInfo)?.Name!="m_entries" || c[i].labels.Count==0)
            throw new NotSupportedException("UnionFind bounds");
        var store=(FieldInfo)c[i+1].operand;
        var list=AccessTools.DeclaredField(store.FieldType,"m_data");
        var data=AccessTools.DeclaredField(list.FieldType,"m_items");
        var type=data.FieldType.GetElementType()!;
        var bits=AccessTools.DeclaredField(type,"m_data");
        if(bits.FieldType!=typeof(long)) throw new NotSupportedException("UnionFind entry");
        var original=generator.DefineLabel();
        var gate=CodeInstruction.LoadField(typeof(ConnectivityWave),nameof(mode)).MoveLabelsFrom(c[i]);
        c[i].labels.Add(original);
        var add=new List<CodeInstruction>{gate,new CodeInstruction(union?OpCodes.Ldc_I4_1:OpCodes.Ldc_I4_2),
            new CodeInstruction(OpCodes.And),new CodeInstruction(OpCodes.Brfalse,original)};
        void Access(CodeInstruction index)
        {
            add.Add(c[i].Clone());
            add.Add(c[i+1].Clone());
            add.Add(new CodeInstruction(OpCodes.Ldflda,list));
            add.Add(new CodeInstruction(OpCodes.Ldfld,data));
            add.Add(index);
            add.Add(new CodeInstruction(OpCodes.Ldelema,type));
            add.Add(new CodeInstruction(union?OpCodes.Ldflda:OpCodes.Ldfld,bits));
        }
        Access(new CodeInstruction(OpCodes.Ldarg_1));
        if(union)
        {
            Access(new CodeInstruction(OpCodes.Ldarg_2));
            add.Add(new CodeInstruction(OpCodes.Ldarg_1));
            add.Add(new CodeInstruction(OpCodes.Ldarg_2));
            add.Add(CodeInstruction.Call(typeof(ConnectivityWave),nameof(Merge)));
            add.Add(new CodeInstruction(OpCodes.Brfalse,original));
        }
        else
        {
            var parent=generator.DeclareLocal(typeof(int));
            var answer=generator.DefineLabel();
            add.Add(new CodeInstruction(OpCodes.Ldarg_1));
            add.Add(new CodeInstruction(OpCodes.Ldloc_0));
            add.Add(CodeInstruction.Call(typeof(ConnectivityWave),nameof(Candidate)));
            add.Add(new CodeInstruction(OpCodes.Stloc,parent));
            add.Add(new CodeInstruction(OpCodes.Ldloc,parent));
            add.Add(new CodeInstruction(OpCodes.Ldc_I4_0));
            add.Add(new CodeInstruction(OpCodes.Blt,original));
            add.Add(new CodeInstruction(OpCodes.Ldloc,parent));
            add.Add(new CodeInstruction(OpCodes.Ldarg_1));
            add.Add(new CodeInstruction(OpCodes.Beq,answer));
            Access(new CodeInstruction(OpCodes.Ldloc,parent));
            add.Add(new CodeInstruction(OpCodes.Ldloc,parent));
            add.Add(CodeInstruction.Call(typeof(ConnectivityWave),nameof(Direct)));
            add.Add(new CodeInstruction(OpCodes.Brfalse,original));
            add.Add(new CodeInstruction(OpCodes.Ldloc,parent).WithLabels(answer));
        }
        add.Add(new CodeInstruction(OpCodes.Ret));
        c.InsertRange(i,add);
        return c;
    }
    private static void End(long start,int k)=>timers[k]+=Stopwatch.GetTimestamp()-start;
    private static IEnumerable<CodeInstruction> Probe(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        var watch=generator.DeclareLocal(typeof(long));
        if(c.Count!=84) throw new NotSupportedException("Connectivity phases");
        foreach(var (index,name,tag) in new[]{(62,"continueDfs",4),(49,"continueSeeding",3),
            (39,"beginDfs",2),(18,"continueCompaction",1),(12,"retryDeferredDirtyChunks",0)})
        {
            if((c[index].operand as MethodInfo)?.Name!=name) throw new NotSupportedException(name);
            c.InsertRange(index+1,new[]{new CodeInstruction(OpCodes.Ldloc,watch),new CodeInstruction(OpCodes.Ldc_I4,tag),
                CodeInstruction.Call(typeof(ConnectivityWave),nameof(End))});
            c.InsertRange(index,new[]{CodeInstruction.Call(typeof(Stopwatch),nameof(Stopwatch.GetTimestamp)),
                new CodeInstruction(OpCodes.Stloc,watch)});
        }
        return c;
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Node).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        var union=AccessTools.DeclaredMethod(uf,"Union");
        var root=AccessTools.DeclaredMethod(uf,"FindRoot");
        var entry=AccessTools.Inner(uf,"Entry");
        var update=AccessTools.DeclaredMethod(cm,"simUpdate");
        if(update.GetMethodBody()?.GetILAsByteArray()?.Length==241 && !(Harmony.GetPatchInfo(update)?.Transpilers.Count>0))
            h.Patch(update,transpiler:new HarmonyMethod(typeof(ConnectivityWave),nameof(Probe)));
        if(union.GetMethodBody()?.GetILAsByteArray()?.Length!=271 || root.GetMethodBody()?.GetILAsByteArray()?.Length!=221 ||
           AccessTools.GetDeclaredMethods(entry).Concat(new[]{union,root}).Any(m=>Harmony.GetPatchInfo(m)?.Owners.Count>0)) return;
        foreach(var m in new[]{root,union})
            h.Patch(m,transpiler:new HarmonyMethod(typeof(ConnectivityWave),nameof(Fast)));
        available=3;
    }
}
