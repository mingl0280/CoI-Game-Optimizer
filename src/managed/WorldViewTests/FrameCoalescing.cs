using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Mafi.Collections;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Simulation;
using Mafi.Core.Vehicles;
using Mafi.Core.Vehicles.Excavators;
using Mafi.Core.Vehicles.TreeHarvesters;
using Mafi.Core.Vehicles.TreePlanters;
using Mafi.Core.Vehicles.Trucks;
using Mafi.Unity.Entities.Dynamic;

namespace CoISimProfiler;

// This experiment shares all the camera, pause, topology, highlight and
// product-lifetime guards in DeferredDisplay. Existing modes stay unchanged.
internal static partial class DeferredDisplay
{
    internal static bool FramesHeld => inFrame && hold && interval>1 &&
        generation==Volatile.Read(ref topology) && Volatile.Read(ref visualDirty)==0;
    internal static void SelectFrames(int period)
    {
        if(period<1 || period>24) throw new ArgumentOutOfRangeException(nameof(period));
        Select(period==1 ? 1 : 5,true,false);
        BasePanels(period>1);
        interval=period;
    }
}

internal static class FrameCoalescing
{
    // Bit 2 was the experimental cargo mode. Accept old flags without
    // installing any patch on TruckMb, attachments or cargo snapshots.
    internal const int Ground=1;
    private static readonly Type body=typeof(DynamicGroundEntityMb);
    private static Type Mb(string name)=>body.Assembly.GetType("Mafi.Unity.Vehicles."+name+"Mb",true)!;
    private static readonly Type truck=Mb("Truck"), excavator=Mb("Excavator"),
        planter=Mb("TreePlanter"), harvester=Mb("TreeHarvester");
    private static int available,mode;
    private static int calls,reused,road,unknown,spawn;

    // Call instead of Select(5) + BasePanels(true) when this arm is active.
    internal static void Select(int period,int flags=Ground)
    {
        if((flags&~3)!=0) throw new ArgumentOutOfRangeException(nameof(flags));
        DeferredDisplay.SelectFrames(period);
        mode=period==1 || (flags&Ground)==0 ? 0 : flags&available;
        BeginWindow();
    }
    internal static void BeginWindow()
    {
        calls=reused=road=unknown=spawn=0;
    }
    internal static string Report()=>FormattableString.Invariant(
        $"fc_cap={available} fc_flags={mode} fc_calls={calls} fc_pose={reused} fc_load=0 fc_road={road} fc_other={unknown} fc_spawn={spawn}");
    internal static void Reset()
    {
        mode=available=0;
        BeginWindow();
    }

    private static bool KeepPose(object owner,DrivingEntity vehicle,int priorFlags)
    {
        if((mode&Ground)==0 || !DeferredDisplay.FramesHeld) return false;
        ++calls;
        if((priorFlags&1)==0) { ++spawn; return false; }
        var type=owner.GetType();
        var entity=vehicle.GetType();
        if(!(type==truck && entity==typeof(Truck) ||
             type==excavator && entity==typeof(Excavator) ||
             type==planter && entity==typeof(TreePlanter) ||
             type==harvester && entity==typeof(TreeHarvester)) ||
             vehicle.SurfaceProvider?.GetType()!=typeof(VehicleSurfaceProvider))
        { ++unknown; return false; }
        // The road queries may populate lane caches and may or may not
        // evaluate Position3f. Run them unchanged, including transitions.
        if((priorFlags&2)!=0 || vehicle.IsDrivingOnRoad || vehicle.IsInRoadHeightTransition)
        { ++road; return false; }
        // On ordinary ground computeSimPose always evaluates this property.
        // It materializes m_height on the entity itself. Keep that read in
        // its original order even if no new display snapshot is needed.
        _=vehicle.Position3f;
        ++reused;
        return true;
    }
    // The base SyncUpdate swaps *value* snapshots unconditionally.
    // Copying the read-only synced value to the spare slot prevents old
    // alternating frames without modifying any sync or rendering callback.
    private static CodeInstruction[] Copy(Type t,FieldInfo prep)=>new[]{
        new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldarg_0),
        new CodeInstruction(OpCodes.Ldfld,AccessTools.DeclaredField(t,"m_sync")),
        new CodeInstruction(OpCodes.Stfld,prep)
    };
    private static IEnumerable<CodeInstruction> Pose(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=204 || (c[37].operand as FieldInfo)?.Name!="m_prevDirectionOnSim" ||
           (c[41].operand as FieldInfo)?.Name!="m_groundEntity" ||
           (c[42].operand as MethodInfo)?.Name!="captureSimSnapshot" ||
           !(c[43].operand is FieldInfo prep) || prep.Name!="m_prep" ||
           c[38].opcode!=OpCodes.Ldarg_0 || c[38].labels.Count!=0)
            throw new NotSupportedException("Unexpected ground snapshot");
        var original=generator.DefineLabel();
        c[38].labels.Add(original);
        var skipped=new List<CodeInstruction>{
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_0),c[41].Clone(),
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldflda,AccessTools.DeclaredField(body,"m_sync")),
            new CodeInstruction(OpCodes.Ldfld,AccessTools.DeclaredField(prep.FieldType,"m_flags")),
            CodeInstruction.Call(typeof(FrameCoalescing),nameof(KeepPose)),
            new CodeInstruction(OpCodes.Brfalse,original)
        };
        skipped.AddRange(Copy(body,prep));
        skipped.Add(new CodeInstruction(OpCodes.Ret));
        c.InsertRange(38,skipped);
        return c;
    }

    private static bool Original(MethodInfo? m,int length=0)=>m!=null &&
        (length==0 || m.GetMethodBody()?.GetILAsByteArray()?.Length==length) &&
        !(Harmony.GetPatchInfo(m)?.Owners.Count>0);
    private static bool Snapshot(Type t)
    {
        var prep=AccessTools.DeclaredField(t,"m_prep");
        return prep!=null && prep.FieldType.IsValueType && prep.FieldType==AccessTools.DeclaredField(t,"m_sync")?.FieldType;
    }
    // Install after DeferredDisplay. Foreign or unknown overrides degrade
    // to the earlier display cadence. No other mod's patch is displaced.
    internal static void Install(Harmony h)
    {
        Reset();
        if(!CellOpt.Supported(body.Module.ModuleVersionId,typeof(SimLoopEvents).Module.ModuleVersionId,
           typeof(LystStruct<int>).Module.ModuleVersionId)) return;
        var ground=AccessTools.DeclaredMethod(body,"SimUpdateEnd");
        if(!Original(ground,617) || !Original(AccessTools.DeclaredMethod(body,"SyncUpdate"),461) ||
           !Original(AccessTools.DeclaredMethod(body,"captureSimSnapshot"),92) ||
           !Original(AccessTools.DeclaredMethod(body,"shouldVehicleFollowRoadHeight"),70) ||
           !Original(AccessTools.DeclaredMethod(truck,"SimUpdateEnd"),161) || !Snapshot(body)) return;
        // TruckMb uses real-time cargo to choose the attachment in SyncUpdate.
        // FlatBedAttachmentMb collects that same cargo independently. Holding
        // either one alone can pair a non-countable product with a flatbed.
        h.Patch(ground,transpiler:new HarmonyMethod(typeof(FrameCoalescing),nameof(Pose)));
        available=Ground;
    }
}
