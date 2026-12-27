using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Mafi;
using Grid=Mafi.Core.PathFinding.ClearancePathabilityProvider;
using Cap=Mafi.Core.PathFinding.ClearancePathabilityProvider.CapabilityChunkData;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Node=Mafi.Core.PathFinding.VehiclePfNode;

namespace CoISimProfiler;

// Index the verified, completely clean sides of each 8x8 capability cell.
// A hit skips the read-only prefix of a lookup. The graph and visit lists
// are always owned by the game, including deferred rebuilds under DFS.
internal static class NeighborIndex
{
    private struct Record { internal Chunk? Owner; internal ulong Sides; }
    private static readonly Record[] rows=new Record[65536];
    private static readonly AccessTools.FieldRef<Chunk,Option<Cap>[]> slots=
        AccessTools.FieldRefAccess<Chunk,Option<Cap>[]>("m_pfData");
    private static readonly AccessTools.FieldRef<Chunk,bool> ensured=
        AccessTools.FieldRefAccess<Chunk,bool>("m_simEnsuredAllNeighbors");
    private static bool available;
    private static int mode,ownerThread,blocked;
    private static int calls,hits,fills,misses,dirty,evicted,invalid;
    internal static void BeginWindow()=>calls=hits=fills=misses=dirty=evicted=invalid=0;
    internal static void Select(int option)
    {
        if((uint)option>2) throw new ArgumentOutOfRangeException(nameof(option));
        int next=available?option:0;
        if(next==0 || mode==0) Clear();
        mode=next;
        BeginWindow();
    }
    internal static void Reset()
    {
        available=false;
        blocked=0;
        Select(0);
    }
    private static void Clear()
    {
        Array.Clear(rows,0,rows.Length);
        ownerThread=0;
    }
    internal static string Report()=>FormattableString.Invariant(
        $"ni_mode={mode} ni_calls={calls} ni_hit={hits} ni_fill={fills} ni_miss={misses} ni_dirty={dirty} ni_evicted={evicted} ni_invalid={invalid} ni_blocked={blocked}");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Remove(Chunk? c)
    {
        if(c==null) return;
        ref var row=ref rows[c.ChunkIndex.Value&65535];
        if(!ReferenceEquals(c,row.Owner)) return;
        row=default;
        ++evicted;
    }

    // markPfDataDirty covers the normal mutation, even if the short
    // CapabilityChunkData.MarkDirty setter was inlined by the runtime.
    // DestroyPfDataAt also occurs separately during pathfinder reset.
    private static void Invalidate(Chunk __instance)
    {
        if(mode==0 || ownerThread==0) return;
        if(ownerThread!=Environment.CurrentManagedThreadId) { Volatile.Write(ref blocked,1); return; }
        ++dirty;
        Remove(__instance);
        Remove(__instance.MinusXNeighbor.ValueOrNull);
        Remove(__instance.MinusYNeighbor.ValueOrNull);
        Remove(__instance.PlusXNeighbor.ValueOrNull);
        Remove(__instance.PlusYNeighbor.ValueOrNull);
    }
    private static void Mark(Chunk ___Parent)=>Invalidate(___Parent);
    private static void NewLink(Chunk __0)=>Invalidate(__0);

    private static bool Known(Chunk home,Chunk? other,Chunk? reciprocal,int k)
    {
        if(other==null || !ReferenceEquals(home,reciprocal) || !ReferenceEquals(home.Parent,other.Parent) ||
           !other.AllNeighborsEnsured || !ensured(other) || other.IsDirty) return false;
        var list=slots(other);
        return (uint)k<(uint)list.Length && list[k].ValueOrNull is Cap cap && !cap.IsDirty;
    }
    private static bool Valid(Chunk c,int k,int wanted)
    {
        if(!c.AllNeighborsEnsured || !ensured(c)) return false;
        if((wanted&1)!=0)
        {
            var n=c.MinusXNeighbor.ValueOrNull;
            if(!Known(c,n,n?.PlusXNeighbor.ValueOrNull,k)) return false;
        }
        if((wanted&2)!=0)
        {
            var n=c.MinusYNeighbor.ValueOrNull;
            if(!Known(c,n,n?.PlusYNeighbor.ValueOrNull,k)) return false;
        }
        if((wanted&4)!=0)
        {
            var n=c.PlusXNeighbor.ValueOrNull;
            if(!Known(c,n,n?.MinusXNeighbor.ValueOrNull,k)) return false;
        }
        if((wanted&8)!=0)
        {
            var n=c.PlusYNeighbor.ValueOrNull;
            if(!Known(c,n,n?.MinusYNeighbor.ValueOrNull,k)) return false;
        }
        return true;
    }

