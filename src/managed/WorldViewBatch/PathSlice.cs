using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Node=Mafi.Core.PathFinding.VehiclePfNode;
using Edge=Mafi.Core.PathFinding.VehiclePfNode.Edge;
using Edges=Mafi.Collections.ReadonlyCollections.ReadOnlyArraySlice<Mafi.Core.PathFinding.VehiclePfNode.Edge>;

namespace CoISimProfiler;

// Compact the existing ordered edge traversal in PathStrip.Walk. This
// rewrites our code, never the game's heap logic or the lazy graph query.
// Read Node and Distance by reference from the live slice. Never copy the
// crossing segment geometry and direction which are unused during A*.
internal static class PathSlice
{
    private static int available,mode,pages,edges;
    internal static void Select(int choice)
    {
        if((uint)choice>1) throw new ArgumentOutOfRangeException(nameof(choice));
        mode=choice&available;
        BeginWindow();
    }
    internal static void BeginWindow()=>pages=edges=0;
    internal static void Reset(){ available=0; Select(0); }
    internal static string Report()=>FormattableString.Invariant(
        $"pe_cap={available} pe_mode={mode} pe_pages={pages} pe_edges={edges}");
    private static IEnumerable<CodeInstruction> Slice(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=277 || (c[40].operand as MethodInfo)?.Name!="GetAllValidNeighbors" ||
           c[56].opcode!=OpCodes.Ldc_I4_0 || (c[61].operand as MethodInfo)?.Name!="get_Item" ||
           (c[64].operand as FieldInfo)?.Name!="Node" || (c[68].operand as FieldInfo)?.Name!="Distance" ||
           (c[126].operand as MethodInfo)?.Name!="TrySetParent" || (c[136].operand as MethodInfo)?.Name!="TrySetParent" ||
           (c[167].operand as MethodInfo)?.Name!="SetIsVisited" || (c[189].operand as MethodInfo)?.Name!="get_Length" ||
           c[190].opcode!=OpCodes.Blt || c[191].opcode!=OpCodes.Ldarg_0 ||
           c.Skip(56).Take(135).Any(x=>x.blocks.Count!=0)) throw new NotSupportedException("A* edge layout");
        var src=generator.DeclareLocal(typeof(Edge[]));
        var begin=generator.DeclareLocal(typeof(int));
        var n=generator.DeclareLocal(typeof(int));
        var edge=generator.DeclareLocal(typeof(Edge).MakeByRefType());
        var depth=generator.DeclareLocal(typeof(int));
        var parent=generator.DeclareLocal(typeof(Option<Node>));
        var old=generator.DefineLabel();
        var done=generator.DefineLabel();
        var labels=new Dictionary<Label,Label>();
        for(int i=56;i<=190;i++)
            foreach(var l in c[i].labels) labels.Add(l,generator.DefineLabel());
        var add=new List<CodeInstruction>();
        void Put(CodeInstruction instruction)=>add.Add(instruction);
        void Op(OpCode op)=>Put(new CodeInstruction(op));
        void L(LocalBuilder local)=>Put(new CodeInstruction(OpCodes.Ldloc,local));
        void S(LocalBuilder local)=>Put(new CodeInstruction(OpCodes.Stloc,local));
        void LoadField(string name)=>Put(CodeInstruction.LoadField(typeof(Node),name));
        void StoreField(string name)=>Put(CodeInstruction.StoreField(typeof(Node),name));
        void To()=>Put(c[72].Clone());
        void ReadSlice(string field,LocalBuilder local)
        {
            Put(c[59].Clone());
            Put(CodeInstruction.LoadField(typeof(Edges),field));
            S(local);
        }
        Put(CodeInstruction.LoadField(typeof(PathSlice),nameof(mode)));
        Put(new CodeInstruction(OpCodes.Brfalse,old));
        ReadSlice("m_array",src);
        ReadSlice("m_startIndex",begin);
        ReadSlice("m_count",n);
        Put(CodeInstruction.LoadField(typeof(PathSlice),nameof(pages)));
        Op(OpCodes.Ldc_I4_1);
        Op(OpCodes.Add);
        Put(CodeInstruction.StoreField(typeof(PathSlice),nameof(pages)));
        Put(CodeInstruction.LoadField(typeof(PathSlice),nameof(edges)));
        L(n);
        Op(OpCodes.Add);
        Put(CodeInstruction.StoreField(typeof(PathSlice),nameof(edges)));
        // There is no graph mutation, listener or virtual task during
        // this loop. A self-edge is already processed. Reuse these values.
        Op(OpCodes.Ldloc_0);
        Put(c[102].Clone());
        S(parent);
        Op(OpCodes.Ldloc_0);
        LoadField("m_pathLength");
        Op(OpCodes.Ldc_I4_1);
        Op(OpCodes.Add);
        S(depth);
        for(int i=56;i<=190;i++)
        {
            int first=add.Count,start=i;
            switch(i)
            {
                case 59:
                    L(src); L(begin); Put(c[60].Clone());
                    Op(OpCodes.Add);
                    Put(new CodeInstruction(OpCodes.Ldelema,typeof(Edge)));
                    S(edge); L(edge);
                    i=63;
                    break;
                case 67: L(edge); break;
                case 73: case 112: LoadField("<IsProcessed>k__BackingField"); break;
                case 76: LoadField("<IsVisited>k__BackingField"); break;
                case 79: LoadField("m_isVisitedFromStart"); break;
                case 84: case 116: LoadField("<CurrentCost>k__BackingField"); break;
                case 119: case 129:
                    To(); L(parent); StoreField("<ParentNodeOnPath>k__BackingField");
                    To(); Put(CodeInstruction.LoadField(typeof(Node),"<RoadConnectionToParent>k__BackingField",true));
                    Put(c[124].Clone());
                    To(); Put(c[121].Clone()); Put(c[122].Clone()); StoreField("<CurrentCost>k__BackingField");
                    To(); Op(OpCodes.Ldloc_1); StoreField("m_isVisitedFromStart");
                    To(); L(depth); StoreField("m_pathLength");
                    i+=8;
                    break;
                case 167:
                    Op(OpCodes.Ldc_I4_1);
                    StoreField("<IsVisited>k__BackingField");
                    break;
                case 188: L(n); i=189; break;
                default:
                    var x=c[i].Clone();
                    if(x.operand is Label label)
                    {
                        if(!labels.TryGetValue(label,out var dest)) throw new NotSupportedException("External edge jump");
                        x.operand=dest;
                        if(x.opcode==OpCodes.Br_S) x.opcode=OpCodes.Br;
                        if(x.opcode==OpCodes.Brfalse_S) x.opcode=OpCodes.Brfalse;
                        if(x.opcode==OpCodes.Brtrue_S) x.opcode=OpCodes.Brtrue;
                        if(x.opcode==OpCodes.Beq_S) x.opcode=OpCodes.Beq;
                    }
                    Put(x);
                    break;
            }
            foreach(var l in c[start].labels) add[first].labels.Add(labels[l]);
            for(int j=start+1;j<=i;j++)
                if(c[j].labels.Count!=0) throw new NotSupportedException("Split edge jump");
        }
        Put(new CodeInstruction(OpCodes.Br,done));
        c[56].labels.Add(old);
        c[191].labels.Add(done);
        c.InsertRange(56,add);
        return c;
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Node).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        var walk=AccessTools.DeclaredMethod(typeof(PathStrip),"Walk");
        if(walk.GetMethodBody()?.GetILAsByteArray()?.Length!=676 || Harmony.GetPatchInfo(walk)?.Owners.Count>0) return;
        foreach(string name in new[]{"get_IsProcessed","get_IsVisited","get_IsVisitedFromStart","get_CurrentCost",
            "set_ParentNodeOnPath","set_RoadConnectionToParent","set_CurrentCost","set_IsVisited",
            "get_PathLength","SetIsVisited","TrySetParent"})
        {
            var m=AccessTools.DeclaredMethod(typeof(Node),name);
            if(m==null || Harmony.GetPatchInfo(m)?.Owners.Count>0) return;
        }
        foreach(string name in new[]{"get_Item","get_Length"})
            if(Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(Edges),name))?.Owners.Count>0) return;
        h.Patch(walk,transpiler:new HarmonyMethod(typeof(PathSlice),nameof(Slice)));
        available=1;
    }
}
