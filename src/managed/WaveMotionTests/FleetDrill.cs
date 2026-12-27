using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using CoISimProfiler;

// Reuse the existing mutually exclusive Slice timer. Break the compiled
// route into the same broad regions as a regular update. Restore Status on
// all exits so a rejected proposal can never donate its time to the next
// phase of the original controller. No clock read outside a warm survey.
internal sealed partial class FleetBridge
{
    private int drillSites;
    internal static string DrillReport()=>$"drill_sites={timeline?.drillSites??0}";
    internal static void InstallDrill(Harmony h)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline first");
        if(b.through==null || b.phases==null || b.drillSites!=0 || b.runner!=0)
            throw new NotSupportedException("Install Through and Slice first");
        void Hook(string name)=>h.Patch(RouteMethod(RouteB,name),
            transpiler:new HarmonyMethod(RouteB,nameof(DrillSlots)){priority=Priority.Last-200});
        b.drillSites=1;
        Hook(nameof(ThroughStep));
        if(((b.trace?.Enabled??0)&1)==0)Hook(nameof(ThroughStatus));
    }
    private static IEnumerable<CodeInstruction> DrillSlots(IEnumerable<CodeInstruction> instructions,
        MethodBase original,ILGenerator generator)
    {
        var src=instructions.ToList();
        var b=timeline;
        if(b==null || b.drillSites<=0)return src;
        bool outer=original.Name==nameof(ThroughStep);
        bool Field(CodeInstruction op,string name)=>op.operand is FieldInfo f && f.Name==name;
        if(outer && !src.Any(x=>Field(x,"m_speedDriver")))return src;
        if(!outer && !src.Any(x=>Field(x,"m_timeSinceEngineIdle")))return src;
        var enter=new Dictionary<int,Cut>();
        void At(int i,Cut stage)
        {
            if(i<0 || i>=src.Count || (i>0 && src[i-1].opcode.OpCodeType==OpCodeType.Prefix))
                throw new NotSupportedException("Unrecognized through phase "+stage);
            enter[i]=stage;
        }
        int First(string field)=>src.FindIndex(x=>Field(x,field));
        int Method(Type type,string name)=>src.FindIndex(x=>x.opcode==OpCodes.Call &&
            x.operand is MethodInfo m && m.Name==name && m.DeclaringType==type);
        if(outer)
        {
            At(First(nameof(ThroughState.Travel)),Cut.Gate);
            At(First(nameof(ThroughState.Healthy)),Cut.Route);
            At(First("m_pathCheckTile"),Cut.Goal);
            At(Method(typeof(WaveMotion),"Corridor"),Cut.Path);
            int probe=First("m_doNotSlowDownForObstacles");
            At(src.FindLastIndex(probe,x=>Field(x,nameof(CurrentFleet.ActionPair.Pop))),Cut.Probe);
            At(First(nameof(ThroughState.Map)),Cut.Pose);
            At(src.FindIndex(x=>x.opcode==OpCodes.Stfld && Field(x,nameof(CurrentFleet.Packet.Start))),Cut.Seal);
            int tail=Method(RouteB,nameof(ThroughStatus));
            At(tail>=0?tail:First("m_timeSinceEngineIdle"),Cut.Tail);
            for(int i=0;i<src.Count;++i)if(src[i].opcode==OpCodes.Ret)At(i,Cut.Status);
        }
        int ground=Method(CG,"SimUpdateInternal");
        if(ground>=0)At(ground,Cut.Tracks);
        else if(!outer || ((b.trace?.Enabled??0)&1)!=0)throw new NotSupportedException("Missing through continuation");
        if(outer)b.drillSites=enter.Count;
        else b.drillSites+=enter.Count;
        var result=new List<CodeInstruction>(src.Count+enter.Count*5);
        var armed=RouteField(typeof(PulseSurvey),nameof(PulseSurvey.Active));
        var cut=RouteMethod(RouteB,nameof(SliceCut));
        for(int i=0;i<src.Count;++i)
        {
            var op=src[i];
            if(enter.TryGetValue(i,out var stage))
            {
                var next=generator.DefineLabel();
                result.Add(new CodeInstruction(OpCodes.Ldsfld,armed).MoveLabelsFrom(op));
                result.Add(new CodeInstruction(OpCodes.Brfalse,next));
                result.Add(new CodeInstruction(OpCodes.Ldc_I4,(int)stage));
                result.Add(new CodeInstruction(OpCodes.Call,cut));
                result.Add(new CodeInstruction(OpCodes.Nop).WithLabels(next));
            }
            result.Add(op);
        }
        return result;
    }
}