    // 1 audits every hit and still executes the original lookup. 2 uses
    // the proof, with periodic validation and sticky fallback on mismatch.
    private static bool Ready(Node node,Chunk home)
    {
        ++calls;
        if(Volatile.Read(ref blocked)!=0) return false;
        int tid=Environment.CurrentManagedThreadId;
        if(ownerThread==0) ownerThread=tid;
        if(ownerThread!=tid) { Volatile.Write(ref blocked,1); return false; }
        int k=node.ParentChunk.CapabilityIndex;
        if((uint)k>=16) return false;
        var lo=node.Area.Origin;
        var hi=node.Area.PlusXyCoordExcl;
        int wanted=((lo.X&7)==0 ? 1:0) | ((lo.Y&7)==0 ? 2:0) |
            ((hi.X&7)==0 ? 4:0) | ((hi.Y&7)==0 ? 8:0);
        ref var row=ref rows[home.ChunkIndex.Value&65535];
        ulong mask=(ulong)wanted<<(k<<2);
        if(ReferenceEquals(home,row.Owner) && (row.Sides&mask)==mask)
        {
            ++hits;
            if((mode==1 || (hits&127)==0) && !Valid(home,k,wanted))
            {
                ++invalid;
                Volatile.Write(ref blocked,1);
                return false;
            }
            return mode==2;
        }
        if(!Valid(home,k,wanted)) { ++misses; return false; }
        if(!ReferenceEquals(home,row.Owner))
        {
            row.Owner=home;
            row.Sides=0;
        }
        row.Sides|=mask;
        ++fills;
        return mode==2;
    }

    private static IEnumerable<CodeInstruction> Query(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(!c.Any(x=>(x.operand as MethodInfo)?.Name=="EnsureAllNeighbors") ||
           c.Count(x=>(x.operand as MethodInfo)?.Name=="EnsureNotDirtyIfNoNodesVisited")!=4)
            throw new NotSupportedException("Neighbor guard");
        var original=generator.DefineLabel();
        var home=generator.DeclareLocal(typeof(Chunk));
        c[0].labels.Add(original);
        c.InsertRange(0,new[]{
            CodeInstruction.LoadField(typeof(NeighborIndex),nameof(mode)),new CodeInstruction(OpCodes.Brfalse,original),
            new CodeInstruction(OpCodes.Ldarg_0),
            CodeInstruction.LoadField(typeof(Node),"ParentChunk"),CodeInstruction.LoadField(typeof(Cap),"Parent"),
            new CodeInstruction(OpCodes.Stloc,home),
            new CodeInstruction(OpCodes.Ldloc,home),CodeInstruction.LoadField(typeof(Chunk),"Parent"),
            CodeInstruction.LoadField(typeof(Grid),"m_nonDetScopeDepth"),
            new CodeInstruction(OpCodes.Ldloc,home),CodeInstruction.LoadField(typeof(Chunk),"Parent"),
            CodeInstruction.LoadField(typeof(Grid),"m_unmeteredLoadDepth"),
            new CodeInstruction(OpCodes.Or), new CodeInstruction(OpCodes.Brtrue,original),
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldloc,home),
            CodeInstruction.Call(typeof(NeighborIndex),nameof(Ready)),
            new CodeInstruction(OpCodes.Brfalse,original),new CodeInstruction(OpCodes.Ret)
        });
        return c;
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Grid).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        var targets=new (Type type,string method,int bytes,string? patch)[]{
            (typeof(Chunk),"markPfDataDirty",185,nameof(Invalidate)),
            (typeof(Chunk),"DestroyPfDataAt",87,nameof(Invalidate)),
            (typeof(Cap),"MarkDirty",24,nameof(Mark)),
            (typeof(Grid),"connectNeighbors",1207,nameof(NewLink)),
            (typeof(Grid),"ClearAllData",40,nameof(Clear)),
            (typeof(Grid),"restorePfDataOnLoad",375,null),
            (typeof(Chunk),"GetOrCreatePfData",99,null),(typeof(Chunk),"EnsureAllNeighbors",273,null),
            (typeof(Cap),"EnsureNotDirtyIfNoNodesVisited",90,null),
            (typeof(Grid),"assertIsDeterministicPfDataMutation",25,null),
            (typeof(Node),"EnsureAllPfNeighbors",199,nameof(Query))};
        foreach(var a in targets)
        {
            var m=AccessTools.DeclaredMethod(a.type,a.method);
            if(m==null || m.GetMethodBody()?.GetILAsByteArray()?.Length!=a.bytes) return;
            var p=Harmony.GetPatchInfo(m);
            if(p==null || p.Owners.Count==0) continue;
            if(a.patch!=nameof(Query) || p.Prefixes.Count+p.Postfixes.Count+p.Finalizers.Count+p.InnerPrefixes.Count+
               p.InnerPostfixes.Count!=0 || p.Transpilers.Any(x=>x.PatchMethod.DeclaringType!=typeof(GraphWave))) return;
        }
        foreach(var a in targets)
        {
            if(a.patch==null) continue;
            var m=AccessTools.DeclaredMethod(a.type,a.method);
            var hook=new HarmonyMethod(typeof(NeighborIndex),a.patch);
            if(a.patch==nameof(Query))
                h.Patch(m,transpiler:new HarmonyMethod(typeof(NeighborIndex),a.patch){priority=Priority.Last});
            else if(a.patch==nameof(Clear) || a.method=="markPfDataDirty")
                h.Patch(m,prefix:hook,postfix:hook);
            else h.Patch(m,postfix:hook);
        }
        available=true;
    }
}
