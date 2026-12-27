using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi.Core.Simulation;

namespace CoISimProfiler;

// UpdateEndForUi runs once per simulation batch. At stable 3x, halve ONLY
// the pipe colour/indicator cadence. Product collectors, movement data,
// last-visible transitions and all main-thread operations stay on cadence.
internal static class BeltVisual
{
    private const string Name="Mafi.Unity.Factory.Transports.InstancedChunkBasedTransportsRenderer";
    private sealed class State
    {
        public State() { }
        internal object? Movement, Colors, Flow;
        internal int Step, Pose;
        internal float Near, Far, Tight;
        internal bool Compatible, Primed, Deferred;
    }
    private static ConditionalWeakTable<object,State> states=new();
    private static Func<object,bool>? safeMovement;
    // Written only by the simulation thread. Report at the completed window
    // boundary before removing the patch and resetting its counters.
    private static long frames,deferred,inactive,topology,incompatible,cameraChanged,discontinuity,cadence;
    internal static string Report() => FormattableString.Invariant(
        $"belt_visual frames={frames} deferred={deferred} full={frames-deferred} inactive={inactive} topology={topology} incompatible={incompatible} camera={cameraChanged} discontinuity={discontinuity} cadence={cadence}");
    internal static void Reset()
    {
        states=new ConditionalWeakTable<object,State>();
        frames=deferred=inactive=topology=incompatible=cameraChanged=discontinuity=cadence=0;
    }
    private static void Require(bool ok)
    {
        if(!ok) throw new NotSupportedException("Unsupported transport renderer or patch conflict in BeltVisual.");
    }

    internal static void Install(Harmony h)
    {
        var type=AccessTools.TypeByName(Name);
        Require(CellOpt.Supported(type?.Module.ModuleVersionId,typeof(ISimLoopEvents).Module.ModuleVersionId));
        var parent=AccessTools.DeclaredMethod(type,"updateSimEnd");
        var prep=AccessTools.DeclaredMethod(type,"prepareTransportUpdates");
        var mb=AccessTools.DeclaredMethod(type,"updateBeltSimEnd").GetParameters()[0].ParameterType;
        Require(parent.GetMethodBody()?.GetILAsByteArray()?.Length==312 &&
                prep.GetMethodBody()?.GetILAsByteArray()?.Length==922);
        foreach(var method in new[]{prep,AccessTools.DeclaredMethod(type,"addBeltToGrid"),
            AccessTools.DeclaredMethod(type,"updateBeltSimEnd"),AccessTools.DeclaredMethod(mb,"SimUpdateEnd"),
            AccessTools.DeclaredMethod(mb,"updatePipeColor"),AccessTools.DeclaredMethod(mb,"updateFlowIndicators"),
            AccessTools.DeclaredMethod(type!.Assembly.GetType("Mafi.Unity.Factory.Transports.InstancedFluidIndicatorState",true),"PrepUpdate"),
            AccessTools.PropertyGetter(mb,"ColorIsFromProducts")})
            Require(method!=null && !(Harmony.GetPatchInfo(method)?.Owners.Count>0));
        var existing=Harmony.GetPatchInfo(parent);
        Require(existing==null || (existing.Prefixes.Count==0 && existing.Postfixes.Count==0 &&
            existing.Finalizers.Count==0 && existing.Transpilers.All(p=>p.PatchMethod.DeclaringType==typeof(CellOpt))));
        safeMovement=BuildMovementCheck(type!);
        Require(safeMovement(Array.CreateInstance(AccessTools.Field(type,"m_transportsWithMovementCache").FieldType.GetElementType()!,0)));
        Reset();
        try
        {
            h.Patch(prep,transpiler:new HarmonyMethod(typeof(BeltVisual),nameof(Prepare)));
            h.Patch(parent,transpiler:new HarmonyMethod(typeof(BeltVisual),nameof(Select)));
        }
        catch
        {
            h.Unpatch(parent,AccessTools.DeclaredMethod(typeof(BeltVisual),nameof(Select)));
            h.Unpatch(prep,AccessTools.DeclaredMethod(typeof(BeltVisual),nameof(Prepare)));
            Reset();
            throw;
        }
    }

