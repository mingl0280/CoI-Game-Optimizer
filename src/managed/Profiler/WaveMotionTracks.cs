using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections.ImmutableCollections;
using Mafi.Core;
using Mafi.Core.Products;
using Mafi.Core.Terrain;

namespace CoISimProfiler;

internal static partial class WaveMotion
{
    private static IEnumerable<CodeInstruction> Track(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        if(c.Count!=136 || c[64].opcode!=OpCodes.Brtrue || !c[128].labels.Contains((Label)c[64].operand) ||
           c[65].opcode!=OpCodes.Ldloc_2 || c[66].opcode!=OpCodes.Neg || c[127].opcode!=OpCodes.Blt ||
           c[79].opcode!=OpCodes.Ldloc_S || new[]{80,93,107,120}.Any(i=>(c[i].operand as MethodInfo)?.Name!="Disrupt"))
           throw new NotSupportedException("Unexpected track update");
        // Preserve the centre, surfaced area test and every conversion, at its
        // original place. Prove fixed points for whole rings on the live map.
        var data=AccessTools.Field(typeof(TerrainManager),"m_data");
        var layer=AccessTools.Field(data.FieldType,"MaterialLayers");
        var call=new[]{ c[69].Clone(),c[70].Clone(),
            new CodeInstruction(OpCodes.Dup),new CodeInstruction(OpCodes.Ldflda,data),new CodeInstruction(OpCodes.Ldfld,layer),
            c[69].Clone(),c[70].Clone(),new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(typeof(TerrainManager),"m_disruptedAmountMults")),
            c[73].Clone(),c[75].Clone(),c[79].Clone(),Helper(nameof(Ring)) };
        c.RemoveRange(65,63);
        c.InsertRange(65,call);
        return c;
    }

    // With a normal-sized amount even int.MaxValue as a percentage cannot
    // overflow Percent.Apply. Identity conversion through the full depth
    // returns the input untouched and raises no changed-tile or render event.
    // If the fourth layer is reached without a conversion the routine returns
    // the remaining amount even when combined depth is below the threshold.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool Inert(ref TileMaterialLayers cell,in ImmutableArray<TerrainMaterialSlimId> map)
    {
        if(cell.Count<=0)return false;
        uint first=cell.First.RawData;
        int id=(int)(first&255);
        if((uint)id>=(uint)map.Length || map[id].Value!=id)return false;
        int depth=TerrainManager.MAX_DISRUPTION_DEPTH.Value.RawValue-(int)(first>>8);
        if(depth<=0)return true;
        return Deeper(ref cell,in map,depth);
    }

    private static bool Deeper(ref TileMaterialLayers cell,in ImmutableArray<TerrainMaterialSlimId> map,int depth)
    {
        for(int i=2;i<=4;++i)
        {
            if(cell.Count<i)return false;
            uint value=i==2 ? cell.Second.RawData : i==3 ? cell.Third.RawData : cell.Fourth.RawData;
            int id=(int)(value&255);
            if((uint)id>=(uint)map.Length || map[id].Value!=id)return false;
            depth-=(int)(value>>8);
            if(depth<=0)return true;
        }
        return true;
    }

    internal static void Ring(TerrainManager terrain,TileMaterialLayers[] cells,ImmutableArray<Percent> amounts,
        Tile2i origin,int radius,ThicknessTilesF amount)
    {
        int width=terrain.TerrainWidth;
        var map=terrain.DisruptedMaterialIds;
        bool inspect=amount.Value.RawValue>0 && amount.Value.RawValue<=99999 &&
            amounts.IsValid && map.IsValid && amounts.Length>=map.Length;
        int passed=0;
        for(int i=-radius;i<radius;++i)
        {
            Visit(origin.X+i,origin.Y+radius);
            Visit(origin.X+radius,origin.Y-i);
            Visit(origin.X-i,origin.Y-radius);
            Visit(origin.X-radius,origin.Y+i);
        }
        trackSeen+=8*radius;
        trackPassed+=passed;
        void Visit(int x,int y)
        {
            int index=unchecked(y*width+x);
            if(inspect && (uint)index<(uint)cells.Length && Inert(ref cells[index],in map)){passed++;return;}
            terrain.Disrupt(new Tile2iAndIndex(unchecked((ushort)x),unchecked((ushort)y),index),amount);
        }
    }
}
