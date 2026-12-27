using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Roster=Mafi.Collections.LystMutableDuringIter<Mafi.Core.Entities.IEntityWithSimUpdate>;

namespace CoISimProfiler;

internal sealed partial class FluxResident
{
    private const int SpanTag=0x40000000;
    private static class RangeApi
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate IntPtr View(IntPtr ctx,int size,out IntPtr denied,out int stride);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int Walk(IntPtr ctx,int from,int end,int order,IntPtr labels,int collapse);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate IntPtr Origins(IntPtr ctx,int size,out int stride);
        internal static readonly View fr_range_view=ResidentLibrary.Bind<View>(nameof(fr_range_view));
        internal static readonly Walk fr_range_advance=ResidentLibrary.Bind<Walk>(nameof(fr_range_advance));
        internal static readonly Origins fr_origin_view=ResidentLibrary.Bind<Origins>(nameof(fr_origin_view));
    }
    private Transport?[] rangeBelts=Array.Empty<Transport?>();
    private byte[] rangeLabels=Array.Empty<byte>();
    private IntPtr rangeTickets,rangeDenied,rangeOrigins;
    private int rangeStride,originStride,collapse;
    private bool advanceRest,behind;
    private long managedSpans,nativeSpans,labelsRead,labelsSent,intervals,settledHits,gliding,forwarded;

    internal static void InstallIntervals(Harmony h)
    {
        var point=AccessTools.DeclaredMethod(typeof(FluxResident),nameof(Stationary));
        var body=AccessTools.DeclaredMethod(typeof(FluxResident),nameof(CommitInterval));
        if(Harmony.GetPatchInfo(point)?.Owners.Count>0 || Harmony.GetPatchInfo(body)?.Owners.Count>0)
            throw new NotSupportedException("Unexpected interval hook");
        h.Patch(point,prefix:new HarmonyMethod(typeof(FluxResident),nameof(ExpandInterval)));
        h.Patch(body,transpiler:new HarmonyMethod(typeof(FluxResident),nameof(BindInterval)));
    }
    private static bool ExpandInterval(FluxResident __instance,int __0)
    {
        if((__0&SpanTag)==0) return true;
        int start=__0&0xfffff;
        __instance.CommitInterval(start,start+((__0>>20)&1023));
        return false;
    }

    // Turn the managed field accesses in the interval loop into typed
    // references in one JIT body. Never expose a game object address.
    private static IEnumerable<CodeInstruction> BindInterval(IEnumerable<CodeInstruction> instructions)
    {
        var names=new Dictionary<string,string>{
            [nameof(Moving)]="<IsMoving>k__BackingField",[nameof(Recent)]="m_recentlyExitedProduct",
            [nameof(Power)]="m_electricityConsumer",[nameof(Low)]="m_powerLow",
            [nameof(Origin)]="<ProductsIndexBase>k__BackingField",[nameof(Moved)]="<MovedStepsTotal>k__BackingField",
            [nameof(Count)]="m_productivityCounter"
        };
        var fields=new Stack<FieldInfo>();
        var used=new HashSet<string>();
        foreach(var op in instructions)
        {
            if(op.opcode==OpCodes.Ldsfld && op.operand is FieldInfo f && f.DeclaringType==typeof(FluxResident) &&
               names.ContainsKey(f.Name))
            {
                fields.Push(f); used.Add(f.Name);
                op.opcode=OpCodes.Nop; op.operand=null;
            }
            else if(op.opcode==OpCodes.Callvirt && op.operand is MethodInfo m && m.Name=="Invoke" && m.ReturnType.IsByRef)
            {
                var field=fields.Pop();
                var data=AccessTools.Field(typeof(Transport),names[field.Name]);
                if(field.FieldType!=m.DeclaringType || data==null || data.IsStatic ||
                   data.FieldType.MakeByRefType()!=m.ReturnType)
                    throw new NotSupportedException("Interval field "+field.Name);
                op.opcode=OpCodes.Ldflda; op.operand=data;
            }
            yield return op;
        }
        if(fields.Count!=0 || used.Count!=names.Count) throw new NotSupportedException("Incomplete interval binding");
    }
    internal void ConfigureIntervals(bool prefix,bool compression,bool motion)
    {
        if(rows.Length==0 || !(prefix || compression || motion)) return;
        if(compression || motion)
        {
            var patch=AccessTools.DeclaredMethod(typeof(FluxResident),nameof(ExpandInterval));
            Require(Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(FluxResident),nameof(Stationary)))?
                .Prefixes.Any(p=>p.PatchMethod==patch)==true,"missing interval binding");
        }
        rangeBelts=new Transport?[rows.Length];
        rangeLabels=new byte[rows.Length];
        for(int i=0;i<rows.Length;++i) rangeBelts[i]=rows[i] as Transport;
        advanceRest=prefix;
        collapse=(compression?1:0)|(motion?2:0);
    }
    internal void StartIntervals()
    {
        if(rangeTickets!=IntPtr.Zero || rangeLabels.Length==0) return;
        rangeTickets=RangeApi.fr_range_view(handle,rows.Length,out rangeDenied,out rangeStride);
        Require(rangeTickets!=IntPtr.Zero && (rangeDenied==IntPtr.Zero || rangeStride>=1 && rangeStride<=256),
            "ticket layout");
        if((collapse&2)!=0)
        {
            rangeOrigins=RangeApi.fr_origin_view(handle,rows.Length,out originStride);
            Require(rangeOrigins!=IntPtr.Zero && originStride>0 && originStride<=256,"origin layout");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CommitInterval(int first,int end)
    {
        var labels=rangeLabels;
        var belts=rangeBelts;
        int done=0,powered=0,already=0,moved=0;
        for(int i=first;i<end;++i)
        {
            var b=belts[i];
            if(b==null) continue;
            int kind=labels[i];
            if((kind&16)==0)
            {
                ref var recent=ref Recent(b);
                if(recent.HasValue && now.Value>=recent.Value.ExitStep.Value+b.Trajectory.ExitAnimationStepsCount)
                    recent=null;
                if((kind&4)==0 && !recent.HasValue) labels[i]=(byte)(kind|16);
                Moving(b)=false;
            }
            else ++already;
            if((kind&3)==2)
            {
                Low(b)=!Power(b).Value.CanConsume(true);
                ++powered;
            }
            // This write is deliberately at the original cursor. UI readers
            // and month rollover observe the same counter as in stock code.
            if((kind&4)!=0)
            {
                ++Origin(b);
                ++Moved(b);
                Moving(b)=true;
                if(kind==6 && !Low(b)) Power(b).Value.TryConsume(false);
                Count(b).ReportCategoryA();
                ++moved;
            }
            else
            {
                Count(b).ReportCategoryB();
                ++done;
            }
        }
        ++intervals;
        quiet+=done;
        batches+=powered;
        shifts+=moved;
        gliding+=moved;
        settledHits+=already;
    }
    private unsafe int Prefix(int at,int end)
    {
        var rows=(int*)rangeTickets;
        var denied=(int*)rangeDenied;
        var origins=(int*)rangeOrigins;
        var labels=rangeLabels;
        int first=-1;
        int i=at;
        for(;i<end;++i)
        {
            int mode=rows[i*3+1];
            if(mode==4) continue;
            // Negative tickets survive only progress that cannot affect
            // another gate. Keep powered motion on the native tape so a
            // possible power notification sees the original callback path.
            if(mode<0 && ((-mode)&7)==5)
            {
                if(first<0) first=i;
                labels[i]=5;
                rows[i*3+1]=mode> -16?0:mode+8;
                ++origins[i*originStride];
                ++forwarded;
                continue;
            }
            if(mode<0) break;
            if(mode>=8 && (denied==null || denied[i*rangeStride]!=(mode>>3))) break;
            int action=mode&7;
            if(action!=1 && action!=2) break;
            if(first<0) first=i;
            labels[i]=(byte)((labels[i]&16)|action);
        }
        if(first>=0) CommitInterval(first,i);
        return i;
    }
    internal unsafe void AdvanceInterval(int order,bool pending)
    {
        if(rangeTickets==IntPtr.Zero) { Advance(order); return; }
        Require(active && order>=cursor,"interval cursor");
        int end=order>=before.Length?rows.Length:before[order];
        int first=sent;
        cursor=order;
        bool seal=order==int.MaxValue;
        if(end==first && !(seal && behind)) return;
        sent=end;
        ++previews;
        bool sample=PulseSurvey.Active;
        long start=sample?Stopwatch.GetTimestamp():0;
        int leave=advanceRest && !pending ? Prefix(first,end) : first;
        if(sample)
        {
            long cut=Stopwatch.GetTimestamp();
            FluxCommit.CommitTicks+=cut-start;
            start=cut;
        }
        labelsRead+=leave-first;
        if(leave==end && !seal)
        {
            behind=true;
            ++managedSpans;
            return;
        }
        behind=false;
        ++nativeSpans;
        labelsSent+=end-leave;
        int count;
        fixed(byte* tag=rangeLabels)
            count=RangeApi.fr_range_advance(handle,leave,end,order,(IntPtr)tag,collapse);
        if(sample)
        {
            long after=Stopwatch.GetTimestamp();
            FluxCommit.IncludingCallbacks+=after-start;
            start=after;
        }
        if(failure!=null) throw new InvalidOperationException("Interval callback",failure);
        if(count<0) throw new InvalidOperationException("Interval dispatch "+Marshal.PtrToStringAnsi(fr_error()));
        Apply(count);
        if(sample) FluxCommit.CommitTicks+=Stopwatch.GetTimestamp()-start;
    }
    internal string IntervalReport()=>
        $" fi_bypass={managedSpans} fi_native={nativeSpans} fi_local={labelsRead} fi_remote={labelsSent} fi_ranges={intervals} fi_clean={settledHits} fi_glide={gliding} fi_forward={forwarded}";
}

internal sealed partial class FluxDevices
{
    internal void ConfigureIntervals(bool prefix,bool compression,bool motion)=>lane.ConfigureIntervals(prefix,compression,motion);
    internal void StartIntervals()=>lane.StartIntervals();
    internal void AdvanceInterval(int order)
    {
        PublishLastLift();
        lane.AdvanceInterval(order,box[0]!=0);
    }
    internal string Intervals()=>lane.IntervalReport();
}

internal sealed class FluxRange : IResidentLane,IDisposable
{
    private readonly FluxDevices device;
    private readonly FluxDevices.StoragePlan? plan;
    internal FluxRange(Roster entries,ProductProto[] products,Func<int,int,int,int,int,IoPortData,bool,int> send,
        bool batchPower=false,bool agenda=true,bool devices=true,bool lifts=false,bool liftGates=false,
        bool prefix=true,bool compression=true,bool storage=false,bool motion=false)
    {
        device=new FluxDevices(entries,products,send,batchPower,agenda,devices,lifts,liftGates);
        try
        {
            if(agenda) device.ConfigureIntervals(prefix,compression,motion);
            if(storage) plan=new FluxDevices.StoragePlan(device,entries);
        }
        catch { device.Dispose(); throw; }
    }
    internal static void Install(Harmony h)=>FluxResident.InstallIntervals(h);
    public bool Owns(int id)=>device.Owns(id);
    public bool CouldReceive(int id,int port)=>device.CouldReceive(id,port);
    public int Receive(int id,int port,int product,int q,int cap,int category,int max)=>
        device.Receive(id,port,product,q,cap,category,max);
    public void Dispose()
    {
        device.Dispose();
        GC.KeepAlive(plan);
    }
    internal int[] Refusals(Action<int[],IoPortData,int> register)=>device.Refusals(register);
    internal void Begin(int step)
    {
        device.StartIntervals();
        device.Begin(step);
        plan?.Start();
    }
    internal void Advance(int order)
    {
        plan?.Range(order);
        device.AdvanceInterval(order);
    }
    internal void Finish() { Advance(int.MaxValue); device.Finish(); }
    internal bool TryLift(Lift lift)=>device.TryLift(lift);
    internal string Report()
    {
        string all=device.Report()+device.Intervals();
        if(plan!=null) return all.Replace("fd_lift_tries","fs_combined_tries").Replace("fd_lift_denied","fs_combined_denied")+
            " fs_enabled=1"+plan.Report();
        return all+" fs_enabled=0";
    }
}
