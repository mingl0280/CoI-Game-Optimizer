using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using CoISimProfiler;
using HarmonyLib;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Vehicles.Trucks;

// Post-install phase markers. Only the warm survey calls GetTimestamp.
// Closing a truck records mutually exclusive times, assigned according to
// the actual controller write counter, not the speculative worker state.
internal sealed partial class FleetBridge
{
    private enum Cut { Status,Route,Goal,Path,Gate,Probe,Pose,Seal,Tail,Tracks,Fuel,Job,Dispatch,Stats,N }
    private enum Kind { Lane,Road,Other,N }
    private sealed class PhaseMeter
    {
        internal readonly long[] Marks=new long[(int)Cut.N];
        internal readonly long[] Sums=new long[(int)Cut.N*(int)Kind.N];
        internal readonly long[] Total=new long[(int)Kind.N],Peak=new long[(int)Kind.N];
        internal readonly int[] Samples=new int[(int)Kind.N],Events=new int[(int)Kind.N];
        internal long First,Last;
        internal int Before,Invalid,Steps,Stage;
        internal Truck? Truck;
    }
    private PhaseMeter? phases;

    internal static void InstallSlice(Harmony owner)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline before phase survey");
        if(b.runner!=0 || b.phases!=null)throw new InvalidOperationException("Timeline in use");
        b.phases=new PhaseMeter();
        void Attach(Type t,string n)=>owner.Patch(RouteMethod(t,n),
            transpiler:new HarmonyMethod(RouteB,nameof(SliceTruck)){priority=Priority.Last-100});
        Attach(RouteT,"SimUpdateInternal");
        Attach(RouteP,"SimUpdateInternal");
        Attach(RouteP,"handleDrivingToDestination");
        Attach(RouteD,"SimUpdateInternal");
        Attach(CV,"ConsumeFuelPerUpdate");
        Attach(RouteB,nameof(Commit));
        if(b.carrier!=null && (b.carrier.Mode&1)!=0)Attach(RouteB,nameof(CarrierAdvance));
        else if(b.routeMetrics!=null)Attach(RouteB,nameof(ExecuteRoute));
    }
    internal static string SliceReport()
    {
        var p=timeline?.phases;
        if(p==null)return "slice_mode=0";
        var s=new StringBuilder("slice_mode=1");
        var ms=1000d/Stopwatch.Frequency;
        int invalid=p.Invalid+(p.Truck==null?0:1);
        for(int k=0;k<(int)Kind.N;++k)
        {
            string key=" sl_"+(Kind)k+"_";
            s.Append(key+"n="+p.Samples[k]+key+"marks="+p.Events[k]);
            s.Append(FormattableString.Invariant($"{key}total={p.Total[k]*ms:F5}{key}peak={p.Peak[k]*ms:F5}"));
            long sum=0;
            for(int i=0;i<(int)Cut.N;++i)
            {
                var v=p.Sums[k*(int)Cut.N+i];sum+=v;
                if(v!=0)s.Append(FormattableString.Invariant($"{key}{(Cut)i}={v*ms:F5}"));
            }
            if(sum!=p.Total[k])++invalid;
        }
        return s.Append(" slice_invalid="+invalid).ToString();
    }
    private static void SliceBegin(Truck t)
    {
        var b=active;
        var p=b?.phases;
        if(p==null || b==null)return;
        if(p.Truck!=null){++p.Invalid;Array.Clear(p.Marks,0,p.Marks.Length);}
        p.Truck=t;p.Before=b.Applied;p.Steps=0;p.Stage=0;
        p.First=p.Last=Stopwatch.GetTimestamp();
    }
    private static void SliceCut(int stage)
    {
        var p=active?.phases;
        if(p==null || p.Truck==null)return;
        long now=Stopwatch.GetTimestamp();
        p.Marks[p.Stage]+=now-p.Last;p.Last=now;p.Stage=stage;++p.Steps;
    }
    private static void SliceEnd(Truck t)
    {
        var b=active;var p=b?.phases;
        if(p==null || b==null)return;
        long now=Stopwatch.GetTimestamp();
        if(!ReferenceEquals(p.Truck,t)){++p.Invalid;return;}
        p.Truck=null;
        p.Marks[p.Stage]+=now-p.Last;
        int k=(int)(b.Applied>p.Before?Kind.Lane:t.IsDrivingOnRoad || t.IsInRoadHeightTransition?Kind.Road:Kind.Other);
        long total=now-p.First;
        p.Total[k]+=total;p.Peak[k]=Math.Max(p.Peak[k],total);++p.Samples[k];p.Events[k]+=p.Steps;
        for(int i=0;i<p.Marks.Length;++i)
        {
            p.Sums[k*p.Marks.Length+i]+=p.Marks[i];p.Marks[i]=0;
        }
    }

    private static IEnumerable<CodeInstruction> SliceTruck(IEnumerable<CodeInstruction> instructions,
        MethodBase original,ILGenerator generator)
    {
        var src=instructions.ToList();
        var c=new List<CodeInstruction>();
        var armed=RouteField(typeof(PulseSurvey),nameof(PulseSurvey.Active));
        bool truck=original.DeclaringType==RouteT;
        bool write=original.DeclaringType==RouteB && original.Name==nameof(Commit);
        bool vehicle=original.DeclaringType==CV;
        bool path=original.DeclaringType==RouteP;
        bool carrier=original.DeclaringType==RouteB && original.Name==nameof(CarrierAdvance);
        var before=new Dictionary<int,Cut>();
        var after=new Dictionary<int,Cut>();
        void Marker(string target,CodeInstruction? block=null,Cut phase=0)
        {
            var next=generator.DefineLabel();
            var first=new CodeInstruction(OpCodes.Ldsfld,armed);
            if(block!=null)first.MoveLabelsFrom(block);
            c.Add(first);c.Add(new CodeInstruction(OpCodes.Brfalse,next));
            c.Add(target==nameof(SliceCut)?new CodeInstruction(OpCodes.Ldc_I4,(int)phase):new CodeInstruction(OpCodes.Ldarg_0));
            c.Add(new CodeInstruction(OpCodes.Call,RouteMethod(RouteB,target)));
            c.Add(new CodeInstruction(OpCodes.Nop).WithLabels(next));
        }
        if(vehicle)before[0]=Cut.Fuel;
        else if(path || (original.DeclaringType==RouteB && !carrier && !write))before[0]=Cut.Route;
        else if(original.DeclaringType==RouteD || write)before[0]=Cut.Gate;
        int jobs=0;bool pose=false;
        for(int i=0;i<src.Count;++i)
        {
            var op=src[i];
            if(op.opcode==OpCodes.Ret && vehicle)before[i]=Cut.Job;
            if(write && op.operand is FieldInfo f && (f.Name=="m_doNotSlowDownForObstacles" || f.Name=="Ignore"))
                before[i]=Cut.Probe;
            if(!(op.operand is MethodInfo m) || (op.opcode!=OpCodes.Call && op.opcode!=OpCodes.Callvirt))continue;
            if(truck)
            {
                if(m.Name=="get_HasJobs")
                {
                    if(++jobs==2)before[i]=Cut.Job;
                    if(jobs==3)before[i]=Cut.Stats;
                }
                if(m.Name=="tryGetJob")before[i]=Cut.Dispatch;
                if(m.Name=="handleDrivingToDestination" || m.Name==nameof(ExecuteRoute))before[i]=Cut.Route;
            }
            if(carrier && m.Name=="get_PfTask")before[i]=Cut.Route;
            if(m.Name=="IsGoalValid"){before[i]=Cut.Goal;after[i]=Cut.Route;}
            if(m.Name=="checkPathValid"){before[i]=Cut.Path;after[i]=Cut.Route;}
            if(m.Name==nameof(DriveSlot) || m.Name==nameof(Step))
            {
                before[i]=Cut.Gate;after[i]=Cut.Tail;
            }
            if(write && !pose && (m.Name=="FinishNow" || m.Name=="StartUpdate"))
            {
                before[i]=Cut.Pose;pose=true;
            }
            if(write && m.Name==nameof(Seal))before[i]=Cut.Seal;
            if(m.DeclaringType==CG && m.Name=="SimUpdateInternal")before[i]=Cut.Tracks;
        }
        if(truck)Marker(nameof(SliceBegin));
        for(int i=0;i<src.Count;++i)
        {
            var op=src[i];
            if(truck && op.opcode==OpCodes.Ret)Marker(nameof(SliceEnd),op);
            if(before.TryGetValue(i,out var enter))
            {
                if(i>0 && src[i-1].opcode.OpCodeType==OpCodeType.Prefix)throw new NotSupportedException("Prefixed phase site");
                Marker(nameof(SliceCut),op,enter);
            }
            c.Add(op);
            if(after.TryGetValue(i,out var leave))Marker(nameof(SliceCut),null,leave);
        }
        return c;
    }
}
