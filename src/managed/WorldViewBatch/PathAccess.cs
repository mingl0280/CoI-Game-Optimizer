using System;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Grid=Mafi.Core.PathFinding.ClearancePathabilityProvider;
using Cap=Mafi.Core.PathFinding.ClearancePathabilityProvider.CapabilityChunkData;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Node=Mafi.Core.PathFinding.VehiclePfNode;
using Edge=Mafi.Core.PathFinding.VehiclePfNode.Edge;

namespace CoISimProfiler;

// b640. Keep the deterministic scope check, adoption, counter updates,
// neighbor expansion and every dirty path. Specialize the clean part of
// node acquisition and read the first matching edge without copying each
// intervening line segment or advancing an enumerator over that geometry.
internal static class PathAccess
{
    private static int available,mode,clean,dirty,edges,steps,seed,goals,groups;
    private static long seedTime,goalTime,groupTime;
    internal static void BeginWindow()
    {
        clean=dirty=edges=steps=seed=goals=groups=0;
        seedTime=goalTime=groupTime=0;
    }
    internal static void Select(int requested)
    {
        if((uint)requested>3) throw new ArgumentOutOfRangeException(nameof(requested));
        mode=available&requested;
        BeginWindow();
    }
    internal static void Reset(){ available=0; Select(0); }
    private static double Ms(long t)=>t*1000.0/Stopwatch.Frequency;
    internal static string Report()=>FormattableString.Invariant(
        $"pa_cap={available} pa_mode={mode} pa_clean={clean} pa_fallback={dirty} pa_edges={edges} pa_steps={steps} pa_seed={seed} pa_goals={goals} pa_groups={groups} pa_seed_ms={Ms(seedTime):F4} pa_goals_ms={Ms(goalTime):F4} pa_groups_ms={Ms(groupTime):F4}");
    private static Cap? Ready(Grid grid,Chunk c,int k,bool sim,Option<Cap>[] list)
    {
        if(sim && c.AllNeighborsEnsured && !c.IsDirty && ReferenceEquals(c.Parent,grid) &&
           (uint)k<(uint)list.Length && list[k].ValueOrNull is Cap cap && !cap.IsDirty)
        {
            ++clean;
            return cap;
        }
        ++dirty;
        return null;
    }
    private static IEnumerable<CodeInstruction> Nodes(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=22 || (c[12].operand as MethodInfo)?.Name!="GetOrCreateChunkAt" ||
           (c[14].operand as MethodInfo)?.Name!="GetOrCreatePfData" ||
           (c[17].operand as MethodInfo)?.Name!="EnsureNotDirtyIfNoNodesVisited" ||
           (c[20].operand as MethodInfo)?.Name!="GetNodeAndEnsurePfNeighbors") throw new NotSupportedException("Path lookup");
        var chunk=generator.DeclareLocal(typeof(Chunk));
        var slow=generator.DefineLabel();
        var hit=generator.DefineLabel();
        c[18].labels.Add(hit);
        c.InsertRange(13,new[]{
            new CodeInstruction(OpCodes.Stloc,chunk),
            CodeInstruction.LoadField(typeof(PathAccess),nameof(mode)),new CodeInstruction(OpCodes.Ldc_I4_1),
            new CodeInstruction(OpCodes.And),new CodeInstruction(OpCodes.Brfalse,slow),
            new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.LoadField(typeof(Grid),"m_nonDetScopeDepth"),
            new CodeInstruction(OpCodes.Brtrue,slow),
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldloc,chunk),
            new CodeInstruction(OpCodes.Ldarg_2),new CodeInstruction(OpCodes.Ldloc,chunk),
            CodeInstruction.LoadField(typeof(Chunk),"m_simEnsuredAllNeighbors"),new CodeInstruction(OpCodes.Ldloc,chunk),
            CodeInstruction.LoadField(typeof(Chunk),"m_pfData"),CodeInstruction.Call(typeof(PathAccess),nameof(Ready)),
            new CodeInstruction(OpCodes.Stloc_1),new CodeInstruction(OpCodes.Ldloc_1),new CodeInstruction(OpCodes.Brtrue,hit),
            new CodeInstruction(OpCodes.Ldloc,chunk).WithLabels(slow)
        });
        return c;
    }
    private static bool Find(ref LystStruct<Edge> list,Node target,out Edge result)
    {
        var a=list.GetBackingArray();
        for(int i=0;i<list.Count;i++)
            if(ReferenceEquals(a[i].Node,target))
            {
                result=a[i];
                ++edges;
                steps+=i+1;
                return true;
            }
        result=default;
        return false;
    }
    private static IEnumerable<CodeInstruction> Edges(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=23 || (c[1].operand as FieldInfo)?.Name!="m_neighbors" ||
           c[11].opcode!=OpCodes.Bne_Un) throw new NotSupportedException("Path edge query");
        var r=generator.DeclareLocal(typeof(Edge));
        var stock=generator.DefineLabel();
        c[0].labels.Add(stock);
        c.InsertRange(0,new[]{
            CodeInstruction.LoadField(typeof(PathAccess),nameof(mode)),new CodeInstruction(OpCodes.Ldc_I4_2),
            new CodeInstruction(OpCodes.And),new CodeInstruction(OpCodes.Brfalse,stock),
            c[0].Clone(),c[1].Clone(),new CodeInstruction(OpCodes.Ldarg_1),new CodeInstruction(OpCodes.Ldloca,r),
            CodeInstruction.Call(typeof(PathAccess),nameof(Find)),new CodeInstruction(OpCodes.Brfalse,stock),
            new CodeInstruction(OpCodes.Ldloc,r),new CodeInstruction(OpCodes.Ret)
        });
        return c;
    }
    // pa_goals is inside pa_seed. pa_groups covers both starts and ends.
    private static void Start(out long __state)=>__state=Stopwatch.GetTimestamp();
    private static void EndSeed(long __state){ seedTime+=Stopwatch.GetTimestamp()-__state; ++seed; }
    private static void EndGoal(long __state){ goalTime+=Stopwatch.GetTimestamp()-__state; ++goals; }
    private static void EndGroup(long __state){ groupTime+=Stopwatch.GetTimestamp()-__state; ++groups; }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Node).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        bool Stock(Type type,string name,int len)
        {
            var method=AccessTools.DeclaredMethod(type,name);
            return method?.GetMethodBody()?.GetILAsByteArray()?.Length==len && !(Harmony.GetPatchInfo(method)?.Owners.Count>0);
        }
        if(Stock(typeof(Grid),"GetOrCreatePfNodeAt",55) && Stock(typeof(Grid),"assertIsDeterministicPfDataMutation",25) &&
           Stock(typeof(Chunk),"GetOrCreatePfData",99) && Stock(typeof(Chunk),"EnsureAllNeighbors",273) &&
           Stock(typeof(Chunk),"get_AllNeighborsEnsured",7) && Stock(typeof(Chunk),"get_IsDirty",25) &&
           Stock(typeof(Cap),"get_IsDirty",7) && Stock(typeof(Cap),"EnsureNotDirtyIfNoNodesVisited",90))
        {
            h.Patch(AccessTools.DeclaredMethod(typeof(Grid),"GetOrCreatePfNodeAt"),
                transpiler:new HarmonyMethod(typeof(PathAccess),nameof(Nodes)));
            available|=1;
        }
        if(Stock(typeof(Node),"GetEdgeTo",71))
        {
            h.Patch(AccessTools.DeclaredMethod(typeof(Node),"GetEdgeTo"),
                transpiler:new HarmonyMethod(typeof(PathAccess),nameof(Edges)));
            available|=2;
        }
        foreach(var (cls,method,size,hook) in new (string,string,int,string)[]{
            ("VehiclePathFindingTask","InitializeStartAndGoals",704,nameof(EndSeed)),
            ("Goals.VehicleGoalBase","GetGoalTiles",81,nameof(EndGoal)),
            ("VehiclePathFinder","getNodes",120,nameof(EndGroup))})
        {
            var type=typeof(Node).Assembly.GetType("Mafi.Core.PathFinding."+cls);
            if(type!=null && Stock(type,method,size))
                h.Patch(AccessTools.DeclaredMethod(type,method),prefix:new HarmonyMethod(typeof(PathAccess),nameof(Start)),
                    postfix:new HarmonyMethod(typeof(PathAccess),hook));
        }
    }
}
