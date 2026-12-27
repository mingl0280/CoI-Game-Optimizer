using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Vehicles;
using Mafi.Core.Vehicles.Trucks;
using Mafi.Unity.Entities.Dynamic;
using Mafi.Unity.Vehicles;

namespace CoISimProfiler;

internal static partial class DeferredDisplay
{
    // Enter checks exact +3 progression before permitting FramesHeld.
    // 'step' is the previous finished display pass until Leave.
    internal static int MirrorStep=>step;
    internal static bool ConsecutiveMirror=>streak>0;
}

// Once CartSnapshot and FrameCoalescing duplicate both sides of every
// value pair, further swaps are idempotent until a fresh simulation
// snapshot or a different object arrives. The identity key includes
// both the owner and its pooled attachment. A hash collision only misses.
internal static class CartMirror
{
    private static readonly Type body=typeof(DynamicGroundEntityMb);
    private static readonly Type truck=body.Assembly.GetType("Mafi.Unity.Vehicles.TruckMb",true)!;
    private static int mode,available,ready,attempts,hits,misses,changed;
    private struct Slot
    {
        internal object? Body;
        internal Truck? Owner;
        internal AttachmentMb? Attachment;
        internal int Step;
    }
    private static readonly Slot[] slots=new Slot[4096];
    internal static void BeginWindow()=>ready=attempts=hits=misses=changed=0;
    internal static void Select(int flags)
    {
        if((uint)flags>1) throw new ArgumentOutOfRangeException(nameof(flags));
        mode=flags&available;
        Array.Clear(slots,0,slots.Length);
        BeginWindow();
    }
    internal static void Reset(){available=0; Select(0);}
    internal static string Report()=>FormattableString.Invariant(
        $"cm_cap={available} cm_mode={mode} cm_seed={ready} cm_try={attempts} cm_hit={hits} cm_miss={misses} cm_change={changed}");

    private static bool Reuse(object mb,Truck owner,DrivingEntity ground,Option<AttachmentMb> attached,
        ref float previous,ref float turn)
    {
        if(!DeferredDisplay.FramesHeld || !DeferredDisplay.ConsecutiveMirror) return false;
        ++attempts;
        ref var item=ref slots[owner.Id.Value&4095];
        if(item.Step+3!=DeferredDisplay.MirrorStep || !ReferenceEquals(mb,item.Body) ||
           !ReferenceEquals(owner,item.Owner) || !ReferenceEquals(ground,owner) ||
           !ReferenceEquals(attached.ValueOrNull,item.Attachment))
        { ++misses; return false; }
        if(!owner.IsSpawned || owner.SurfaceProvider?.GetType()!=typeof(VehicleSurfaceProvider) ||
           owner.IsDrivingOnRoad || owner.IsInRoadHeightTransition)
        { item=default; ++changed; return false; }
        // Preserve all remaining live reads and writes in the original
        // order. Position3f can materialize a lazy simulation height.
        float angle=owner.Direction.Degrees.ToFloat();
        turn=MafiMath.Abs(previous-angle);
        previous=angle;
        _=owner.Position3f;
        item.Step=DeferredDisplay.MirrorStep;
        ++hits;
        return true;
    }
    private static void Mark(object mb,Truck owner,DrivingEntity ground,Option<AttachmentMb> attached)
    {
        if(!ReferenceEquals(owner,ground) || owner.GetType()!=typeof(Truck) || mb.GetType()!=truck) return;
        ref var item=ref slots[owner.Id.Value&4095];
        item.Body=mb;
        item.Owner=owner;
        item.Attachment=attached.ValueOrNull;
        item.Step=DeferredDisplay.MirrorStep;
        ++ready;
    }
    private static IEnumerable<CodeInstruction> Pair(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        int hold=c.FindIndex(x=>x.operand is MethodInfo m && m.DeclaringType==typeof(CartSnapshot) && m.Name=="Hold");
        if(hold==-1 && available==0) return c;
        if(hold<7 || (c[1].operand as MethodInfo)?.DeclaringType!=body ||
            c[hold+1].opcode!=OpCodes.Brfalse || c[hold+5].opcode!=OpCodes.Stfld ||
            (c[hold+5].operand as FieldInfo)?.Name!="m_prep" || c[hold+6].opcode!=OpCodes.Ret)
            throw new NotSupportedException("Missing paired cart hold");
        List<CodeInstruction> Header(Label fallback)
        {
            var add=new List<CodeInstruction>();
            foreach(var t in new[]{typeof(CartMirror),typeof(FrameCoalescing),typeof(CartSnapshot)})
            {
                add.Add(CodeInstruction.LoadField(t,"mode"));
                add.Add(new CodeInstruction(OpCodes.Brfalse,fallback));
            }
            add.Add(new CodeInstruction(OpCodes.Ldarg_0));
            foreach(var item in new[]{(truck,"m_truck"),(body,"m_groundEntity"),(truck,"m_attachment")})
            {
                add.Add(new CodeInstruction(OpCodes.Ldarg_0));
                add.Add(CodeInstruction.LoadField(item.Item1,item.Item2));
            }
            return add;
        }
        var finish=generator.DefineLabel();
        c[hold+6].labels.Add(finish);
        var stamp=Header(finish);
        stamp.Add(CodeInstruction.Call(typeof(CartMirror),nameof(Mark)));
        c.InsertRange(hold+6,stamp);
        var original=generator.DefineLabel();
        c[0].labels.Add(original);
        var check=Header(original);
        foreach(string field in new[]{"m_prevDirectionOnSim","m_turnRateOnSim"})
        {
            check.Add(new CodeInstruction(OpCodes.Ldarg_0));
            check.Add(CodeInstruction.LoadField(body,field,true));
        }
        check.Add(CodeInstruction.Call(typeof(CartMirror),nameof(Reuse)));
        check.Add(new CodeInstruction(OpCodes.Brfalse,original));
        check.Add(new CodeInstruction(OpCodes.Ret));
        c.InsertRange(0,check);
        return c;
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Truck).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        bool Only(Type t,Type patch)
        {
            var p=Harmony.GetPatchInfo(AccessTools.DeclaredMethod(t,"SimUpdateEnd"));
            return p!=null && p.Transpilers.Count==1 && p.Transpilers[0].PatchMethod.DeclaringType==patch &&
                p.Prefixes.Count+p.Postfixes.Count+p.Finalizers.Count==0;
        }
        if(!Only(body,typeof(FrameCoalescing)) || !Only(truck,typeof(CartSnapshot))) return;
        foreach(string name in new[]{"get_Id","get_IsSpawned","get_Direction","get_Position3f","get_IsDrivingOnRoad",
            "get_IsInRoadHeightTransition"})
            if(Harmony.GetPatchInfo(AccessTools.Method(typeof(Truck),name))?.Owners.Count>0) return;
        foreach(var type in new[]{truck,body})
            foreach(var method in AccessTools.GetDeclaredMethods(type).Where(m=>m.Name=="SyncUpdate" ||
                m.Name=="RenderUpdate" || m.Name=="RenderUpdateAfterSync" || m.Name=="setupAttachment" ||
                m.Name=="setAttachment" || m.Name=="removeAttachment"))
                if(Harmony.GetPatchInfo(method)?.Owners.Count>0) return;
        h.Patch(AccessTools.DeclaredMethod(truck,"SimUpdateEnd"),
            transpiler:new HarmonyMethod(typeof(CartMirror),nameof(Pair)){priority=Priority.Last});
        available=1;
    }
}
