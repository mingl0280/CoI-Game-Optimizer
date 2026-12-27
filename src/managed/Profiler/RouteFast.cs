using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.PathFinding;
using Mafi.Core.Vehicles.Jobs;
using Chunk = Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Mask = Mafi.Numerics.UInt128;

namespace CoISimProfiler;

internal static class RouteFast
{
    private static readonly AccessTools.FieldRef<ClearancePathabilityProvider, Mask[]> Rows =
        AccessTools.FieldRefAccess<ClearancePathabilityProvider, Mask[]>("m_chunkPfData");
    private static readonly AccessTools.FieldRef<Chunk, bool> Ready =
        AccessTools.FieldRefAccess<Chunk, bool>("m_simEnsuredAllNeighbors");

    internal static void Install(Harmony h) => Install(h,true);

    // Keep custom vehicle job callbacks in their original order outside the
    // isolated two-method route experiment.
    internal static void InstallGrid(Harmony h) => Install(h,false);

    private static void Install(Harmony h,bool idle)
    {
        var route = AccessTools.DeclaredMethod(typeof(PathFindingEntity), "checkPathValid");
        var update = AccessTools.DeclaredMethod(typeof(Vehicle), "SimUpdateInternal");
        if (typeof(Vehicle).Module.ModuleVersionId != new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") ||
            typeof(Fix32).Module.ModuleVersionId != new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19") ||
            route.GetMethodBody()?.GetILAsByteArray()?.Length != 1714 ||
            (idle && update.GetMethodBody()?.GetILAsByteArray()?.Length != 1658))
            throw new NotSupportedException("RouteFast requires 0.8.8d.");
        if (idle)
        {
            foreach (var method in new[] {update, AccessTools.DeclaredMethod(typeof(PathFindingEntity),"get_IsEngineIdle"),
                AccessTools.DeclaredMethod(typeof(PathFindingEntity),"get_HasTrueJob"),
                AccessTools.DeclaredMethod(typeof(VehicleJobsSequence),"get_ContainsTrueJob"),
                AccessTools.DeclaredMethod(typeof(DrivingEntity),"get_Speed")})
                if (method == null || Harmony.GetPatchInfo(method)?.Owners.Count > 0)
                    throw new NotSupportedException("Modified idle target " + method);
        }
        foreach (var method in new[] {route,
            AccessTools.DeclaredMethod(typeof(ClearancePathabilityProvider),"ExtractClearanceFromMask"),
            AccessTools.DeclaredMethod(typeof(Chunk),"getLocalCoord"),
            AccessTools.DeclaredMethod(typeof(ClearancePathabilityProvider),"IsPathableRaw"),
            AccessTools.DeclaredMethod(typeof(Chunk),"EnsureAllNeighbors"),
            AccessTools.DeclaredMethod(typeof(Chunk),"IsPathable",new[]{typeof(Tile2i),typeof(RelTile1i),typeof(Mask)}),
            AccessTools.DeclaredMethod(typeof(Chunk),"IsPathable",new[]{typeof(RelTile2i),typeof(RelTile1i),typeof(Mask)})})
            if (method == null || Harmony.GetPatchInfo(method)?.Owners.Count > 0)
                throw new NotSupportedException("Modified routing target " + method);
        h.Patch(route, transpiler:new HarmonyMethod(typeof(RouteFast),nameof(ReplaceCells)));
        if (!idle) return;
        try { h.Patch(update, transpiler:new HarmonyMethod(typeof(RouteFast),nameof(InlineIdle))); }
        catch
        {
            h.Unpatch(route,AccessTools.DeclaredMethod(typeof(RouteFast),nameof(ReplaceCells)));
            throw;
        }
    }

    // Keep the rasterizer, both following waypoints, early exits, diagnostic
    // images, transition checks and all road/ship paths exactly as supplied.
    private static IEnumerable<CodeInstruction> ReplaceCells(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var old = AccessTools.DeclaredMethod(typeof(IPathabilityProvider),"IsPathableRaw");
        var calls = code.Where(i=>i.opcode==OpCodes.Callvirt && i.Calls(old)).ToArray();
        if (calls.Length != 3) throw new NotSupportedException("Unexpected terrain route validation.");
        foreach (var op in calls)
        {
            op.opcode = OpCodes.Call;
            op.operand = AccessTools.DeclaredMethod(typeof(RouteFast),nameof(Cell));
        }
        return code;
    }

