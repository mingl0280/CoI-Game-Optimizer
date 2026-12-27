using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Grid=Mafi.Core.PathFinding.ClearancePathabilityProvider;
using Cap=Mafi.Core.PathFinding.ClearancePathabilityProvider.CapabilityChunkData;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Node=Mafi.Core.PathFinding.VehiclePfNode;

namespace CoISimProfiler;

// b640. Fuse each neighboring chunk's lookup and validation at the point
// of use. No persistent graph cache, no changed order across the four
// eager/lazy sides. A dirty or missing side still calls both game methods.
internal static class PathGate
{
    private static int available,mode,clean,slow;
    internal static void BeginWindow()=>clean=slow=0;
    internal static void Select(int n)
    {
        if((uint)n>1) throw new ArgumentOutOfRangeException(nameof(n));
        mode=available&n;
        BeginWindow();
    }
    internal static string Report()=>FormattableString.Invariant(
        $"pg_cap={available} pg_mode={mode} pg_clean={clean} pg_stock={slow}");
    internal static void Reset(){ available=0; Select(0); }
    private static IEnumerable<CodeInstruction> Side(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        var chunk=generator.DeclareLocal(typeof(Chunk));
        var k=generator.DeclareLocal(typeof(int));
        var entries=generator.DeclareLocal(typeof(Option<Cap>[]));
        var data=generator.DeclareLocal(typeof(Cap));
        var get=AccessTools.DeclaredMethod(typeof(Chunk),"GetOrCreatePfData");
        var validate=AccessTools.DeclaredMethod(typeof(Cap),"EnsureNotDirtyIfNoNodesVisited");
        int sites=0;
        for(int i=c.Count-3;i>=0;i--)
        {
            if(!c[i].Calls(get) || !c[i+1].Calls(validate)) continue;
            if(c[i].blocks.Count!=0 || c[i+1].blocks.Count+c[i+1].labels.Count!=0)
                throw new NotSupportedException("Path boundary shape");
            var skip=generator.DefineLabel();
            var native=generator.DefineLabel();
            var full=generator.DefineLabel();
            c[i].labels.Add(native);
            c[i+2].labels.Add(skip);
            // Keep both call operands on the stack while mode is off.
            // On a failed test, restore these operands before the call.
            var add=new List<CodeInstruction>{
                CodeInstruction.LoadField(typeof(PathGate),nameof(mode)),new CodeInstruction(OpCodes.Brfalse,native),
                new CodeInstruction(OpCodes.Stloc,k),new CodeInstruction(OpCodes.Stloc,chunk),
                new CodeInstruction(OpCodes.Ldloc,chunk),CodeInstruction.LoadField(typeof(Chunk),"Parent"),
                CodeInstruction.LoadField(typeof(Grid),"m_nonDetScopeDepth"),new CodeInstruction(OpCodes.Brtrue,full),
                new CodeInstruction(OpCodes.Ldloc,chunk),CodeInstruction.LoadField(typeof(Chunk),"m_simEnsuredAllNeighbors"),
                new CodeInstruction(OpCodes.Brfalse,full),
                new CodeInstruction(OpCodes.Ldloc,chunk),CodeInstruction.LoadField(typeof(Chunk),"<AllNeighborsEnsured>k__BackingField"),
                new CodeInstruction(OpCodes.Brfalse,full),
                new CodeInstruction(OpCodes.Ldloc,chunk),
                new CodeInstruction(OpCodes.Call,AccessTools.DeclaredPropertyGetter(typeof(Chunk),"IsDirty")),
                new CodeInstruction(OpCodes.Brtrue,full),
                new CodeInstruction(OpCodes.Ldloc,chunk),CodeInstruction.LoadField(typeof(Chunk),"m_pfData"),
                new CodeInstruction(OpCodes.Stloc,entries),
                new CodeInstruction(OpCodes.Ldloc,k),new CodeInstruction(OpCodes.Ldloc,entries),new CodeInstruction(OpCodes.Ldlen),
                new CodeInstruction(OpCodes.Conv_I4),new CodeInstruction(OpCodes.Bge_Un,full),
                new CodeInstruction(OpCodes.Ldloc,entries),new CodeInstruction(OpCodes.Ldloc,k),
                new CodeInstruction(OpCodes.Ldelema,typeof(Option<Cap>)),CodeInstruction.LoadField(typeof(Option<Cap>),"Value"),
                new CodeInstruction(OpCodes.Stloc,data),new CodeInstruction(OpCodes.Ldloc,data),new CodeInstruction(OpCodes.Brfalse,full),
                new CodeInstruction(OpCodes.Ldloc,data),CodeInstruction.LoadField(typeof(Cap),"Parent"),
                new CodeInstruction(OpCodes.Ldloc,chunk),new CodeInstruction(OpCodes.Bne_Un,full),
                new CodeInstruction(OpCodes.Ldloc,data),CodeInstruction.LoadField(typeof(Cap),"<IsDirty>k__BackingField"),
                new CodeInstruction(OpCodes.Brtrue,full),
                CodeInstruction.LoadField(typeof(PathGate),nameof(clean)),new CodeInstruction(OpCodes.Ldc_I4_1),
                new CodeInstruction(OpCodes.Add),CodeInstruction.StoreField(typeof(PathGate),nameof(clean)),
                new CodeInstruction(OpCodes.Br,skip),
                CodeInstruction.LoadField(typeof(PathGate),nameof(slow)).WithLabels(full),new CodeInstruction(OpCodes.Ldc_I4_1),
                new CodeInstruction(OpCodes.Add),CodeInstruction.StoreField(typeof(PathGate),nameof(slow)),
                new CodeInstruction(OpCodes.Ldloc,chunk),new CodeInstruction(OpCodes.Ldloc,k)
            };
            c.InsertRange(i,add);
            ++sites;
        }
        if(sites!=4) throw new NotSupportedException("Path sides");
        return c;
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Grid).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        foreach(var (t,name,size) in new (Type,string,int)[]{
            (typeof(Chunk),"GetOrCreatePfData",99),(typeof(Chunk),"EnsureAllNeighbors",273),
            (typeof(Chunk),"get_IsDirty",25),(typeof(Chunk),"get_AllNeighborsEnsured",7),
            (typeof(Cap),"EnsureNotDirtyIfNoNodesVisited",90),(typeof(Cap),"get_IsDirty",7),
            (typeof(Grid),"assertIsDeterministicPfDataMutation",25)})
        {
            var m=AccessTools.DeclaredMethod(t,name);
            if(m?.GetMethodBody()?.GetILAsByteArray()?.Length!=size ||
               Harmony.GetPatchInfo(m)?.Owners.Count>0) return;
        }
        var target=AccessTools.DeclaredMethod(typeof(Node),"EnsureAllPfNeighbors");
        var p=Harmony.GetPatchInfo(target);
        if(target.GetMethodBody()?.GetILAsByteArray()?.Length!=199 || p!=null &&
           (p.Prefixes.Count+p.Postfixes.Count+p.InnerPrefixes.Count+p.InnerPostfixes.Count+p.Finalizers.Count!=0 ||
            p.Transpilers.Any(x=>x.PatchMethod.DeclaringType!=typeof(GraphWave) &&
                x.PatchMethod.DeclaringType?.FullName!="CoISimProfiler.NeighborIndex"))) return;
        h.Patch(target,transpiler:new HarmonyMethod(typeof(PathGate),nameof(Side)){priority=Priority.Last});
        available=1;
    }
}
