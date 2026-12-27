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
using Mafi.Collections.ImmutableCollections;
using Mafi.Core;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.PathFinding;
using Mafi.Core.Terrain;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.Trucks;
using Line=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Vehicles.Trucks.Truck>;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Mask=Mafi.Numerics.UInt128;

// Independent additions to the ordinary, current-step timeline. Workers see
// only geometry captured by Gather. No observer reads an uncommitted row.
internal sealed partial class FleetBridge
{
    internal const int StRows=1,StAhead=2,StJobs=4,StTracks=8,StFuse=16;
    private StrideState? stride;
    private sealed class StrideState
    {
        internal readonly int Mode;
        internal readonly WaveMotion.Strip[] Paths;
        internal int Prepared,Ready,Matched,Widened,Tracks,Goals,Skips,Cells;
        internal uint Warm;
        internal StrideState(int mode,int length)
        {
            Mode=mode;
            Paths=new WaveMotion.Strip[(mode&StRows)!=0 ? length : 0];
            for(int i=0;i<Paths.Length;++i)Paths[i]=new WaveMotion.Strip();
        }
    }
    private static readonly Type BridgeType=typeof(FleetBridge),PathType=typeof(PathFindingEntity),
        DrivingType=typeof(DrivingEntity),MotionType=typeof(WaveMotion);
    private static MethodInfo StrideMethod(Type t,string name)=>
        AccessTools.DeclaredMethod(t,name)??throw new MissingMethodException(t.Name,name);
    private static FieldInfo StrideField(Type t,string name)=>
        AccessTools.Field(t,name)??throw new MissingFieldException(t.Name,name);
    internal static string StrideReport()
    {
        var s=timeline?.stride;
        return s==null?"stride_mode=0":
            $"stride_mode={s.Mode} stride_eligible={s.Prepared} stride_plans={s.Ready} stride_clear={s.Matched} "+
            $"stride_jobs={s.Widened} stride_tracks={s.Tracks} stride_goal={s.Goals} stride_skip={s.Skips} stride_local={s.Cells}";
    }
    internal static void InstallStride(Harmony h,int mode)
    {
        var t=timeline??throw new InvalidOperationException("Install the timeline before stride");
        if(t.runner!=0 || !t.kernel.Overlap || t.stride!=null || mode<=0 || (mode&~31)!=0)
            throw new InvalidOperationException("Invalid stride configuration");
        // Timeline has pinned Mafi and Mafi.Core. Only pinned, unmodified
        // getters may be hoisted, fused or elided.
        void Check(Type type,params string[] names)
        {
            foreach(string name in names)
            {
                var list=AccessTools.GetDeclaredMethods(type).Where(m=>m.Name==name).ToArray();
                if(list.Length==0 || list.Any(m=>Harmony.GetPatchInfo(m)?.Owners.Count>0))
                    throw new NotSupportedException("Modified "+type.Name+"."+name);
            }
        }
        void Patch(Type type,string method,string body)
        {
            h.Patch(StrideMethod(type,method),transpiler:new HarmonyMethod(BridgeType,body){priority=Priority.Low});
        }
        if((mode&StRows)!=0)
        {
            if(t.readPhase!=null)throw new NotSupportedException("Stride reads during ordinary Gather");
            Check(typeof(CurrentFleet),"SolveRows");
            Check(MotionType,"Corridor");
            if(!WaveMotion.StrideRoutes())throw new NotSupportedException("Install corridor first");
        }
        if((mode&StAhead)!=0)
            Check(typeof(TerrainManager),"get_TileLayersData","get_TerrainWidth","get_Chunk8PerWidth");
        if((mode&StJobs)!=0)
        {
            var dispatcher=Harmony.GetPatchInfo(StrideMethod(typeof(Truck),"SimUpdateInternal"));
            if(dispatcher==null || !dispatcher.Transpilers.Any(p=>p.PatchMethod.DeclaringType==typeof(FleetDispatch)
                && p.PatchMethod.Name=="Status"))throw new NotSupportedException("Install dispatch Ground first");
            Check(typeof(FleetDispatch),"Traveling");
            foreach(var j in new[]{typeof(ChainedNavigationJob),typeof(CargoDeliveryJob),typeof(CargoPickUpJob),
                typeof(RefuelSelfJob),typeof(Line),typeof(NavigateToJob)})
                Check(j,"get_IsTrueJob");
        }
        if((mode&StTracks)!=0)
        {
            if(!WaveMotion.StrideTracks())throw new NotSupportedException("Install tracks first");
            Check(MotionType,"Ring");
        }
        if((mode&StFuse)!=0)
        {
            Check(PathType,"handleDrivingToDestination","maintainDrivingTargetFromPath");
            Check(DrivingType,"ShouldGetNextTarget","get_DrivingState","get_CurrentOrLastDrivingTarget",
                "reachedGoal","OnNewTile2iVisited","IsPathable");
            Check(typeof(SmoothDriver),"get_DistanceToFullStop");
            Check(typeof(ClearancePathabilityProvider),"IsPathable");
            Check(typeof(VehiclePathFindingParams),"ConvertToCornerTileSpace");
            if(!WaveMotion.StrideRoutes())throw new NotSupportedException("Install corridor first");
        }
        t.stride=new StrideState(mode,t.trucks.Length);
        if((mode&StRows)!=0)
        {
            Patch(BridgeType,"Gather",nameof(GatherPath));
            Patch(typeof(CurrentFleet),"SolveRows",nameof(BuildPath));
            Patch(MotionType,"Corridor",nameof(UsePath));
        }
        if((mode&StAhead)!=0)Patch(BridgeType,"Observe",nameof(AheadPatch));
        if((mode&StJobs)!=0)Patch(typeof(FleetDispatch),"Traveling",nameof(ExtendJobs));
        if((mode&StTracks)!=0)Patch(MotionType,"Ring",nameof(TracksPatch));
        if((mode&StFuse)!=0)
        {
            Patch(PathType,"handleDrivingToDestination",nameof(AdvancePatch));
            Patch(DrivingType,"OnNewTile2iVisited",nameof(VisitPatch));
            Patch(DrivingType,"SimUpdateInternal",nameof(EndPatch));
        }
    }

