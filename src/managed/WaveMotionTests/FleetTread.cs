using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using CoISimProfiler;
using HarmonyLib;
using Mafi;
using Mafi.Collections.ImmutableCollections;
using Mafi.Core;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Products;
using Mafi.Core.Terrain;
using Mafi.Core.Vehicles.Trucks;

// Continue the same rolling worker into the ground callback. Material
// changes are not versioned by the path grid. Each answer retains the
// exact first-layer words. Accept only after comparing all of them at
// the live surface callback, after the original boundary and paving tests.
internal sealed partial class FleetBridge
{
    private sealed class Treads
    {
        internal readonly int Mode;
        internal readonly Foot[] Feet;
        internal readonly uint[] Values;
        internal int Attempts,Dry,Calls,Matches,Late,Changed,Checked,Errors;
        internal Treads(int n,int mode){Mode=mode;Feet=new Foot[n];Values=new uint[n*32];}
    }
    private struct Foot
    {
        internal Truck? Vehicle;
        internal Tile2i Tile;
        internal TerrainMaterialSlimId[] Map;
        internal Percent[] Rate;
        internal ThicknessTilesF[] Radius;
        internal int Published;
    }
    private Treads? treads;
    internal static string TreadReport()
    {
        var t=timeline?.treads;
        return t==null?"tread_mode=0":$"tread_mode={t.Mode} tread_attempt={t.Attempts} tread_dry={t.Dry} "+
            $"tread_calls={t.Calls} tread_match={t.Matches} tread_late={t.Late} tread_changed={t.Changed} "+
            $"tread_checks={t.Checked} tread_mismatch={t.Errors}";
    }
    private static class FootData
    {
        internal static readonly AccessTools.FieldRef<DynamicGroundEntity,Tile2i> Last=Field<DynamicGroundEntity,Tile2i>("LastDisruptedTile");
        internal static readonly AccessTools.FieldRef<DynamicGroundEntity,DynamicGroundEntityProto> Prototype=
            Field<DynamicGroundEntity,DynamicGroundEntityProto>("Prototype");
        internal static readonly AccessTools.FieldRef<TerrainManager,ImmutableArray<Percent>> Rates=
            Field<TerrainManager,ImmutableArray<Percent>>("m_disruptedAmountMults");
        internal static readonly AccessTools.FieldRef<TerrainManager,ImmutableArray<TerrainMaterialSlimId>> Map=
            Field<TerrainManager,ImmutableArray<TerrainMaterialSlimId>>("<DisruptedMaterialIds>k__BackingField");
        internal static readonly AccessTools.StructFieldRef<ImmutableArray<TerrainMaterialSlimId>,TerrainMaterialSlimId[]> Ids=
            AccessTools.StructFieldRefAccess<ImmutableArray<TerrainMaterialSlimId>,TerrainMaterialSlimId[]>("m_items");
        internal static readonly AccessTools.StructFieldRef<ImmutableArray<Percent>,Percent[]> Factors=
            AccessTools.StructFieldRefAccess<ImmutableArray<Percent>,Percent[]>("m_items");
        internal static readonly AccessTools.StructFieldRef<ImmutableArray<ThicknessTilesF>,ThicknessTilesF[]> Rings=
            AccessTools.StructFieldRefAccess<ImmutableArray<ThicknessTilesF>,ThicknessTilesF[]>("m_items");
        internal static void Check()
        {
            if(Last==null || Prototype==null || Map==null || Rates==null || Ids==null || Factors==null || Rings==null)
                throw new NotSupportedException("Unknown treads");
        }
    }
    internal static void InstallTread(Harmony h,int mode=1)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline first");
        var terrain=typeof(TerrainManager);var g=typeof(DynamicGroundEntity);
        if(mode<1 || mode>2 || b.runner!=0 || b.rays==null || b.treads!=null || !WaveMotion.StrideTracks() ||
           !FleetPatchGuard.PermitsDisrupt(RouteMethod(terrain,"Disrupt")))
            throw new NotSupportedException("Tread needs Ray and Tracks");
        foreach(string name in new[]{"get_TerrainWidth","tryConvertMaterialOnTile","addDeferredMaterialChange",
            "convertMaterialInFirstLayer","convertMaterialInSecondLayer","convertMaterialInThirdLayer","convertMaterialInFourthLayer"})
            if(Harmony.GetPatchInfo(RouteMethod(terrain,name))?.Owners.Count>0)throw new NotSupportedException("Modified terrain "+name);
        var target=RouteMethod(g,"disruptSurfaceAt");
        var p=Harmony.GetPatchInfo(target);
        if(p==null || p.Prefixes.Count!=0 || p.Postfixes.Count!=0 || p.Finalizers.Count!=0 ||
           p.Transpilers.Count!=1 || p.Transpilers[0].PatchMethod.DeclaringType!=typeof(WaveMotion) ||
           p.Transpilers[0].PatchMethod.Name!="Track")throw new NotSupportedException("Tread requires stock Tracks without Stamp");
        FootData.Check();
        b.treads=new Treads(b.trucks.Length,mode);
        h.Patch(RouteMethod(RouteB,nameof(CollectRay)),postfix:new HarmonyMethod(RouteB,nameof(PrepareTread)));
        h.Patch(target,transpiler:new HarmonyMethod(RouteB,nameof(TreadHook)){priority=Priority.Last});
    }
    private static IEnumerable<CodeInstruction> TreadHook(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(!c.Any(op=>op.Calls(RouteMethod(typeof(WaveMotion),"Ring"))))return c;
        if(c[29].opcode!=OpCodes.Ret || c[30].opcode!=OpCodes.Ldarg_0 ||
           (c[31].operand as FieldInfo)?.Name!="Prototype" || (c[32].operand as FieldInfo)?.Name!="DisruptionByDistance")
            throw new NotSupportedException("Tread caller changed");
        var keep=generator.DefineLabel();
        var v=new List<CodeInstruction>();
        void Op(OpCode op,object? arg=null)=>v.Add(new CodeInstruction(op,arg));
        void Array(Type host,string name)
        {
            var field=RouteField(host,name);
            Op(OpCodes.Ldflda,field);Op(OpCodes.Ldfld,RouteField(field.FieldType,"m_items"));
        }
        var manager=typeof(TerrainManager);
        var local=generator.DeclareLocal(manager);
        Op(OpCodes.Ldarg_0);Op(OpCodes.Ldfld,RouteField(CG,"Terrain"));Op(OpCodes.Stloc,local);
        Op(OpCodes.Ldarg_0);Op(OpCodes.Ldloc_0);Op(OpCodes.Ldloc,local);
        Op(OpCodes.Ldloc,local);
        var data=RouteField(manager,"m_data");
        Op(OpCodes.Ldflda,data);Op(OpCodes.Ldfld,RouteField(data.FieldType,"MaterialLayers"));
        Op(OpCodes.Ldloc,local);Array(manager,"m_disruptedAmountMults");
        Op(OpCodes.Ldloc,local);Array(manager,"<DisruptedMaterialIds>k__BackingField");
        Op(OpCodes.Ldarg_0);Op(OpCodes.Ldfld,c[31].operand);Array(typeof(DynamicGroundEntityProto),"DisruptionByDistance");
        Op(OpCodes.Call,RouteMethod(RouteB,nameof(DryTread)));Op(OpCodes.Brfalse,keep);Op(OpCodes.Ret);
        v[0].MoveLabelsFrom(c[30]);c[30].labels.Add(keep);c.InsertRange(30,v);
        return c;
    }
    private static void PrepareTread(FleetBridge b,Rays r,CacheWalk w,Truck truck,int rank)
    {
        var t=b.treads;
        if(t==null || w.Tiles==null || r.Map==null || truck==null || Volatile.Read(ref t.Errors)!=0)return;
        ref var f=ref t.Feet[rank];
        if(Volatile.Read(ref f.Published)==b.Frames+1)return;
        var terrain=r.Map.TerrainManager;
        var proto=FootData.Prototype(truck);
        if(proto==null)return;
        var ds=proto.DisruptionByDistance;
        var distance=FootData.Rings(ref ds);
        var rates=FootData.Factors(ref FootData.Rates(terrain));
        var map=FootData.Ids(ref FootData.Map(terrain));
        int width=w.Width;
        if(distance==null || distance.Length<2 || distance.Length>3 || map==null || rates==null ||
           rates.Length<map.Length || (uint)(width-8)>65527)return;
        for(int i=0;i<distance.Length;++i)if((uint)(distance[i].Value.RawValue-1)>=99999)return;
        var tile=FootData.Last(truck);
        int d=distance.Length-1;
        if(tile.X<d || tile.X>=width-d || tile.Y<d || tile.Y>=w.Tiles.Length/width-d)return;
        ++t.Attempts;
        int offset=(rank<<5);
        for(int y=-d;y<=d;++y)
        {
            int at=(tile.Y+y)*width+tile.X-d;
            for(int x=-d;x<=d;++x)
            {
                ref var cell=ref w.Tiles[at++];
                uint raw=cell.First.RawData;
                int id=(int)(raw&255);
                if(cell.Count<=0 || (uint)id>=(uint)map.Length)return;
                if((map[id].Value!=id || (raw>>8)<TerrainManager.MAX_DISRUPTION_DEPTH.Value.RawValue) &&
                   rates[id].RawValue!=0 && distance[Math.Max(Math.Abs(y),Math.Abs(x))].ScaledBy(rates[id]).IsPositive)return;
                t.Values[offset++]=raw;
            }
        }
        f.Vehicle=truck;f.Tile=tile;f.Rate=rates;f.Map=map;f.Radius=distance;
        Volatile.Write(ref f.Published,b.Frames+1);
        ++t.Dry;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint CheckTop(ref TileMaterialLayers tile,uint value)=>
        (tile.First.RawData^value)|(tile.Count>0?0u:1u);
    private static bool DryTread(DynamicGroundEntity vehicle,Tile2iAndIndex tile,TerrainManager terrain,
        TileMaterialLayers[] cells,Percent[] rate,TerrainMaterialSlimId[] map,ThicknessTilesF[] distance)
    {
        var b=active;var t=b?.treads;
        if(b==null || t==null || b.used==0 || t.Errors!=0)return false;
        int rank=b.used-1;
        ref var f=ref t.Feet[rank];
        ++t.Calls;
        if(Volatile.Read(ref f.Published)!=b.Frames+1 || !ReferenceEquals(f.Vehicle,vehicle) ||
           !ReferenceEquals(f.Map,map) || !ReferenceEquals(f.Rate,rate) || !ReferenceEquals(f.Radius,distance) ||
           f.Tile.X!=tile.X || f.Tile.Y!=tile.Y || !ReferenceEquals(cells,b.preload!.Tiles) || terrain.TerrainWidth!=b.preload.Width)
        {++t.Late;return false;}
        int width=terrain.TerrainWidth,d=distance.Length-1;
        if(tile.IndexRaw!=tile.X+tile.Y*width)return false;
        int from=tile.IndexRaw-d*(width+1),j=rank<<5;
        uint diff=0;
        for(int y=0;y<=2*d;++y)
        {
            int at=from+y*width;
            diff|=CheckTop(ref cells[at],t.Values[j++])|CheckTop(ref cells[at+1],t.Values[j++])|
                CheckTop(ref cells[at+2],t.Values[j++]);
            if(d==2)diff|=CheckTop(ref cells[at+3],t.Values[j++])|CheckTop(ref cells[at+4],t.Values[j++]);
        }
        if(diff!=0){++t.Changed;return false;}
        if((++t.Matches&127)!=0 && t.Mode==2)return true;
        ++t.Checked;
        var lookup=terrain.DisruptedMaterialIds;
        for(int y=-d;y<=d;++y)
        for(int x=-d;x<=d;++x)
        {
            ref var cell=ref cells[tile.IndexRaw+y*width+x];
            if(WaveMotion.Inert(ref cell,in lookup))continue;
            var id=(int)(cell.First.RawData&255);
            if(distance[Math.Max(Math.Abs(x),Math.Abs(y))].ScaledBy(rate[id]).IsPositive)
            {++t.Errors;return false;}
        }
        return t.Mode==2;
    }
}