    // The original getter is !HasTrueJob && Speed.IsZero. In this build
    // speed and all built-in IsTrueJob implementations are pure reads.
    // Restrict the short-circuit to this one vehicle-monitor call site.
    private static IEnumerable<CodeInstruction> InlineIdle(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var code = instructions.ToList();
        var idle = AccessTools.DeclaredMethod(typeof(PathFindingEntity),"get_IsEngineIdle");
        int i = code.FindIndex(c=>c.Calls(idle));
        if (i < 1 || code[i-1].opcode != OpCodes.Ldarg_0 || code[i+1].opcode != OpCodes.Brfalse ||
            code[i].labels.Count != 0 || code[i].blocks.Count != 0)
            throw new NotSupportedException("Unexpected engine idle branch.");
        var speed = generator.DeclareLocal(typeof(RelTile1f));
        var notIdle = code[i+1].operand;
        code.RemoveRange(i,2);
        code.InsertRange(i,new[] {
            new CodeInstruction(OpCodes.Callvirt,AccessTools.DeclaredMethod(typeof(DynamicGroundEntity),"get_Speed")),
            new CodeInstruction(OpCodes.Stloc,speed), new CodeInstruction(OpCodes.Ldloca,speed),
            new CodeInstruction(OpCodes.Call,AccessTools.PropertyGetter(typeof(RelTile1f),"IsZero")),
            new CodeInstruction(OpCodes.Brfalse,notIdle), new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Call,AccessTools.DeclaredMethod(typeof(PathFindingEntity),"get_HasTrueJob")),
            new CodeInstruction(OpCodes.Brtrue,notIdle)
        });
        return code;
    }

    internal static bool Cell(IPathabilityProvider source, Tile2i tile, Mask mask)
    {
        // Off-limits and lazy adoption are evaluated for EVERY query. The
        // original representation uses the top byte for square clearance.
        if (source.GetType() != typeof(ClearancePathabilityProvider))
            return source.IsPathableRaw(tile,mask);
        var provider = (ClearancePathabilityProvider)source;
        if (!provider.TryGetChunkIndexIfNotOffLimits(tile,out var index)) return false;
        int size = (int)(mask.ValueHigh >> 56);
        ulong high = mask.ValueHigh & 0x00ffffffffffffffUL, low = mask.ValueLow;
        var chunk = provider.GetOrCreateChunkAt(index,true);
        if (!chunk.AllNeighborsEnsured || !Ready(chunk) || size < 1 || size > 5)
            return chunk.IsPathable(tile,new RelTile1i(size),new Mask(high,low));

        // EnsureAllNeighbors would return immediately with both flags set.
        // Do not elide dirty recomputation, sim charges or neighbor ordering.
        var origin = chunk.OriginTileAndIndex.TileCoord;
        int x = (tile.X-origin.X) & 7, y = (tile.Y-origin.Y) & 7;
        chunk.EnsureNotDirty();
        var rows = Rows(provider);
        int row = chunk.ChunkIndex.Value * 12 + y;
        int shift = 10*x;
        if (shift >= 64) { high = low << (shift-64); low = 0; }
        else if (shift > 0) { high = (high << shift) | (low >> (64-shift)); low <<= shift; }
        bool right = x + size > 8;
        if (right) chunk.PlusXNeighbor.Value.EnsureNotDirty();
        if (Blocked(ref rows[row],high,low)) return false;
        if (size == 1) return true;
        if (y + size > 8)
        {
            chunk.PlusYNeighbor.Value.EnsureNotDirty();
            if (right) chunk.PlusXyNeighbor.Value.EnsureNotDirty();
        }
        for (int j=1; j<size; j++)
            if (Blocked(ref rows[row+j],high,low)) return false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Blocked(ref Mask row, ulong high, ulong low) =>
        ((row.ValueLow & low) | (row.ValueHigh & high)) != 0;
}