    private static IEnumerable<CodeInstruction> GatherPath(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        int i=c.FindLastIndex(op=>op.opcode==OpCodes.Stelem_I4);
        if(i<0 || c.Count(op=>op.opcode==OpCodes.Stelem_I4)!=3 || c[i].labels.Count!=0)
            throw new NotSupportedException("Gather slot map changed");
        // At this point the stack holds the slot map, roster row, and
        // worker index. Store it once and append a numeric path packet.
        c[i]=new CodeInstruction(OpCodes.Ldarg_0);
        c.Insert(i+1,new CodeInstruction(OpCodes.Call,StrideMethod(BridgeType,nameof(CapturePath))));
        return c;
    }
    private static readonly AccessTools.FieldRef<PathFindingEntity,Tile2i> RawTarget=Field<PathFindingEntity,Tile2i>("m_targetRaw");
    private static readonly AccessTools.FieldRef<DrivingEntity,Mask> Footprint=Field<DrivingEntity,Mask>("PathabilityMask");
    private static void CapturePath(int[] slots,int row,int slot,FleetBridge b)
    {
        slots[row]=slot;
        var s=b.stride!;
        var v=b.trucks[row];
        var r=s.Paths[slot];
        r.Length=0;
        if(!(v.PathabilityProvider is ClearancePathabilityProvider grid) || grid.GetType()!=typeof(ClearancePathabilityProvider))
            return;
        ref var path=ref Segment(v).Value.PathRawReversed;
        int n=path.Count;
        if(n==0)return;
        r.Length=n;
        r.A=RawTarget(v);r.B=path[n-1];
        r.C=n>1?path[n-2]:default;
        r.D=n>2?path[n-3]:default;
        r.E=n>3?path[n-4]:default;
        r.Width=grid.TerrainManager.Chunk8PerWidth;
        r.Mask=Footprint(v);
        ++s.Prepared;
    }
    private static IEnumerable<CodeInstruction> BuildPath(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        int i=c.FindLastIndex(op=>op.opcode==OpCodes.Ret);
        if(i<0 || c.Count(op=>op.opcode==OpCodes.Ret)!=1)throw new NotSupportedException("SolveRows return");
        c.InsertRange(i,new[]{new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[i]),
            new CodeInstruction(OpCodes.Ldarg_1),new CodeInstruction(OpCodes.Ldarg_2),
            new CodeInstruction(OpCodes.Call,StrideMethod(BridgeType,nameof(PreparePaths)))});
        return c;
    }
    private static void PreparePaths(CurrentFleet engine,int first,int last)
    {
        var b=timeline;
        if(b==null || !ReferenceEquals(engine,b.kernel))return;
        var paths=b.stride!.Paths;
        for(int i=first;i<last;i++)
        {
            ref var output=ref engine.Outputs[i];
            paths[i].Compile(output.Ready,output.Pop);
        }
    }
    private static IEnumerable<CodeInstruction> UsePath(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        Label keep=generator.DefineLabel();
        c[0].labels.Add(keep);
        c.InsertRange(0,new[]{new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Ldarg_2),new CodeInstruction(OpCodes.Ldarg_3),
            new CodeInstruction(OpCodes.Call,StrideMethod(BridgeType,nameof(ValidatePath))),
            new CodeInstruction(OpCodes.Brfalse,keep),new CodeInstruction(OpCodes.Ldc_I4_1),
            new CodeInstruction(OpCodes.Ret)});
        return c;
    }
    private static bool ValidatePath(IPathabilityProvider provider,Mask mask,Tile2i start,ref LystStruct<Tile2i> path)
    {
        var b=active;
        if(b==null || b.used>=b.count)return false;
        int slot=b.slots[b.used];
        if(slot<0 || !b.kernel.IsDone(slot))return false;
        var s=b.stride!;
        ++s.Ready;
        if(!s.Paths[slot].Validate(provider,mask,start,ref path))return false;
        ++s.Matched;
        return true;
    }

    private static IEnumerable<CodeInstruction> ExtendJobs(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        int i=c.FindIndex(x=>x.operand is MethodInfo m && m.Name=="get_First");
        if(i<2 || c[i-1].opcode!=OpCodes.Ldarg_1 || c[i].labels.Count!=0 || c.Skip(i).Any(op=>op.blocks.Count!=0))
            throw new NotSupportedException("Truck queue signature changed");
        c.RemoveRange(i,c.Count-i);
        c.Add(new CodeInstruction(OpCodes.Ldarg_0));
        c.Add(new CodeInstruction(OpCodes.Call,StrideMethod(BridgeType,nameof(KnownJobs))));
        c.Add(new CodeInstruction(OpCodes.Ret));
        return c;
    }
    // A moving vehicle with a queue of false jobs still has an active
    // engine. Only inspect built-in, pure IsTrueJob properties. Foreign
    // jobs retain their original virtual call order and side effects.
    private static bool KnownJobs(Queueue<VehicleJob> jobs,Truck truck)
    {
        int n=jobs.Count;
        for(int k=0;k<n;++k)
        {
            var j=jobs[k];
            var type=j.GetType();
            if(type==typeof(Line) || type==typeof(NavigateToJob))
            {
                if(!j.IsTrueJob)continue;
                if(k==0)return true;
            }
            else if(type!=typeof(ChainedNavigationJob) && type!=typeof(CargoPickUpJob) &&
                    type!=typeof(CargoDeliveryJob) && type!=typeof(RefuelSelfJob))return false;
            ++timeline!.stride!.Widened;
            return true;
        }
        if(truck.Speed.IsZero)return false;
        ++timeline!.stride!.Widened;
        return true;
    }
    private static IEnumerable<CodeInstruction> AheadPatch(IEnumerable<CodeInstruction> instructions)
    {
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Call,StrideMethod(BridgeType,nameof(Ahead)));
        foreach(var op in instructions)yield return op;
    }
    // Touch only validated, live simulation arrays on the simulation thread.
    // The mixed value never contributes to a result or an eligibility gate.
    private void Ahead()
    {
        int i=used+6;
        if(i>=count)return;
        var v=trucks[i];
        if(slots[i]<0 || !(v.PathabilityProvider is ClearancePathabilityProvider grid))return;
        var t=grid.TerrainManager;
        var a=v.GroundPositionTile2i;
        int width=t.TerrainWidth;
        int cell=a.Y*width+a.X;
        var world=t.TileLayersData;
        if((uint)(cell-width)>=(uint)world.Length || (uint)(cell+width)>=(uint)world.Length)return;
        uint bits=world[cell].First.RawData^world[cell-width].First.RawData^world[cell+width].First.RawData;
        var b=RawTarget(v);
        var live=WaveMotion.Touch(grid,b)^WaveMotion.Touch(grid,a);
        stride!.Warm^=bits^live;
    }
    private static IEnumerable<CodeInstruction> TracksPatch(IEnumerable<CodeInstruction> instructions)
    {
        // Keep the pinned, ordered centre and surfacing test from the base
        // Tracks patch. Emit each live ring in exactly the original order.
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Ldarg_1);
        yield return new CodeInstruction(OpCodes.Ldarg_2);
        yield return new CodeInstruction(OpCodes.Ldarg_3);
        yield return new CodeInstruction(OpCodes.Ldarg_S,(byte)4);
        yield return new CodeInstruction(OpCodes.Ldarg_S,(byte)5);
        yield return new CodeInstruction(OpCodes.Call,StrideMethod(MotionType,"LiveRing"));
        yield return new CodeInstruction(OpCodes.Ret);
    }
    internal static void FixedAmount(int count)
    {
        if(active!=null)active.stride!.Tracks+=count;
    }

    // Fuse waypoint maintenance with the numeric lane. The live navigation
    // goal is always checked after the pop, and before path or pose commit.
    // A changed speed, target, model, or road forces native maintenance.
    private static IEnumerable<CodeInstruction> AdvancePatch(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=165 || (c[18].operand as MethodInfo)?.Name!="maintainDrivingTargetFromPath" ||
           c[19].opcode!=OpCodes.Brtrue || !c[103].labels.Contains((Label)c[19].operand))
            throw new NotSupportedException("Navigation update changed");
        Label keep=generator.DefineLabel();c[16].labels.Add(keep);
        var terrain=StrideField(PathType,"m_currentTerrainPathSegment");
        var ship=StrideField(PathType,"m_currentShipPathSegment");
        c.InsertRange(16,new[]{
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldflda,terrain),
            new CodeInstruction(OpCodes.Call,StrideMethod(terrain.FieldType,"get_HasValue")),new CodeInstruction(OpCodes.Brfalse,keep),
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldflda,ship),
            new CodeInstruction(OpCodes.Call,StrideMethod(ship.FieldType,"get_HasValue")),new CodeInstruction(OpCodes.Brtrue,keep),
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Call,StrideMethod(BridgeType,nameof(Continues))),
            new CodeInstruction(OpCodes.Brtrue,c[19].operand)});
        return c;
    }
    private static bool Continues(PathFindingEntity v)
    {
        var b=active;
        if(b==null || b.used>=b.count || !ReferenceEquals(b.trucks[b.used],v))return false;
        int i=b.slots[b.used];
        if(i<0 || !b.kernel.IsDone(i))return false;
        ref var a=ref b.kernel.Outputs[i];
        if(!a.Ready || a.Pop || !v.IsDriving || v.IsDrivingOnRoad || Approaching(v))return false;
        ref var p=ref b.kernel.Inputs[i];
        var engine=Motor(v);
        ref var t=ref b.kernel.Fleet[i];
        if(v.Position2f!=p.Start || v.CurrentOrLastDrivingTarget!=p.Goal ||
           engine.Speed!=p.Speed || Brake(engine)!=t.Brake || v.Prototype.EntitySize.X.HalfFast!=t.HalfSize)return false;
        ++b.stride!.Goals;
        return true;
    }
    private static IEnumerable<CodeInstruction> VisitPatch(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=15 || !c[5].Calls(StrideMethod(DrivingType,"IsPathable")))throw new NotSupportedException("Tile visit");
        var ok=generator.DefineLabel();c[7].labels.Add(ok);
        c.InsertRange(3,new[]{new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Call,StrideMethod(BridgeType,nameof(OldTile))),new CodeInstruction(OpCodes.Brtrue,ok)});
        return c;
    }
    private static bool OldTile(DrivingEntity v,Tile2i tile)
    {
        if(active==null || !(v is Truck) || !WaveMotion.ProveOld(v.PathabilityProvider,Footprint(v),tile))return false;
        ++active.stride!.Cells;
        return true;
    }
    private static IEnumerable<CodeInstruction> EndPatch(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        int i=c.FindIndex(x=>x.operand is MethodInfo m && m.Name=="reachedGoal");
        if(i<13 || (c[i-11].operand as FieldInfo)?.Name!="DrivingTarget" || c[i+1].opcode!=OpCodes.Brfalse)
            throw new NotSupportedException("Goal distance changed");
        c.InsertRange(i-12,new[]{new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[i-12]),
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldfld,StrideField(DrivingType,"m_targetTolerance")),
            new CodeInstruction(OpCodes.Call,StrideMethod(BridgeType,nameof(Far))),
            new CodeInstruction(OpCodes.Brtrue,c[i+1].operand)});
        return c;
    }
    private static bool Far(DrivingEntity v,RelTile1f tolerance)
    {
        if(active==null || !(v is Truck))return false;
        var delta=v.CurrentOrLastDrivingTarget-v.Position2f;
        int x=delta.X.RawValue,y=delta.Y.RawValue,r=tolerance.Value.RawValue;
        if((uint)(x+65536)>131072 || (uint)(y+65536)>131072 || (uint)r>65536)return false;
        // Keep the native square root in the boundary band.
        if((long)x*x+(long)y*y<=(long)(r+64)*(r+64))return false;
        ++active.stride!.Skips;
        return true;
    }
}