    // A modded productless transport might also have moving sections.
    // Never reuse a stale moved-step count in SyncTextureOffsets. Verify
    // eligibility once per replacement array, not on every movement record.
    private static Func<object,bool> BuildMovementCheck(Type renderer)
    {
        var array=AccessTools.Field(renderer,"m_transportsWithMovementCache").FieldType;
        var item=array.GetElementType()!;
        var mb=AccessTools.Field(item,"Mb");
        var flag=AccessTools.Field(mb.FieldType,"m_renderProducts");
        Require(item.IsValueType && !mb.FieldType.IsValueType && flag.FieldType==typeof(bool));
        var dm=new DynamicMethod("BeltVisual_MovementOnly",typeof(bool),new[]{typeof(object)},renderer,true);
        var il=dm.GetILGenerator();
        var data=il.DeclareLocal(array);
        var i=il.DeclareLocal(typeof(int));
        var test=il.DefineLabel();
        var loop=il.DefineLabel();
        var fail=il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass,array);
        il.Emit(OpCodes.Stloc,data);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc,i);
        il.Emit(OpCodes.Br,test);
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldloc,data);
        il.Emit(OpCodes.Ldloc,i);
        il.Emit(OpCodes.Ldelema,item);
        il.Emit(OpCodes.Ldfld,mb);
        var owner=il.DeclareLocal(mb.FieldType);
        il.Emit(OpCodes.Stloc,owner);
        il.Emit(OpCodes.Ldloc,owner);
        il.Emit(OpCodes.Brfalse,fail);
        il.Emit(OpCodes.Ldloc,owner);
        il.Emit(OpCodes.Ldfld,flag);
        il.Emit(OpCodes.Brfalse,fail);
        il.Emit(OpCodes.Ldloc,i);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc,i);
        il.MarkLabel(test);
        il.Emit(OpCodes.Ldloc,i);
        il.Emit(OpCodes.Ldloc,data);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Blt,loop);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(fail);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        return (Func<object,bool>)dm.CreateDelegate(typeof(Func<object,bool>));
    }

    private static bool Begin(object renderer,ISimLoopEvents sim,bool rebuilt,bool changed,bool paused,
        object movement,object colors,object flow,int pose,float near,float far,float tight,bool planes)
    {
        var s=states.GetOrCreateValue(renderer);
        ++frames;
        s.Deferred=false;
        if(rebuilt || changed || paused || sim==null || sim.IsSimPaused || sim.SimSpeedMult!=3 ||
           movement==null || colors==null || flow==null || !planes || !(near>0) || !(far>0))
        {
            if(rebuilt || changed || movement==null || colors==null || flow==null) ++topology;
            else ++inactive;
            s.Primed=false;
            s.Movement=s.Colors=s.Flow=null;
            return false;
        }
        int step=sim.CurrentStep.Value;
        bool same=ReferenceEquals(movement,s.Movement) && ReferenceEquals(colors,s.Colors) &&
                  ReferenceEquals(flow,s.Flow);
        if(!same)
        {
            s.Movement=movement; s.Colors=colors; s.Flow=flow;
            s.Compatible=safeMovement!=null && safeMovement(movement);
        }
        // PoseVersion tracks exact camera position, rotation, projection
        // and PPM. Include the margin-dependent limits and reject jumps.
        bool defer=false;
        if(!same) ++topology;
        else if(!s.Compatible) ++incompatible;
        else if(s.Pose!=pose || s.Near!=near || s.Far!=far || s.Tight!=tight) ++cameraChanged;
        else if((long)step-s.Step!=3) ++discontinuity;
        else if(!s.Primed) ++cadence;
        else { defer=true; ++deferred; }
        s.Step=step; s.Pose=pose; s.Near=near; s.Far=far; s.Tight=tight;
        s.Primed=false;
        s.Deferred=defer;
        return defer;
    }

    private static bool Consume(object renderer)
    {
        if(!states.TryGetValue(renderer,out var s)) return false;
        bool skip=s.Deferred;
        s.Deferred=false;
        s.Primed=!skip && s.Movement!=null;
        return skip;
    }

    private static IEnumerable<CodeInstruction> Select(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        Require((c[1].operand as FieldInfo)?.Name=="m_beltGridDirty" &&
                (c[19].operand as MethodInfo)?.Name=="get_PoseVersion" &&
                c[20].opcode==OpCodes.Stloc_3 && c[21].opcode==OpCodes.Ldarg_0 &&
                (c[22].operand as FieldInfo)?.Name=="m_alwaysProcessMbs" &&
                (c[34].operand as MethodInfo)?.Name=="updateBeltSimEnd" &&
                c[38].opcode==OpCodes.Ldarg_0 && (c[39].operand as FieldInfo)?.Name=="m_nonEmptyCells");
        var type=((FieldInfo)c[1].operand).DeclaringType!;
        var camera=((MethodInfo)c[19].operand).DeclaringType!;
        var rebuilt=generator.DeclareLocal(typeof(bool));
        var grid=generator.DefineLabel();
        c[38].labels.Add(grid);
        var guard=new List<CodeInstruction>{
            new(OpCodes.Ldarg_0),new(OpCodes.Ldarg_0),CodeInstruction.LoadField(type,"m_simLoopEvents"),
            new(OpCodes.Ldloc,rebuilt)
        };
        foreach(var field in new[]{"m_transportMbsChanged","m_prepIsGamePaused","m_transportsWithMovementCache",
                "m_transportsWithPipeColorsCache","m_transportsWithFlowIndicatorsCache"})
        {
            guard.Add(new CodeInstruction(OpCodes.Ldarg_0));
            guard.Add(CodeInstruction.LoadField(type,field));
        }
        guard.AddRange(new CodeInstruction[]{
            new(OpCodes.Ldloc_3),new(OpCodes.Ldloc_1),new(OpCodes.Ldloc_2),
            new(OpCodes.Ldloc_0),CodeInstruction.LoadField(camera,"<TightMarginMeters>k__BackingField"),
            new(OpCodes.Ldloc_0),CodeInstruction.LoadField(camera,"m_hasPlanes"),
            CodeInstruction.Call(typeof(BeltVisual),nameof(Begin)),new(OpCodes.Brtrue,grid)
        });
        c.InsertRange(21,guard);
        c.InsertRange(2,new[]{new CodeInstruction(OpCodes.Dup),new CodeInstruction(OpCodes.Stloc,rebuilt)});
        return c;
    }

    private static IEnumerable<CodeInstruction> Prepare(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        Require(c.Count==309 && c[111].opcode==OpCodes.Ldloc_3 && c[129].opcode==OpCodes.Ldloc_S &&
                c[184].opcode==OpCodes.Ldloc_S && (c[130].operand as MethodInfo)?.Name=="Clear" &&
                (c[185].operand as MethodInfo)?.Name=="Clear" && c[308].opcode==OpCodes.Ret);
        // Movement snapshots have already been rebuilt normally. Clear
        // only this prep buffer's two index lists so the subsequent
        // unconditional Swap cannot resubmit a prior frame's records.
        var normal=generator.DefineLabel();
        var start=new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[111]);
        c[111].labels.Add(normal);
        c.InsertRange(111,new[]{
            start, CodeInstruction.Call(typeof(BeltVisual),nameof(Consume)),new CodeInstruction(OpCodes.Brfalse,normal),
            c[129].Clone(),c[130].Clone(),c[184].Clone(),c[185].Clone(),new CodeInstruction(OpCodes.Ret)
        });
        return c;
    }
}
