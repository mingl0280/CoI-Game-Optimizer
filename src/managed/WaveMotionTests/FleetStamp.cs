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
using Mafi.Core.Products;
using Mafi.Core.Terrain;

namespace CoISimProfiler;

// Classify a 3x3 or 5x5 footprint in contiguous row order. The mask only
// suppresses exact material fixed points. Apply every possible change using
// the real patched terrain method, in the original centre/ring order.
internal static partial class WaveMotion
{
    private static int stampMode,stampTotal,stampDry,stampCalls;
    internal static string StampReport()=>$"stamp_mode={stampMode} stamp_n={stampTotal} stamp_dry={stampDry} stamp_calls={stampCalls}";
    internal static void InstallStamp(Harmony h,int flags)
    {
        if((mode&Tracks)==0 || (uint)flags>1 || Ground.Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b"))
            throw new NotSupportedException("Stamp requires b640 Tracks");
        stampMode=flags;stampTotal=stampDry=stampCalls=0;
        if(flags==0)return;
        var type=typeof(TerrainManager);
        if(!FleetPatchGuard.PermitsDisrupt(Find(type,"Disrupt")))throw new NotSupportedException("Changed terrain prefix");
        foreach(string name in new[]{"get_TerrainWidth","tryConvertMaterialOnTile","addDeferredMaterialChange",
            "convertMaterialInFirstLayer","convertMaterialInSecondLayer","convertMaterialInThirdLayer","convertMaterialInFourthLayer"})
            RequireUnmodified(Find(type,name));
        var m=Find(Ground,"disruptSurfaceAt",new[]{typeof(Tile2i)});
        var info=Harmony.GetPatchInfo(m);
        if(info==null || info.Prefixes.Count!=0 || info.Postfixes.Count!=0 || info.Finalizers.Count!=0 ||
           info.Transpilers.Count!=1 || info.Transpilers[0].PatchMethod!=Find(typeof(WaveMotion),nameof(Track)))
            throw new NotSupportedException("Changed terrain caller");
        h.Patch(m,transpiler:new HarmonyMethod(typeof(WaveMotion),nameof(StampHook)){priority=Priority.Last});
    }

    private static IEnumerable<CodeInstruction> StampHook(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(!c.Any(o=>o.Calls(Find(typeof(WaveMotion),nameof(Ring)))))return c;
        if(c[30].opcode!=OpCodes.Ldarg_0 || c[29].opcode!=OpCodes.Ret ||
           (c[31].operand as FieldInfo)?.Name!="Prototype" || (c[32].operand as FieldInfo)?.Name!="DisruptionByDistance")
            throw new NotSupportedException("Track block");
        var list=new List<CodeInstruction>();var keep=generator.DefineLabel();
        void Op(OpCode op,object? x=null)=>list.Add(new CodeInstruction(op,x));
        void Array(Type t,string key)
        {
            var f=AccessTools.Field(t,key);
            Op(OpCodes.Ldflda,f);Op(OpCodes.Ldfld,AccessTools.Field(f.FieldType,"m_items"));
        }
        var terrain=typeof(TerrainManager);var local=generator.DeclareLocal(terrain);
        Op(OpCodes.Ldarg_0);Op(OpCodes.Ldfld,AccessTools.Field(Ground,"Terrain"));Op(OpCodes.Stloc,local);
        Op(OpCodes.Ldloc,local);Op(OpCodes.Ldloc_0);
        Op(OpCodes.Ldloc,local);
        var data=AccessTools.Field(terrain,"m_data");
        Op(OpCodes.Ldflda,data);Op(OpCodes.Ldfld,AccessTools.Field(data.FieldType,"MaterialLayers"));
        Op(OpCodes.Ldloc,local);Array(terrain,"m_disruptedAmountMults");
        Op(OpCodes.Ldloc,local);Array(terrain,"<DisruptedMaterialIds>k__BackingField");
        Op(OpCodes.Ldarg_0);Op(OpCodes.Ldfld,c[31].operand);
        Array(typeof(DynamicGroundEntityProto),"DisruptionByDistance");
        Op(OpCodes.Call,Find(typeof(WaveMotion),nameof(Stamp)));
        Op(OpCodes.Brfalse,keep);Op(OpCodes.Ret);
        list[0].MoveLabelsFrom(c[30]);c[30].labels.Add(keep);
        c.InsertRange(30,list);
        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool StableTile(ref TileMaterialLayers cell,TerrainMaterialSlimId[] map,Percent[] amount,
        ThicknessTilesF distance,int depth)
    {
        uint raw=cell.First.RawData;
        int id=(int)(raw&255);
        if((uint)id>=(uint)map.Length)return false;
        if(map[id].Value==id && (raw>>8)>=depth && cell.Count>0)return true;
        return amount[id].RawValue==0 || distance.ScaledBy(amount[id]).IsNotPositive;
    }
    private static bool Stamp(TerrainManager terrain,Tile2iAndIndex tile,TileMaterialLayers[] cells,
        Percent[] amount,TerrainMaterialSlimId[] map,ThicknessTilesF[] d)
    {
        if(d==null || d.Length<2 || d.Length>3 || cells==null || map==null || amount==null || amount.Length<map.Length)
            return false;
        int width=terrain.TerrainWidth,r=d.Length-1;
        if(width<=2*r || width>65535 || tile.X<r || tile.Y<r || tile.X+r>=width ||
            tile.IndexRaw<0 || tile.IndexRaw!=unchecked(tile.Y*width+tile.X) ||
            tile.IndexRaw>cells.Length-1-r*(width+1))return false;
        for(int i=0;i<d.Length;++i)if((uint)(d[i].Value.RawValue-1)>=99999)return false;
        uint bits=0,bit=1;
        int size=2*r+1,depth=TerrainManager.MAX_DISRUPTION_DEPTH.Value.RawValue;
        int origin=tile.IndexRaw-r*(width+1);
        if(origin<0)return false;
        for(int j=-r;j<=r;++j)
        {
            int p=origin+(j+r)*width;
            for(int i=-r;i<=r;++i)
            {
                if(!StableTile(ref cells[p++],map,amount,d[Math.Max(Math.Abs(i),Math.Abs(j))],depth))bits|=bit;
                bit<<=1;
            }
        }
        ++stampTotal;
        if(bits==0){++stampDry;return true;}
        int writes=0;
        void Visit(int x,int y,int radius)
        {
            int pos=(y+r)*size+x+r;
            if((bits&(1u<<pos))==0)return;
            ++writes;
            int index=tile.IndexRaw+x+y*width;
            terrain.Disrupt(new Tile2iAndIndex((ushort)(tile.X+x),(ushort)(tile.Y+y),index),d[radius]);
        }
        Visit(0,0,0);
        for(int k=1;k<=r;++k)
        for(int i=-k;i<k;++i)
        {
            Visit(i,k,k);Visit(k,-i,k);Visit(-i,-k,k);Visit(-k,i,k);
        }
        stampCalls+=writes;
        return true;
    }
}
