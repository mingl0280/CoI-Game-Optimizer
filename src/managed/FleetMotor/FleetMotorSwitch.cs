using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using CoISimProfiler;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Terrain;

internal sealed partial class FleetBridge
{
    // Selected at a world boundary. No worker reads this switch. Switching
    // a window never retires addresses, changes the roster or invalidates a
    // numeric result. The next accepted row must still pass every live check.
    private static volatile bool motorActive;
    private static int motorSites;
    internal static void InstallMotorSwitch(Harmony h)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline first");
        var m=motorPins;
        if(b.runner!=0||m==null||m.Mode!=4||m.Mark==null||b.through==null||b.cross==null)
            throw new NotSupportedException("Install Motor 4 before MotorSwitch");
        var target=AccessTools.DeclaredMethod(typeof(DynamicGroundEntity),"disruptSurfaceAt",new[]{typeof(Tile2i)});
        if(target==null)throw new MissingMethodException("Ground callback");
        motorActive=true;motorSites=0;
        h.Patch(RouteMethod(RouteT,"SimUpdateInternal"),transpiler:new HarmonyMethod(RouteB,nameof(MotorSwitchCall)){priority=Priority.Last-1000});
        h.Patch(target,transpiler:new HarmonyMethod(RouteB,nameof(MotorSwitchCall)){priority=Priority.Last-1000});
        if(motorSites!=3)throw new NotSupportedException("Missing MotorSwitch sites");
        SelectMotor(0);
    }

    internal static void SelectMotor(int mode)
    {
        if(mode!=0 && mode!=4)throw new ArgumentOutOfRangeException(nameof(mode));
        var m=motorPins;
        if(m==null || timeline==null || Volatile.Read(ref timeline.runner)!=0 || motorSites!=3)
            throw new InvalidOperationException("Select Motor only between updates");
        m.Mode=mode;
        m.Attempts=m.Applied=m.Pop=m.Check=m.Miss=m.Binds=m.Stale=m.Refusal=0;
        m.Stamps=m.Dry=m.Verified=0;
        WaveMotion.SelectMotorStamp(mode==4);
        motorActive=mode==4 && m.Fails==0;
    }

    private static IEnumerable<CodeInstruction> MotorSwitchCall(IEnumerable<CodeInstruction> instructions,
        MethodBase original,ILGenerator generator)
    {
        var src=instructions.ToList();
        bool truck=original.DeclaringType==RouteT;
        var target=truck?RouteMethod(RouteB,nameof(MotorAdvance)):RouteMethod(typeof(WaveMotion),"Stamp");
        int call=src.FindIndex(o=>o.Calls(target));
        if(call<0)return src; // underlying patches unload independently
        if(src.Count(x=>x.Calls(target))!=1)throw new NotSupportedException("Multiple Motor call sites");
        var enabled=new CodeInstruction(OpCodes.Ldsfld,RouteField(RouteB,nameof(motorActive)));
        var prefix=new CodeInstruction(OpCodes.Volatile);
        if(truck)
        {
            var direct=generator.DefineLabel();var result=generator.DefineLabel();
            // The live Truck operand is already on the stack; both calls
            // consume it and produce the same Boolean continuation value.
            prefix.MoveLabelsFrom(src[call]);
            src[call].labels.Add(direct);src[call+1].labels.Add(result);
            src.InsertRange(call,new[]{prefix,enabled,new CodeInstruction(OpCodes.Brtrue,direct),
                new CodeInstruction(OpCodes.Call,RouteMethod(RouteB,nameof(ThroughStep))),
                new CodeInstruction(OpCodes.Br,result)});
            motorSites|=1;
        }
        else
        {
            // Skip the entire injected terrain projection including every
            // argument read. Use the original StampHook failure destination.
            var terrain=RouteField(typeof(DynamicGroundEntity),"Terrain");
            int i=src.FindLastIndex(call,o=>o.opcode==OpCodes.Ldfld && Equals(o.operand,terrain))-1;
            if(i<0||src[i].opcode!=OpCodes.Ldarg_0||!src[i+2].opcode.Name!.StartsWith("stloc",StringComparison.Ordinal)||
               src[call+1].opcode!=OpCodes.Brfalse||src[call+2].opcode!=OpCodes.Ret||
               !src[call+3].labels.Contains((Label)src[call+1].operand))
                throw new NotSupportedException("Unexpected stamp projection");
            prefix.MoveLabelsFrom(src[i]);
            src.InsertRange(i,new[]{prefix,enabled,new CodeInstruction(OpCodes.Brfalse,src[call+1].operand)});
            motorSites|=2;
        }
        return src;
    }
}
namespace CoISimProfiler
{
    internal static partial class WaveMotion
    {
        internal static void SelectMotorStamp(bool enabled)
        {
            stampMode=enabled?1:0;
            stampTotal=stampDry=stampCalls=0;
        }
    }
}
