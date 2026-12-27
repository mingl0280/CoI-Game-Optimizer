using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Buildings.Forestry;
using Mafi.Core.Entities;
using Mafi.Core.Terrain.Trees;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.TreeHarvesters;

namespace CoISimProfiler;

// b640. The game owns zone masks, reachability, selected-tree priority,
// reservation checks and every tie-break. The index is only an ordered
// projection of chunks whose selected count may be positive.
internal static class Canopy
{
    private static readonly Type Self=typeof(Canopy),Manager=typeof(TreesManager),Tower=typeof(ForestryTower),
        Group=Nested("TreesGroup"),Chunk=Nested("TreesChunkData"),Item=Nested("ITreesChunk");
    private static Type Nested(string name)=>typeof(TreesManager).GetNestedType(name,BindingFlags.Public|BindingFlags.NonPublic)
        ??throw new MissingMemberException(name);
    private static MethodInfo Method(Type t,string n)=>AccessTools.DeclaredMethod(t,n)??throw new MissingMethodException(t.Name,n);
    private static FieldInfo Field(Type t,string n)=>AccessTools.Field(t,n)??throw new MissingFieldException(t.Name,n);
    private static readonly Type Chunks=Field(Group,"m_chunks").FieldType;
    private static Func<object,T> Reader<T>(Type owner,string name)
    {
        var field=Field(owner,name);
        if(!typeof(T).IsAssignableFrom(field.FieldType)||field.IsStatic||field.FieldType.IsValueType!=typeof(T).IsValueType)
            throw new NotSupportedException("Canopy field "+field);
        var dm=new DynamicMethod("Canopy_"+name,typeof(T),new[]{typeof(object)},Self,true);
        var il=dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Castclass,owner);il.Emit(OpCodes.Ldfld,field);il.Emit(OpCodes.Ret);
        return (Func<object,T>)dm.CreateDelegate(typeof(Func<object,T>));
    }
    private static readonly Func<object,object> Table=Reader<object>(Group,"m_chunks");
    private static readonly Func<object,int> Total=Reader<int>(Group,"<SelectedCount>k__BackingField");
    private static readonly Func<object,int> Revision=Reader<int>(Chunks,"m_version");
    private static readonly Func<object,Set<TreeId>> Selected=Reader<Set<TreeId>>(Chunk,"TreesSelectedToHarvest");
    private static int cap,mode,checks,mismatch,queries,rebuild,oversized,projections,unassigned;
    private static long visited,returned,skipped,growth;
    private static object? index;
    private static int owner;
    private sealed class Sparse<T> where T:class
    {
        internal readonly T[] Rows;
        internal readonly object Source,Storage;
        internal readonly int Version,Size;
        internal Sparse(object source,object storage,int version,List<T> rows,int n)
        {Source=source;Storage=storage;Version=version;Rows=rows.ToArray();Size=n;}
        internal bool Complete(int total)
        {
            // The backing table has the same keys and values. Positive
            // counts outside this subset are impossible when the sums match.
            long sum=0;
            for(int i=0;i<Rows.Length;i++)sum+=Selected(Rows[i]).Count;
            return sum==total;
        }
        internal bool Verify(IEnumerable<T> raw)
        {
            ++checks;
            int n=0,i=0;
            foreach(var row in raw)
            {
                ++n;
                if(i<Rows.Length&&ReferenceEquals(row,Rows[i])){++i;continue;}
                if(Selected(row).Count!=0)return false;
            }
            return i==Rows.Length&&n==Size;
        }
    }
    private static IEnumerable<T> Project<T>(IEnumerable<T> raw,object source) where T:class
    {
        if((mode&1)==0||mismatch!=0)return raw;
        int thread=Thread.CurrentThread.ManagedThreadId;
        if(owner==0)Interlocked.CompareExchange(ref owner,thread,0);
        if(owner!=thread||source.GetType()!=Group)return raw;
        ++queries;
        object storage=Table(source);
        int revision=Revision(storage),total=Total(source);
        if(total<=0)return raw;
        var sparse=index as Sparse<T>;
        if(sparse==null||!ReferenceEquals(sparse.Source,source)||!ReferenceEquals(sparse.Storage,storage)||
           sparse.Version!=revision||!sparse.Complete(total))
        {
            var current=new List<T>();int n=0;long sum=0;
            foreach(var chunk in raw)
            {
                ++n;
                if(chunk==null||chunk.GetType()!=Chunk)return raw;
                int count=Selected(chunk).Count;
                if(count<=0)continue;
                sum+=count;current.Add(chunk);
            }
            ++rebuild;
            if(sum!=total||revision!=Revision(storage)||!ReferenceEquals(Table(source),storage))
            {++unassigned;index=null;return raw;}
            sparse=new Sparse<T>(source,storage,revision,current,n);index=sparse;
        }
        visited+=sparse.Size;
        if((queries&63)==1&&!sparse.Verify(raw))
        {++mismatch;index=null;return raw;}
        if(sparse.Rows.Length*3L>2L*sparse.Size)++oversized;
        ++projections;returned+=sparse.Rows.Length;
        return sparse.Rows;
    }

    private static bool CullChunks(object? excluded)=>
        (mode&2)!=0&&mismatch==0&&(excluded==null||excluded.GetType()==typeof(Set<Chunk2i>));
    private static bool CullTower(object? manager)=>(mode&4)!=0&&mismatch==0&&manager?.GetType()==Manager;

    // Reuse the exact distance sequence from the game. Compare strictly,
    // leaving equal-distance tie resolution and candidate selection intact.
    private static IEnumerable<CodeInstruction> FindChunks(IEnumerable<CodeInstruction> instructions,ILGenerator g)
    {
        var c=instructions.ToList();
        if(c.Count!=249||!c[35].Calls(Method(Group,"get_Chunks"))||c[48].opcode!=OpCodes.Ble||
           c[75].opcode!=OpCodes.Ldloc_S||c[84].opcode!=OpCodes.Stloc_S||c[86].opcode!=OpCodes.Ldloc_S||
           !c[106].labels.Contains((Label)c[48].operand)||c[80].blocks.Count!=0)
            throw new NotSupportedException("Canopy chunk loop");
        var flag=g.DeclareLocal(typeof(bool));
        var check=g.DefineLabel();c[49].labels.Add(check);
        var probe=new List<CodeInstruction>{new CodeInstruction(OpCodes.Ldloc,flag),new CodeInstruction(OpCodes.Brfalse,check)};
        for(int i=75;i<84;++i)probe.Add(new CodeInstruction(c[i].opcode,c[i].operand));
        probe.Add(new CodeInstruction(c[86].opcode,c[86].operand));
        probe.Add(new CodeInstruction(OpCodes.Bgt,c[48].operand));
        c.InsertRange(49,probe);
        c.InsertRange(36,new[]{new CodeInstruction(OpCodes.Ldloc_0),new CodeInstruction(OpCodes.Call,
            Method(Self,nameof(Project)).MakeGenericMethod(Item))});
        c.InsertRange(0,new[]{new CodeInstruction(OpCodes.Ldarg_S,(byte)4),CodeInstruction.Call(Self,nameof(CullChunks)),
            new CodeInstruction(OpCodes.Stloc,flag)});
        return c;
    }
    private static IEnumerable<CodeInstruction> FindTower(IEnumerable<CodeInstruction> instructions,ILGenerator g)
    {
        var c=instructions.ToList();
        if(c.Count!=104||c[34].opcode!=OpCodes.Ldarg_0||c[39].opcode!=OpCodes.Ldloc_S||
           c[45].opcode!=OpCodes.Ldloc_S||c[52].opcode!=OpCodes.Brtrue||!c[87].labels.Contains((Label)c[52].operand))
            throw new NotSupportedException("Canopy tower loop");
        var flag=g.DeclareLocal(typeof(bool));
        var keep=g.DefineLabel();c[34].labels.Add(keep);
        // A selected incumbent always wins over every unselected tree.
        // A further selected tree cannot win against it either.
        c.InsertRange(34,new[]{new CodeInstruction(OpCodes.Ldloc,flag),new CodeInstruction(OpCodes.Brfalse,keep),
            new CodeInstruction(OpCodes.Ldloc,c[39].operand),new CodeInstruction(OpCodes.Ldloc,c[45].operand),
            new CodeInstruction(OpCodes.Ble,keep),CodeInstruction.Call(Self,nameof(FarTree)),
            new CodeInstruction(OpCodes.Br,c[52].operand)});
        c.InsertRange(0,new[]{new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldfld,Field(Tower,"m_treeManager")),
            CodeInstruction.Call(Self,nameof(CullTower)),new CodeInstruction(OpCodes.Stloc,flag)});
        return c;
    }
    private static void FarTree()=>++skipped;
    private static void Growth()=>++growth;

    // m_trees already contains this exact enumerated item. A successful
    // TryGetTreeAndSelected proves HasTree and supplies the data for the
    // stock growth test. On any miss, follow the original removal and
    // warning logic, including the distinct missing-group case.
    private static IEnumerable<CodeInstruction> TowerGrowth(IEnumerable<CodeInstruction> instructions,ILGenerator g)
    {
        var c=instructions.ToList();
        if(c.Count!=75||c[18].opcode!=OpCodes.Ldarg_0||c[21].opcode!=OpCodes.Callvirt||
           c[37].opcode!=OpCodes.Call||c[38].opcode!=OpCodes.Brfalse||!c[45].labels.Contains((Label)c[38].operand))
            throw new NotSupportedException("Canopy growth loop");
        var original=Method(Tower,"IsTreeReadyForHarvest");
        var src=PatchProcessor.GetOriginalInstructions(original,g);
        if(src.Count!=34||src[17].opcode!=OpCodes.Callvirt||src[25].opcode!=OpCodes.Ldloca_S||
           src[32].opcode!=OpCodes.Call||src[33].opcode!=OpCodes.Ret)
            throw new NotSupportedException("Canopy growth predicate");
        var stock=g.DefineLabel();var ready=g.DefineLabel();
        c[18].labels.Add(stock);c[39].labels.Add(ready);
        var data=g.DeclareLocal(typeof(TreeData));var selected=g.DeclareLocal(typeof(bool));
        var add=new List<CodeInstruction>();
        void Op(OpCode op,object? arg=null)=>add.Add(new CodeInstruction(op,arg));
        Op(OpCodes.Ldarg_0);Op(OpCodes.Ldfld,Field(Tower,"m_treeManager"));Op(OpCodes.Call,Method(Self,nameof(CullTower)));
        Op(OpCodes.Brfalse,stock);
        Op(OpCodes.Ldarg_0);Op(OpCodes.Call,src[1].operand);Op(OpCodes.Brfalse,stock);
        Op(OpCodes.Ldarg_0);Op(OpCodes.Ldfld,Field(Tower,"m_treeManager"));Op(OpCodes.Ldloc_1);
        Op(OpCodes.Ldloca,data);Op(OpCodes.Ldloca,selected);Op(OpCodes.Callvirt,src[17].operand);Op(OpCodes.Brfalse,stock);
        Op(OpCodes.Call,Method(Self,nameof(Growth)));
        Op(OpCodes.Ldloc,selected);Op(OpCodes.Brtrue,ready);
        Op(OpCodes.Ldloca,data);
        for(int i=26;i<33;++i)Op(src[i].opcode,src[i].operand);
        Op(OpCodes.Brfalse,c[38].operand);Op(OpCodes.Br,ready);
        c.InsertRange(18,add);
        return c;
    }

    private static readonly long[] ticks=new long[5];
    private static readonly int[] visits=new int[5];
    private static MethodBase[] targets=Array.Empty<MethodBase>();
    private static void Clock(out long __state)
    {
        __state=0;
    }
    private static void Finish(MethodBase __originalMethod,long __state)
    {
        if(__state==0)return;
        long elapsed=Stopwatch.GetTimestamp()-__state;
        int slot=Array.IndexOf(targets,__originalMethod);
        if(slot<0)return;
        ticks[slot]+=elapsed;++visits[slot];
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(Manager.Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b")||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))
            throw new NotSupportedException("Canopy b640 only");
        void Require(Type type,params string[] methods)
        {
            foreach(string name in methods)
            {
                var all=AccessTools.GetDeclaredMethods(type).Where(x=>x.Name==name).ToArray();
                if(all.Length==0||all.Any(x=>Harmony.GetPatchInfo(x)?.Owners.Count>0))
                    throw new NotSupportedException("Changed Canopy dependency "+type.Name+"."+name);
            }
        }
        Require(Group,"get_Chunks","get_SelectedCount","set_SelectedCount","AddTree","RemoveTree","addToHarvestInternal",
            "removeFromHarvestInternal","RemoveChunk","IsTreeSelected");
        Require(typeof(Set<TreeId>),"get_Count","Contains");
        Require(typeof(Set<Chunk2i>),"Contains");
        Require(typeof(Dict<Chunk2i,ulong>),"TryGetValue");
        Require(Manager,"FindClosestNonTowerTreeForHarvestFor","IsTreeSelected","TryGetTreeAndSelected","HasTree");
        // AutoForestryDesignations owns the tower search in a loaded world.
        // Leave both tower methods and external job hooks entirely alone.
        bool towerFree=new[]{"FindClosestTreeForHarvestFor","updateTreeState","IsTreeReadyForHarvest"}
            .All(name=>!(Harmony.GetPatchInfo(Method(Tower,name))?.Owners.Count>0));
        cap=towerFree?7:3;
        Require(typeof(Entity),"get_IsEnabled");
        if(Method(Group,"get_Chunks").ReturnType!=typeof(IEnumerable<>).MakeGenericType(Item)||
           Method(Manager,"FindClosestNonTowerTreeForHarvestFor").GetMethodBody()?.GetILAsByteArray()?.Length!=769||
           Method(Tower,"FindClosestTreeForHarvestFor").GetMethodBody()?.GetILAsByteArray()?.Length!=338||
           Method(Tower,"updateTreeState").GetMethodBody()?.GetILAsByteArray()?.Length!=237)
            throw new NotSupportedException("Canopy layout");
        targets=new MethodBase[]{Method(Manager,"FindClosestNonTowerTreeForHarvestFor"),
            Method(Tower,"FindClosestTreeForHarvestFor"),Method(Tower,"updateTreeState"),
            Method(typeof(TreeHarvesterJobProvider),"TryGetJobFor"),Method(typeof(TreeHarvestingJob),"DoJobInternal")};
        for(int i=0;i<targets.Length;++i)
        {
            if((!towerFree && (i==1 || i==2)) || (i>=3 && Harmony.GetPatchInfo(targets[i])?.Owners.Count>0)) continue;
            var patch=i==0?nameof(FindChunks):i==1?nameof(FindTower):i==2?nameof(TowerGrowth):null;
            if(patch!=null)h.Patch(targets[i],transpiler:new HarmonyMethod(Self,patch));
        }
    }
    internal static void Reset()
    {
        cap=0;Select(0);owner=mismatch=0;index=null;targets=Array.Empty<MethodBase>();
    }
    internal static void Select(int flags)
    {
        if((uint)flags>7)throw new ArgumentOutOfRangeException(nameof(flags));
        mode=flags&cap;checks=queries=rebuild=oversized=projections=unassigned=0;
        visited=returned=skipped=growth=0;
        Array.Clear(visits,0,visits.Length);Array.Clear(ticks,0,ticks.Length);
    }
    internal static string Report()
    {
        string Head(int i,string k)=>FormattableString.Invariant($" ch_{k}_n={visits[i]} ch_{k}_ms={ticks[i]*1000.0/Stopwatch.Frequency:F5}");
        return $"ch_cap={cap} ch_mode={mode} ch_queries={queries} ch_rebuild={rebuild} ch_dense={oversized} ch_map={visited} ch_kept={returned} "+
            $"ch_project={projections} ch_off={unassigned} ch_check={checks} ch_diff={mismatch} ch_skip={skipped} ch_grow={growth}"+
            Head(0,"chunks")+Head(1,"tower")+Head(2,"update")+Head(3,"provider")+Head(4,"job");
    }
}
