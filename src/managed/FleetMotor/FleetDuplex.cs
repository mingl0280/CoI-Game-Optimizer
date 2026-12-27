using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using CoISimProfiler;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Products;
using Mafi.Core.Terrain;
using Mafi.Core.Vehicles.Excavators;
using Mafi.Core.Vehicles.Trucks;

internal sealed partial class FleetBridge
{
    private sealed class Duplex
    {
        internal int Mode,Frame,Cursor,Limit,Horizon,Checks,Mismatch;
        internal int Calls,Ready,Hits,Inert,First,Second,Insert,Stock,Changed,Permit,Miss,Late;
        internal int Trucks,Excavators,Others,WorkerJobs,Timeout;
        internal volatile bool Stop;
        internal readonly Tillage?[] Rows;
        internal DynamicGroundEntity[] Prior,Next;
        internal readonly Func<bool>? Allowed;
        internal readonly Action<TerrainManager,Tile2iAndIndex> Mark;
        internal readonly Func<TerrainManager,TileMaterialLayers[]> Cells;
        internal readonly AccessTools.FieldRef<DynamicGroundEntity,TerrainManager> Terrain=
            Field<DynamicGroundEntity,TerrainManager>("Terrain");
        internal readonly AccessTools.FieldRef<TerrainManager,int> Width=
            Field<TerrainManager,int>("<TerrainWidth>k__BackingField");
        internal readonly AccessTools.FieldRef<DrivingEntity,bool> Driving=Field<DrivingEntity,bool>("<IsDriving>k__BackingField");
        internal Duplex(int n,int horizon,Func<bool>? allowed)
        {
            Horizon=horizon;Allowed=allowed;Rows=new Tillage[n];
            Prior=new DynamicGroundEntity[n];Next=new DynamicGroundEntity[n];
            var t=typeof(TerrainManager);
            var data=RouteField(t,"m_data");
            var body=new DynamicMethod("DuplexRead",typeof(TileMaterialLayers[]),new[]{t},RouteB,true);
            var il=body.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Ldflda,data);il.Emit(OpCodes.Ldfld,RouteField(data.FieldType,"MaterialLayers"));il.Emit(OpCodes.Ret);
            Cells=(Func<TerrainManager,TileMaterialLayers[]>)body.CreateDelegate(typeof(Func<TerrainManager,TileMaterialLayers[]>));
            body=new DynamicMethod("DuplexMaterial",typeof(void),new[]{t,typeof(Tile2iAndIndex)},RouteB,true);
            il=body.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Ldflda,data);il.Emit(OpCodes.Ldflda,RouteField(data.FieldType,"ChangedTiles"));
            il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Ldfld,RouteField(typeof(Tile2iAndIndex),"IndexRaw"));
            il.Emit(OpCodes.Call,RouteMethod(typeof(BitMap),"SetBit"));
            il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Call,RouteMethod(t,"addDeferredMaterialChange"));il.Emit(OpCodes.Ret);
            Mark=(Action<TerrainManager,Tile2iAndIndex>)body.CreateDelegate(typeof(Action<TerrainManager,Tile2iAndIndex>));
        }
        internal void Begin()
        {
            if(Frame==int.MaxValue){Stop=true;Mode=0;return;}
            ++Frame;
            var prev=Prior;Prior=Next;Next=prev;
            if(Limit>Cursor)Array.Clear(Prior,Cursor,Limit-Cursor);
            Limit=Cursor;Cursor=0;Stop=Mode==0||Mismatch!=0;
        }
        internal void Visit(DynamicGroundEntity v)
        {
            if(Mode==0||Cursor>=Next.Length)return;
            Next[Cursor]=v;
            if(v is Truck)++Trucks;else if(v is Excavator)++Excavators;else ++Others;
            Volatile.Write(ref Cursor,Cursor+1);
        }
        internal void Prepare(int i)
        {
            var v=Prior[i];
            if(v==null)return;
            var tile=FootData.Last(v);
            if(v is DrivingEntity dr&&!Driving(dr)&&RawCache.Pos(v).Tile2i==tile)return;
            var terrain=Terrain(v);
            var proto=FootData.Prototype(v);
            if(terrain==null||proto==null)return;
            var items=proto.DisruptionByDistance;
            var rings=FootData.Rings(ref items);
            if(rings==null||rings.Length<2||rings.Length>3)return;
            var rates=FootData.Factors(ref FootData.Rates(terrain));
            var targets=FootData.Ids(ref FootData.Map(terrain));
            var row=Rows[i]??=new Tillage();
            ++WorkerJobs;
            if(!row.Collect(tile,Width(terrain),Cells(terrain),rates,targets,rings))return;
            Volatile.Write(ref row.Published,Frame);
            ++Ready;
        }
        internal void Work()
        {
            if(Stop||Limit==0)return;
            int i=0;
            while(i<Limit&&!Stop)
            {
                // Bounded speculation. A slow simulation slot must not
                // leave another core spinning indefinitely.
                var head=Volatile.Read(ref Cursor);
                if(i<head)i=head;
                int end=Math.Min(Limit,head+Horizon);
                if(i<end)
                {
                    do{Prepare(i++);}while(i<end);
                }
                else
                {
                    int spins=0;
                    do
                    {
                        Thread.SpinWait(80);
                        if((++spins&255)==0)
                        {
                            if(spins==16384){++Timeout;return;}
                            Thread.Yield();
                        }
                    }while(!Stop && head==Volatile.Read(ref Cursor));
                }
            }
        }
        internal bool Submit(TerrainManager terrain,Tile2iAndIndex tile,TileMaterialLayers[] cells,
            Percent[] rates,TerrainMaterialSlimId[] targets,ThicknessTilesF[] rings)
        {
            if(Mode==0||Mismatch!=0||motorPins?.Mode!=4||motorPins.Fails!=0)return false;
            ++Calls;
            int rank=Cursor-1;
            if(rank<0||rank>=Limit||!ReferenceEquals(Next[rank],Prior[rank])){++Miss;return false;}
            var row=Rows[rank];
            if(row==null||Volatile.Read(ref row.Published)!=Frame){++Late;return false;}
            if(!row.Same(tile,terrain.TerrainWidth,cells,rates,targets,rings)){++Miss;return false;}
            ++Hits;
            bool shadow=Mode==1||(Hits&63)==0;
            // A stale prediction affects this tile only. Ring order is unchanged.
            for(int i=0;i<row.Count;i++)
            {
                ref var action=ref row.Work[i];
                int index=tile.IndexRaw+action.Offset;
                ref var cell=ref cells[index];
                var kind=action.Code;
                if(kind!=Furrow.Operation.Stock)
                {
                    if(!action.Valid(ref cell)){++Changed;kind=Furrow.Operation.Stock;}
                    else if(kind==Furrow.Operation.Inert||kind==Furrow.Operation.DryBelow)
                    {++Inert;continue;}
                }
                var target=new Tile2iAndIndex((ushort)(tile.X+action.Dx),(ushort)(tile.Y+action.Dy),index);
                if(kind==Furrow.Operation.Stock||Mismatch!=0)
                {
                    ++Stock;terrain.Disrupt(target,rings[action.Radius]);continue;
                }
                if(Allowed!=null&&!Allowed()){++Permit;continue;}
                if(kind==Furrow.Operation.GrowTop)++First;
                else if(kind==Furrow.Operation.GrowSecond)++Second;
                else ++Insert;
                // Suppress the ordinary write only after its current operands match.
                if(shadow)
                {
                    ++Checks;
                    var expect=cell;
                    action.Apply(ref expect);
                    terrain.Disrupt(target,rings[action.Radius]);
                    if(!LayerEqual(ref cell,ref expect))++Mismatch;
                }
                else
                {
                    action.Apply(ref cell);
                    Mark(terrain,target);
                }
            }
            return true;
        }
        internal static bool LayerEqual(ref TileMaterialLayers a,ref TileMaterialLayers b)=>
            a.Count==b.Count&&a.First.RawData==b.First.RawData&&a.Second.RawData==b.Second.RawData&&
            a.Third.RawData==b.Third.RawData&&a.Fourth.RawData==b.Fourth.RawData&&a.OverflowIndex==b.OverflowIndex;
    }
    private Duplex? duplex;
    internal static string DuplexReport()
    {
        var d=timeline?.duplex;
        return d==null?"du_mode=0":$"du_mode={d.Mode} du_frame={d.Frame} du_truck={d.Trucks} du_dig={d.Excavators} du_other={d.Others} "+
            $"du_jobs={d.WorkerJobs} du_ready={d.Ready} du_timeout={d.Timeout} du_n={d.Calls} du_hit={d.Hits} "+
            $"du_late={d.Late} du_old={d.Miss} du_inert={d.Inert} du_top={d.First} du_below={d.Second} du_new={d.Insert} "+
            $"du_patch={d.Permit} du_live={d.Stock} du_stale={d.Changed} du_checks={d.Checks} du_diff={d.Mismatch}";
    }
    internal static void SelectDuplex(int mode)
    {
        var t=timeline;
        var d=t?.duplex;
        if(d==null||t==null||Volatile.Read(ref t.runner)!=0||(uint)mode>2||d.Frame==int.MaxValue)
            throw new InvalidOperationException("Select Duplex between world updates");
        d.Mode=mode;d.Calls=d.Checks=d.Hits=d.Inert=d.First=d.Second=d.Insert=d.Stock=d.Changed=d.Permit=d.Miss=d.Late=0;
        d.Trucks=d.Excavators=d.Others=d.WorkerJobs=d.Ready=d.Timeout=0;
    }
    internal static void InstallDuplex(Harmony h,int horizon=12)
    {
        var b=timeline??throw new InvalidOperationException("Install timeline first");
        var workers=(Array)RouteField(typeof(CurrentFleet),"workers").GetValue(b.kernel)!;
        var type=typeof(TerrainManager);
        var original=RouteMethod(type,"Disrupt");
        if(b.runner!=0||b.duplex!=null || motorPins?.Mark==null || !b.kernel.Overlap ||
            workers.Length<2||horizon<4||horizon>128||!FleetPatchGuard.PermitsDisrupt(original))
            throw new NotSupportedException("Duplex requires Motor tracks and two workers");
        foreach(var name in new[]{"get_TerrainWidth","tryConvertMaterialOnTile","addDeferredMaterialChange",
            "convertMaterialInFirstLayer","convertMaterialInSecondLayer","convertMaterialInThirdLayer","convertMaterialInFourthLayer"})
            if(Harmony.GetPatchInfo(RouteMethod(type,name))?.Owners.Count>0)
                throw new NotSupportedException("Changed material method "+name);
        var data=RouteField(type,"m_data").FieldType;
        if(Harmony.GetPatchInfo(RouteMethod(data,"PushNewFirstLayer"))?.Owners.Count>0)
            throw new NotSupportedException("Changed material spill");
        foreach(var m in AccessTools.GetDeclaredMethods(typeof(TerrainMaterialThicknessSlim)))
            if((m.Name=="op_Addition"||m.Name=="op_Subtraction"||m.Name=="get_Thickness"||
               m.Name=="get_SlimIdRaw"||m.Name=="get_SlimId")&&Harmony.GetPatchInfo(m)?.Owners.Count>0)
                throw new NotSupportedException("Changed layer operator "+m.Name);
        foreach(var m in AccessTools.GetDeclaredMethods(typeof(BitMap)))
            if((m.Name=="SetBit"||m.Name=="SetBitReportChanged")&&Harmony.GetPatchInfo(m)?.Owners.Count>0)
                throw new NotSupportedException("Changed terrain bitmap "+m.Name);
        FootData.Check();
        var prefix=Harmony.GetPatchInfo(original)?.Prefixes.SingleOrDefault()?.PatchMethod;
        Func<bool>? permit=prefix==null?null:(Func<bool>)prefix.CreateDelegate(typeof(Func<bool>));
        b.duplex=new Duplex(b.trucks.Length,horizon,permit);
        h.Patch(RouteMethod(RouteB,nameof(Gather)),prefix:new HarmonyMethod(RouteB,nameof(BeginDuplex)));
        h.Patch(RouteMethod(typeof(CurrentFleet),"Range"),postfix:new HarmonyMethod(RouteB,nameof(DuplexWorker)){priority=Priority.Last});
        h.Patch(RouteMethod(typeof(CurrentFleet),"Join"),prefix:new HarmonyMethod(RouteB,nameof(EndDuplex)));
        h.Patch(RouteMethod(CG,"SimUpdateInternal"),prefix:new HarmonyMethod(RouteB,nameof(DuplexVisit)));
        h.Patch(RouteMethod(typeof(WaveMotion),"Stamp"),prefix:new HarmonyMethod(RouteB,nameof(DuplexStamp)){priority=Priority.First});
    }
    private static void BeginDuplex(FleetBridge __instance)=>__instance.duplex?.Begin();
    private static void EndDuplex(CurrentFleet __instance)
    {
        var t=timeline;
        if(t?.duplex!=null&&ReferenceEquals(t.kernel,__instance))t.duplex.Stop=true;
    }
    private static void DuplexWorker(CurrentFleet __instance,int lane)
    {
        var t=timeline;
        if(lane==2&&t?.duplex!=null&&ReferenceEquals(t.kernel,__instance))t.duplex.Work();
    }
    private static void DuplexVisit(DynamicGroundEntity __instance)=>active?.duplex?.Visit(__instance);
    private static bool DuplexStamp(TerrainManager terrain,Tile2iAndIndex tile,TileMaterialLayers[] cells,
        Percent[] amount,TerrainMaterialSlimId[] map,ThicknessTilesF[] d,ref bool __result)
    {
        var cmd=active?.duplex;
        if(cmd==null||!cmd.Submit(terrain,tile,cells,amount,map,d))return true;
        __result=true;
        return false;
    }
}
