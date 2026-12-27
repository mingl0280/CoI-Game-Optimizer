using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Terrain;

namespace CoISimProfiler;

// Ground-vehicle simulation only. Disruption, material conversion, changed
// tiles, deferred events and all render callbacks stay with the game.
internal static class TrackFast
{
    internal static void Install(Harmony h)
    {
        var method=AccessTools.DeclaredMethod(typeof(DynamicGroundEntity),"disruptSurfaceAt",new[]{typeof(Tile2i)});
        if(typeof(DynamicGroundEntity).Module.ModuleVersionId!=new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") ||
            typeof(Fix32).Module.ModuleVersionId!=new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19") ||
            method?.GetMethodBody()?.GetILAsByteArray()?.Length!=400 || Harmony.GetPatchInfo(method)?.Owners.Count>0)
            throw new NotSupportedException("Unsupported vehicle track update.");
        try { h.Patch(method,transpiler:new HarmonyMethod(typeof(TrackFast),nameof(Rewrite))); }
        catch
        {
            h.Unpatch(method,AccessTools.DeclaredMethod(typeof(TrackFast),nameof(Rewrite)));
            throw;
        }
    }

    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        var disrupt=AccessTools.DeclaredMethod(typeof(TerrainManager),"Disrupt",new[]{typeof(Tile2iAndIndex),typeof(ThicknessTilesF)});
        if(c.Count!=136 || c[64].opcode!=OpCodes.Brtrue || !c[128].labels.Contains((Label)c[64].operand) ||
            c[65].opcode!=OpCodes.Ldloc_2 || c[66].opcode!=OpCodes.Neg || c[127].opcode!=OpCodes.Blt ||
            !c[69].labels.Contains((Label)c[127].operand) || c[79].opcode!=OpCodes.Ldloc_S ||
            new[]{80,93,107,120}.Any(i=>!c[i].Calls(disrupt)))
            throw new NotSupportedException("Unexpected vehicle track loop.");
        foreach(int i in new[]{76,77,78})
            if(!(c[i].operand is MethodBase m) || Harmony.GetPatchInfo(m)?.Owners.Count>0)
                throw new NotSupportedException("Modified vehicle coordinate conversion.");
        var ring=new[] { c[69].Clone(),c[70].Clone(),c[73].Clone(),c[75].Clone(),c[79].Clone(),
            new CodeInstruction(OpCodes.Call,AccessTools.DeclaredMethod(typeof(TrackFast),nameof(Ring))) };
        // Keep the game's central tile, bounds, surface tests and per-radius
        // amount lookup. Only replace the inner four-edge coordinate loop.
        c.RemoveRange(65,63);
        c.InsertRange(65,ring);
        return c;
    }

    private static void Ring(TerrainManager terrain,Tile2i origin,int radius,ThicknessTilesF amount)
    {
        unchecked
        {
            int left=origin.X-radius, right=origin.X+radius;
            int bottom=origin.Y-radius, top=origin.Y+radius;
            // Keep corners exactly once and retain the original interleaved
            // north/east/south/west sequence, including at map boundaries.
            for(int i=-radius;i<radius;++i)
            {
                Visit(terrain,origin.X+i,top,amount);
                Visit(terrain,right,origin.Y-i,amount);
                Visit(terrain,origin.X-i,bottom,amount);
                Visit(terrain,left,origin.Y+i,amount);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Visit(TerrainManager terrain,int x,int y,ThicknessTilesF amount)
    {
        // ExtendTileIndex(Tile2i) narrows X and Y for storage only. IndexRaw
        // uses the original signed integers, with unchecked multiplication.
        // Reload width at every visit, even if a preceding call was reentrant.
        unchecked
        {
            var tile=new Tile2iAndIndex((ushort)x,(ushort)y,y*terrain.TerrainWidth+x);
            terrain.Disrupt(tile,amount);
        }
    }
}
