using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using CoISimProfiler;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Entities.Static;
using Mafi.Core.PathFinding;
using Mafi.Core.PathFinding.Goals;
using Mafi.Core.Products;
using Mafi.Core.Terrain;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.Trucks;
using Grid=Mafi.Core.PathFinding.ClearancePathabilityProvider;
using Dock=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Entities.Dynamic.Vehicle>;
using Line=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Vehicles.Trucks.Truck>;

internal sealed unsafe partial class FleetBridge
{
    private static MotorPins? motorPins;
    internal static string MotorReport()
    {
        var p=motorPins;
        return p==null?"fm_mode=0":$"fm_mode={p.Mode} fm_pins={p.Valid} fm_attempt={p.Attempts} fm_apply={p.Applied} fm_pop={p.Pop} "+
            $"fm_checked={p.Check} fm_miss={p.Miss} fm_bind={p.Binds} fm_reset={p.Stale} fm_ref={p.Refusal} fm_mismatch={p.Fails} "+
            $"fm_stamps={p.Stamps} fm_dry={p.Dry} fm_verified={p.Verified}";
    }
    internal static void ResetMotor()
    {
        if(motorPins==null)return;
        if(timeline?.runner!=0 && timeline!=null)throw new InvalidOperationException("Motor in use");
        motorPins.Dispose();motorPins=null;
    }
    internal static void InstallMotor(Harmony h,Func<string,IntPtr> resolve,int mode)
    {
        if(mode==0)return;
        var b=timeline??throw new InvalidOperationException("Install Timeline first");
        if(b.runner!=0||b.through==null||b.cross==null||motorPins!=null||mode<1||mode>4 ||
            !RouteField(typeof(Grid),"m_data").IsInitOnly||!RouteField(typeof(Grid),"m_chunkPfData").IsInitOnly)
            throw new NotSupportedException("Motor requires Through + Connections");
        foreach(string n in new[]{"get_MinOnLimits","get_MaxOnLimitsExcl","get_Chunk8PerWidth","IsOffLimitsOrInvalid","GetChunk8Index"})
        {
            var found=AccessTools.GetDeclaredMethods(typeof(TerrainManager)).Where(x=>x.Name==n).ToArray();
            if(found.Length==0||found.Any(x=>Harmony.GetPatchInfo(x)?.Owners.Count>0))throw new NotSupportedException("Modified terrain "+n);
        }
        WaveMotion.PrepareBoard();
        motorPins=new MotorPins(b.trucks.Length,resolve,mode);
        try
        {
            h.Patch(RouteMethod(RouteB,nameof(MotorStatus)),transpiler:new HarmonyMethod(RouteB,nameof(BuildMotorStatus)));
            h.Patch(RouteMethod(RouteB,nameof(MotorAdvance)),transpiler:new HarmonyMethod(RouteB,nameof(DirectThrough)));
            h.Patch(RouteMethod(RouteT,"SimUpdateInternal"),transpiler:new HarmonyMethod(RouteB,nameof(MotorCalls)){priority=Priority.Last-900});
            if(mode>=3)
            {
                WaveMotion.MotorTracks(h);
                h.Patch(RouteMethod(typeof(WaveMotion),"Stamp"),prefix:new HarmonyMethod(RouteB,nameof(MotorStamp)));
            }
        }
        catch {ResetMotor();throw;}
    }
    private static IEnumerable<CodeInstruction> MotorCalls(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        var site=c.SingleOrDefault(x=>x.Calls(RouteMethod(RouteB,nameof(ThroughStep))));
        if(site!=null)site.operand=RouteMethod(RouteB,nameof(MotorAdvance));
        return c;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MotorStatus(Truck truck,int hash,ref Finish row,bool pop)=>throw new NotSupportedException();
    private static IEnumerable<CodeInstruction> BuildMotorStatus(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=BuildThroughStatus(instructions,generator).ToList();
        int i=c.FindIndex(x=>x.Calls(RouteMethod(RouteB,nameof(ApplyFinal))));
        if(i<2||c[i-2].opcode!=OpCodes.Ldarg_0||c[i-1].opcode!=OpCodes.Ldarg_2||
           c.Skip(i-2).Take(3).Any(x=>x.labels.Count!=0))throw new NotSupportedException("Status continuation");
        c.RemoveRange(i-2,3);return c;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool MotorAdvance(Truck v)
    {
        var b=active;
        var m=motorPins;
        if(m==null || b==null || m.Fails!=0 || !WaveMotion.InMotorThread())return ThroughStep(v);
        if(b.used>=b.count || !ReferenceEquals(v,b.trucks[b.used]))return false;
        int rank=b.used,i=b.slots[rank];
        if(i<0 || !b.kernel.IsDone(i))return false;
        ref var a=ref b.kernel.Outputs[i];
        if(!a.Ready || !v.IsSpawned || !v.IsEnabled || !Ordinary(v) || v.IsFuelTankEmpty)return false;
        var seg=Segment(v).Value;
        if(seg==null)return false;
        var jobs=RouteQueue(RouteJobs(v));
        if(jobs.IsEmpty)return false;
        var first=jobs.First;
        var kind=first.GetType();
        if((kind!=typeof(Dock) && kind!=typeof(Line) && kind!=typeof(NavigateToJob)) || !first.IsTrueJob)return false;
        ref var t=ref b.kernel.Fleet[i];
        ref var p=ref b.kernel.Inputs[i];
        var motor=Motor(v);var steering=Steering(v);
        if(!ReferenceEquals(b.models[i],v.DrivingData)||((DrivingEntity)v).Prototype.EntitySize.X.HalfFast!=t.HalfSize||
           p.Start!=v.Position2f || !ThroughGate(v,out int hash))return false;
        if(!(v.PathabilityProvider is Grid grid) || grid.GetType()!=typeof(Grid))return false;
        var q=b.through!;
        var goal=RawCache.Goal(v).Value;
        if(goal==null)return false;
        var before=p.Start.Tile2i;
        var path=seg.PathRawReversed;
        var start=RawTarget(v);
        if(a.Pop)
        {
            var length=p.Start.DistanceSqrTo(a.Goal);
            if(path.Count==0 || path.Count!=p.Remaining || path.Last!=p.RawNext || length>=q.Distance || length>1024 ||
                v.PathFindingParams.ConvertToCenterTileSpace(p.RawNext)!=a.Goal)return false;
            --ReadMap.Count(ref path);
            start=p.RawNext;
        }
        MotorTrial x=default;
        if(ThroughFields.PathTile(v)!=before)
        {
            if(goal is StaticEntityVehicleGoal station)
            {
                if(!(RawCache.Owner(station).Value is StaticEntity target) ||
                    seg.GetType()!=typeof(VehicleTerrainPathSegment) ||
                    RoadObstructed(seg.NextSegment.Value as VehicleRoadPathSegment))return false;
                var type=target.GetType();
                if(q.Stations[rank]!=type)
                {
                    if(type.Module!=RouteT.Module)return false;
                    q.Stations[rank]=type;
                }
                if(target.IsDestroyed || ThroughFields.At(station)!=target.CenterTile)return false;
            }
            else if(!MovingGoal(goal,v,seg))return false;
            if(!path.IsEmpty)
            {
                x.Start=start;x.Targets=path.Count;x.A=path.Last;
                if(path.Count>1)x.B=path[path.Count-2];
                if(path.Count>2)x.C=path[path.Count-3];
            }
        }
        ++m.Attempts;
        if(m.World==null&&!m.BindMap(grid))return ThroughStep(v);
        if(!m.IsCurrent(grid))return ThroughStep(v);
        ref var view=ref m.Slots[rank];
        if((!ReferenceEquals(view.Vehicle,v)||!ReferenceEquals(view.Motor,motor)||
            !ReferenceEquals(view.Wheel,steering)||!ReferenceEquals(view.Model,v.DrivingData)) &&
            !m.BindCar(rank,v,motor,steering,v.DrivingData))return ThroughStep(v);
        x.Car=view.Card;
        x.Check=a.Pop||!Ignore(v)?1:0;
        x.Probe=a.Probe;x.Before=before;x.Foot=Footprint(v);x.Single=Single(v).ValueLow;
        x.Tolerance=(a.Pop?q.Tolerance:EndFields.Tolerance(v)).Value.RawValue;
        bool shadow=(m.Mode&1)!=0;
        x.Apply=shadow||a.Pop?0:1;
        var terrain=grid.TerrainManager;
        var map=m.Board;
        map->Min=terrain.MinOnLimits;map->Max=terrain.MaxOnLimitsExcl;
        if(map->Width!=terrain.Chunk8PerWidth || map->Min.X<0 || map->Min.Y<0 ||
            map->Max.X>map->Width*8 || map->Max.Y>65536)return ThroughStep(v);
        int code;
        var s=b.final!;
        fixed(CurrentFleet.Tune* tuning=&t)
        fixed(CurrentFleet.Packet* packet=&p)
        fixed(Finish* rows=&s.Rows[i*2])
        {
            x.Tune=tuning;x.Packet=packet;x.Rows=rows;
            int retries=0;
            do{
                code=RunMotor(m,map,&x);
                if(code!=0 || x.Need<0)break;
                ++m.Miss;
            }while(++retries<=48&&m.BindChunk(x.Need));
        }
        if(code==0){++m.Refusal;return ThroughStep(v);}
        ref var row=ref s.Rows[2*i+code-1];
        ++m.Applied;
        if(a.Pop)++m.Pop;
        if(shadow)
        {
            ++m.Check;
            int prior=b.Occupied;
            bool ok=ThroughStep(v);
            if(!ok || b.Occupied-prior!=code-1 || v.Position2f!=row.At || v.Direction!=row.Heading ||
                motor.Speed!=row.Speed || steering.Speed!=row.Wheel)++m.Fails;
            return ok;
        }
        ++q.Seen;++q.Travel;++q.Healthy;++q.Map;
        p.Start=row.At;p.Heading=row.Heading;p.Speed=row.Speed;p.Wheel=row.Wheel;
        if(a.Pop){p.Goal=a.Goal;p.Limit=a.Limit;p.Terminal=a.Terminal;++b.Replans;++q.Pop;}
        p.Remaining=path.Count;if(p.Remaining>0)p.RawNext=path.Last;
        b.ledger![rank]=new Consumed{Epoch=b.Frames+2,Source=i,Id=v.Id.Value};++b.saved;
        b.slots[rank]=-1;b.observed![rank]=v;b.used=rank+1;
        ++b.Applied;++q.Commit;++s.Planned;++s.NoEvent;
        if(code==2)++b.Occupied;
        if(row.Crossed)++s.Crossings;
        if(a.Pop)ThroughStatus(v,hash,ref row,true);
        else MotorStatus(v,hash,ref row,false);
        return true;
    }
    private static int RunMotor(MotorPins pins,PinGrid* map,MotorTrial* x)=>pins.Step(map,x);
    private static bool MotorStamp(TerrainManager terrain,Tile2iAndIndex tile,TileMaterialLayers[] cells,
        Percent[] amount,TerrainMaterialSlimId[] map,ThicknessTilesF[] d,ref bool __result)
    {
        var m=motorPins;
        if(m==null||m.Mark==null||m.Fails!=0||active==null||d==null||d.Length<2||d.Length>3||
            cells==null||map==null||amount==null||amount.Length<map.Length||map.Length==0)return true;
        int width=terrain.TerrainWidth,r=d.Length-1;
        if(width<=2*r || width>65535 || tile.X<r || tile.Y<r || tile.X+r>=width ||
            tile.IndexRaw<r*(width+1)||tile.IndexRaw!=unchecked(tile.Y*width+tile.X) ||
            tile.IndexRaw>cells.Length-1-r*(width+1))return true;
        for(int i=0;i<d.Length;++i)if((uint)(d[i].Value.RawValue-1)>=99999)return true;
        ++m.Stamps;
        int depth=TerrainManager.MAX_DISRUPTION_DEPTH.Value.RawValue;
        fixed(TileMaterialLayers* center=&cells[tile.IndexRaw])
        fixed(TerrainMaterialSlimId* ids=map)
        fixed(Percent* mult=amount)
            if(m.Mark(center,width,r,ids,mult,map.Length,depth)!=1)return true;
        ++m.Dry;
        if((m.Mode&1)!=0)
        {
            ++m.Verified;
            for(int y=-r;y<=r;++y)for(int x=-r;x<=r;++x)
            {
                ref var cell=ref cells[tile.IndexRaw+y*width+x];
                int id=(int)(cell.First.RawData&255);
                if(id>=map.Length || (amount[id].RawValue!=0 &&
                  !(cell.Count>0 && map[id].Value==id && (cell.First.RawData>>8)>=depth)))++m.Fails;
            }
            return true;
        }
        __result=true;
        return false;
    }
}
namespace CoISimProfiler
{
    internal static partial class WaveMotion
    {
        internal static bool InMotorThread()=>owner==System.Threading.Thread.CurrentThread.ManagedThreadId;
        internal static void MotorTracks(Harmony h)
        {
            var m=Find(Ground,"disruptSurfaceAt",new[]{typeof(Tile2i)});
            var p=Harmony.GetPatchInfo(m);
            if(p==null || !p.Transpilers.Any(x=>x.PatchMethod==Find(typeof(WaveMotion),nameof(StampHook))))InstallStamp(h,1);
        }
    }
}
