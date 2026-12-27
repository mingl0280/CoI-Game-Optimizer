using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Core.Factory;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Transports;
using Meter=Mafi.Core.Factory.ElectricPower.ElectricityConsumer;
using Data=Mafi.Core.Factory.ProductivityCounterHistory.Data;
using Ring=Mafi.Collections.Queueue<Mafi.Core.Factory.Transports.TransportedProductMutable>;

namespace CoISimProfiler;

internal sealed partial class FluxInline
{
    // Compile groups from the single live queue owner. A plan has no
    // side effects. Publications are block-scoped and only the roster
    // thread touches the revocation bitmap. Repeated and nested deliveries
    // can invalidate a still-unpublished prediction without a handshake.
    internal static class Groups
    {
        internal const int Compact=1,Parallel=2,Current=4,One=8,Barrier=16,Stream=32;
        internal static int Mode;
        internal static long steps,prepared,candidates,expired,missed,committed,bursts,covered,charges,projected,slips,aged,external;
        private static long setup,wait,compute,failures;
        private static Worker[] pool=Array.Empty<Worker>();
        private static FluxInline? task;
        private static int pending;
        private static readonly AutoResetEvent complete=new AutoResetEvent(false);
        private static Exception? fault;

        internal static void Install(Harmony owner)
        {
            if(pool.Length!=0) throw new InvalidOperationException("Repeated inline groups installation");
            if(typeof(Transport).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
               typeof(Ring).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))
                throw new NotSupportedException("Unsupported dispatch ABI");
            foreach(string name in new[]{"ReportCategoryA","ReportCategoryB","saveMonthlyData"})
                Check(AccessTools.DeclaredMethod(typeof(ProductivityCounter),name));
            foreach(string name in new[]{"CanConsume","TryConsume","updateNotification","get_NotEnoughPower",
                "get_PowerCharged","set_PowerCharged","get_PowerRequired","set_DidConsumeLastTick"})
                Check(AccessTools.DeclaredMethod(typeof(Meter),name));
            foreach(string name in new[]{nameof(GroupPrepare),nameof(GroupCore),nameof(GroupBurst),nameof(GroupTravel),nameof(GroupEmit)})
                owner.Patch(Check(AccessTools.DeclaredMethod(typeof(FluxInline),name)),transpiler:new HarmonyMethod(typeof(FluxInline),nameof(GroupBind)));
            var threads=new Worker[Math.Max(1,Math.Min(2,Environment.ProcessorCount-1))];
            try { for(int i=0;i<threads.Length;++i) threads[i]=new Worker(i); }
            catch { foreach(var t in threads) t?.Stop(); throw; }
            pool=threads;
            Select(0);
        }
        private static MethodInfo Check(MethodInfo m)
        {
            if(m==null || Harmony.GetPatchInfo(m)?.Owners.Count>0)
                throw new NotSupportedException("Inline group hook "+m);
            return m;
        }
        internal static void Select(int flags)
        {
            if(task!=null || flags!=0 && pool.Length==0) throw new InvalidOperationException("Inline group state");
            Mode=flags;
            steps=prepared=candidates=expired=missed=committed=bursts=covered=charges=projected=slips=aged=external=0;
            setup=wait=compute=failures=0;
        }
        internal static string Report()
        {
            double ms=1000d/Stopwatch.Frequency;
            return FormattableString.Invariant($"ig_mode={Mode} ig_steps={steps} ig_window={prepared} ig_plan={candidates} ig_expired={expired} ig_late={missed} ig_commit={committed} ig_runs={bursts} ig_batch={covered} ig_charge={charges} ig_projected={projected} ig_slide={slips} ig_month={aged} ig_check={external} ig_setup_ms={setup*ms:F5} ig_wait_ms={wait*ms:F5} ig_work_ms={compute*ms:F5} ig_fail={failures}");
        }
        internal static void Stop()
        {
            if(task!=null) task.EndGroups();
            foreach(var t in pool) t.Stop();
            pool=Array.Empty<Worker>();
            Select(0);
        }
        internal static void Begin(FluxInline graph,long start)
        {
            if(task!=null || pending!=0) throw new InvalidOperationException("Overlapping transport groups");
            task=graph;
            pending=graph.groupWorkers=(Mode&One)!=0?1:pool.Length;
            graph.pendingGroups=true;
            setup+=Stopwatch.GetTimestamp()-start;
            for(int i=0;i<graph.groupWorkers;++i) pool[i].Signal.Set();
            if((Mode&Barrier)!=0) Join(graph);
        }
        private static void Join(FluxInline graph)
        {
            long start=Stopwatch.GetTimestamp();
            complete.WaitOne();
            graph.groupsJoined=true;
            wait+=Stopwatch.GetTimestamp()-start;
        }
        internal static void End(FluxInline graph)
        {
            if(!ReferenceEquals(graph,task)) return;
            if(!graph.groupsJoined) Join(graph);
            task=null;
            if(fault!=null)
            {
                ++failures;
                Mode=0;
                var error=fault;
                fault=null;
                Log.Info("[CSL] Stopped inline group prediction "+error);
            }
        }
        private sealed class Worker
        {
            private readonly Thread thread;
            internal readonly AutoResetEvent Signal=new AutoResetEvent(false);
            private readonly int lane;
            private volatile bool stop;
            internal Worker(int index)
            {
                lane=index;
                thread=new Thread(Work){Name="CSL inline planning "+lane,IsBackground=true};
                thread.Start();
            }
            internal void Stop()
            {
                stop=true;
                Signal.Set();
                thread.Join();
                Signal.Dispose();
            }
            private void Work()
            {
                while(true)
                {
                    Signal.WaitOne();
                    if(stop) return;
                    long start=Stopwatch.GetTimestamp();
                    try
                    {
                        var job=task!;
                        int n=(job.groupFlags&Stream)==0?job.GroupPrepare(lane):job.GroupStream(lane);
                        Interlocked.Add(ref candidates,n);
                    }
                    catch(Exception ex) { Interlocked.CompareExchange(ref fault,ex,null); }
                    finally
                    {
                        Interlocked.Add(ref compute,Stopwatch.GetTimestamp()-start);
                        if(Interlocked.Decrement(ref pending)==0) complete.Set();
                    }
                }
            }
        }
    }

    private static readonly AccessTools.StructFieldRef<ProductivityCounter,Data> Month=AccessTools.StructFieldRefAccess<ProductivityCounter,Data>("m_monthly");
    private static readonly AccessTools.StructFieldRef<ProductivityCounter,int> Left=AccessTools.StructFieldRefAccess<ProductivityCounter,int>("m_lastMonthCounter");
    private static readonly AccessTools.FieldRef<Meter,Electricity> Stored=Field<Meter,Electricity>("<PowerCharged>k__BackingField");
    private static readonly AccessTools.FieldRef<Meter,Electricity> Required=Field<Meter,Electricity>("<PowerRequired>k__BackingField");
    private static readonly AccessTools.FieldRef<Meter,bool> Paid=Field<Meter,bool>("<DidConsumeLastTick>k__BackingField");
    private static readonly AccessTools.FieldRef<Meter,int> Ledger=Field<Meter,int>("m_consumedInBucket");
    private static readonly AccessTools.FieldRef<Meter,int> Unpaid=Field<Meter,int>("m_ticksWithoutPower");
    private static readonly AccessTools.StructFieldRef<Electricity,int> Watts=AccessTools.StructFieldRefAccess<Electricity,int>("Value");
    private static readonly AccessTools.FieldRef<Ring,int> Size=Field<Ring,int>("m_count");
    private static readonly AccessTools.FieldRef<Ring,int> Head=Field<Ring,int>("m_head");
    private static readonly AccessTools.FieldRef<Ring,TransportedProductMutable[]> Cells=Field<Ring,TransportedProductMutable[]>("m_array");

    private static IEnumerable<CodeInstruction> GroupBind(IEnumerable<CodeInstruction> instructions)
    {
        var names=new Dictionary<string,string>(fields)
        {
            [nameof(Month)]="m_monthly",[nameof(Left)]="m_lastMonthCounter",
            [nameof(Stored)]="<PowerCharged>k__BackingField",[nameof(Required)]="<PowerRequired>k__BackingField",
            [nameof(Paid)]="<DidConsumeLastTick>k__BackingField",[nameof(Ledger)]="m_consumedInBucket",
            [nameof(Unpaid)]="m_ticksWithoutPower",[nameof(Watts)]="Value",
            [nameof(Size)]="m_count",[nameof(Head)]="m_head",[nameof(Cells)]="m_array"
        };
        var stack=new Stack<FieldInfo>();
        int n=0;
        foreach(var op in instructions)
        {
            if(op.opcode==OpCodes.Ldsfld && op.operand is FieldInfo f && f.DeclaringType==typeof(FluxInline) &&
               names.ContainsKey(f.Name))
            {
                stack.Push(f);
                op.opcode=OpCodes.Nop;
                op.operand=null;
            }
            else if(op.opcode==OpCodes.Callvirt && op.operand is MethodInfo m && m.Name=="Invoke" && m.ReturnType.IsByRef)
            {
                var source=stack.Pop();
                var type=m.GetParameters()[0].ParameterType;
                var target=AccessTools.Field(type.IsByRef?type.GetElementType():type,names[source.Name]);
                if(source.FieldType!=m.DeclaringType || target==null || target.IsStatic || target.FieldType.MakeByRefType()!=m.ReturnType)
                    throw new NotSupportedException("Group binding "+source.Name);
                op.opcode=OpCodes.Ldflda;
                op.operand=target;
                ++n;
            }
            yield return op;
        }
        if(n==0 || stack.Count!=0) throw new NotSupportedException("Incomplete group binding");
    }

    // Each run ends before a possible callback, admission or rollover. The
    // physical write list omits only dormant junctions. Compact records keep
    // the two moving cursors (run end and next live belt) in order space.
    private struct Instruction
    {
        internal int Stop,Next;
        internal int Stamp,Remaining;
        internal ushort Before,After;
        internal int Charged,Cost;
        internal Electricity Balance;
    }
    private Instruction[]? plans;
    private ushort[]? stream;
    private Meter?[]? meters;
    private int[]? ready;
    private ulong[]? touched;
    private int groupWorkers,groupFlags;
    private bool groupsActive,pendingGroups,groupsJoined;
    private void BeginGroups()
    {
        ++Groups.steps;
        groupsActive=true;
        groupFlags=Groups.Mode;
        if((groupFlags&Groups.Parallel)==0) return;
        long start=Stopwatch.GetTimestamp();
        if(ready==null)
        {
            ready=new int[(nodes.Length+63)>>6];
            touched=new ulong[ready.Length];
            meters=new Meter?[nodes.Length];
            for(int i=0;i<nodes.Length;++i)
                if(nodes[i].Kind==2) meters[i]=(Meter?)Power(belts[i]!).ValueOrNull;
        }
        else Array.Clear(touched!,0,touched!.Length);
        if((groupFlags&Groups.Stream)!=0) stream??=new ushort[nodes.Length];
        else plans??=new Instruction[nodes.Length];
        groupsJoined=false;
        Groups.Begin(this,start);
    }
    private void EndGroups()
    {
        if(pendingGroups) Groups.End(this);
        pendingGroups=groupsActive=false;
    }

    // Two bytes per lane. Low seven bits hold the length of this
    // independent suffix; the next seven jump to the next actual
    // operation (dormant hubs have no writes). The top bits select
    // hub, counter, powered counter or glide. No worker accesses
    // the object heap of the running factory in this variant.
    private int GroupStream(int lane)
    {
        var code=stream!;
        var flags=modes;
        int tick=unchecked((int)passes);
        int n=0;
        for(int block=lane;block<ready!.Length;block+=groupWorkers)
        {
            int lo=block<<6;
            int end=Math.Min(lo+64,flags.Length);
            int next=end,stop=end;
            for(int i=end-1;i>=lo;--i)
            {
                int mode=flags[i];
                int kind=mode<0?3:mode==4?0:mode;
                if((mode==0 || kind>3 || mode==3) && mode>=0)
                {
                    next=stop=i;
                    code[i]=0;
                    continue;
                }
                code[i]=(ushort)((kind<<14)|((next-i)<<7)|(stop-i));
                if(kind!=0) next=i;
                ++n;
            }
            Volatile.Write(ref ready[block],tick);
        }
        return n;
    }

    // Commits a contiguous non-callback prefix. A month rollover or
    // a notification can re-enter the simulation. Rejoin the ordinary
    // cursor immediately before either, including for the first row.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int GroupEmit(int i,int end,ushort[] code)
    {
        int n=0,p=0,a=0,start=i;
        var lines=belts;
        var supply=meters!;
        var flags=modes;
        if(code[i]>>14==0) i+=code[i]>>7;
        while(i<end)
        {
            running=i;
            int op=code[i];
            var b=lines[i]!;
            ref var c=ref Count(b);
            ref var left=ref Left(ref c);
            if(left==1) break;
            ref var month=ref Month(ref c);
            if(op>=0xc000)
            {
                int mode=flags[i];
                if(((-mode)&7)==2)
                {
                    var meter=supply[i]!;
                    int need=Required(meter).Value;
                    ref var value=ref Stored(meter);
                    bool low=value.Value<need;
                    if(!low)
                    {
                        if((groupFlags&Groups.Current)==0 || Unpaid(meter)!=0 || meter.NotEnoughPower) break;
                        Watts(ref value)=unchecked(value.Value-need);
                        Paid(meter)=true;
                        Ledger(meter)=unchecked(Ledger(meter)+need);
                        ++Groups.charges;
                    }
                    Low(b)=low;
                    ++p;
                }
                flags[i]=mode> -16?0:mode+8;
                ++Origin(b);
                ++Moved(b);
                Moving(b)=true;
                ++month.CategoryA;
                ++a;
            }
            else
            {
                if(op>=0x8000)
                {
                    var meter=supply[i]!;
                    Low(b)=Stored(meter).Value<Required(meter).Value;
                    ++p;
                }
                ++month.CategoryB;
            }
            --left;
            ++n;
            i+=(op>>7)&127;
        }
        int stop=Math.Min(i,end);
        ++Groups.bursts;
        Groups.covered+=stop-start;
        Groups.committed+=n;
        quiet+=n-a;
        charge+=p;
        shifts+=a;
        glides+=a;
        idle+=stop-start-n;
        return stop;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int GroupPrepare(int lane)
    {
        int n=0;
        var slots=plans!;
        var flags=modes;
        int tick=unchecked((int)passes);
        for(int block=lane;block<ready!.Length;block+=groupWorkers)
        {
            int lo=block<<6;
            int end=Math.Min(lo+64,flags.Length);
            int next=end,stop=end;
            for(int i=end-1;i>=lo;--i)
            {
                int mode=flags[i];
                ref var s=ref slots[i];
                s.Stamp=mode;
                s.Next=next;
                s.Stop=stop;
                if(mode==4) continue;
                if(mode!=1 && mode!=2) next=stop=i;
                else next=i;
                var b=belts[i];
                if(b==null) continue;
                if(mode==0)
                {
                    ref var node=ref nodes[i];
                    if(node.Kind==0 || !motion) continue;
                    var q=queues[i]!;
                    int count=Size(q);
                    int head=Head(q);
                    var cells=Cells(q);
                    if(cells==null || count<=0 || count>cells.Length || (uint)head>=(uint)cells.Length) continue;
                    int origin=Origin(b);
                    int left=Math.Min(32766-origin,node.Stop-origin-cells[head].TrajectoryIndexRelative);
                    if(left<=0) continue;
                    if(first[i]!=0)
                    {
                        int last=head+count-1;
                        if(last>=cells.Length) last-=cells.Length;
                        int room=node.Spacing-origin-cells[last].TrajectoryIndexRelative;
                        if(room>0 && (cells[last].QuantityAndData&3)>=node.Limit)
                            left=Math.Min(left,room-1);
                    }
                    if(left<=0) continue;
                    mode=s.Stamp=-((left<<3)|node.Kind);
                }
                ref var stats=ref Count(b);
                s.Remaining=unchecked(Left(ref stats)-1);
                if(s.Remaining==0 && (mode==1 || mode==2)) next=stop=s.Stop=i;
                ref var month=ref Month(ref stats);
                s.Before=mode<0?month.CategoryA:month.CategoryB;
                s.After=unchecked((ushort)(s.Before+1));
                if(meters![i] is Meter power)
                {
                    s.Charged=Stored(power).Value;
                    s.Cost=Required(power).Value;
                    Watts(ref s.Balance)=unchecked(s.Charged-s.Cost);
                }
                ++n;
            }
            Volatile.Write(ref ready[block],tick);
        }
        return n;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GroupBurst(int i,int end,Instruction[] code)
    {
        int n=0,p=0,start=i;
        if(code[i].Stamp==4) i=code[i].Next;
        while(i<end)
        {
            running=i;
            ref var op=ref code[i];
            var b=belts[i]!;
            if(op.Stamp==2)
            {
                var meter=meters![i]!;
                Low(b)=Stored(meter).Value<Required(meter).Value;
                ++p;
            }
            ref var c=ref Count(b);
            ref var data=ref Month(ref c);
            ref var left=ref Left(ref c);
            if(data.CategoryB==op.Before && left==unchecked(op.Remaining+1))
            {
                data.CategoryB=op.After;
                left=op.Remaining;
            }
            else c.ReportCategoryB();
            ++n;
            i=op.Next;
        }
        ++Groups.bursts;
        Groups.covered+=end-start;
        Groups.committed+=n;
        quiet+=n;
        charge+=p;
        idle+=end-start-n;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GroupCore(int start,int end)
    {
        var data=plans;
        var states=modes;
        bool planning=pendingGroups;
        bool packet=(groupFlags&Groups.Stream)!=0;
        var code=stream;
        int epoch=unchecked((int)passes);
        int block=-1,blockEnd=0;
        bool warm=false;
        int done=0,skip=0,powered=0;
        for(int i=start;i<end;++i)
        {
            if(cancelled) break;
            running=i;
            if(planning && i>=blockEnd)
            {
                block=i>>6;
                blockEnd=Math.Min(end,(block+1)<<6);
                warm=Volatile.Read(ref ready![block])==epoch;
                if(!warm) Groups.missed+=blockEnd-i;
                else Groups.prepared+=blockEnd-i;
            }
            int mode=states[i];
            if(warm && packet)
            {
                int stop=Math.Min(i+(code![i]&127),blockEnd);
                int length=stop-i;
                if(length>=2)
                {
                    ulong mask=ulong.MaxValue>>(64-length);
                    if(((touched![block]>>i)&mask)==0)
                    {
                        int used=GroupEmit(i,stop,code);
                        if(used>i)
                        {
                            i=used-1;
                            continue;
                        }
                    }
                    else ++Groups.expired;
                }
            }
            else if(warm && (mode==1 || mode==2 || mode==4))
            {
                int stop=Math.Min(data![i].Stop,blockEnd);
                int length=stop-i;
                if(length>=3)
                {
                    ulong mask=ulong.MaxValue>>(64-length);
                    if(((touched![block]>>i)&mask)==0)
                    {
                        GroupBurst(i,stop,data);
                        i=stop-1;
                        continue;
                    }
                    ++Groups.expired;
                }
            }
            if(mode==4) { ++skip; continue; }
            var b=belts[i];
            if(mode==0)
            {
                if(b==null) { Hub(i,hubs[i]!); continue; }
                if(warm && !packet && data![i].Stamp<0 && (touched![block]&(1UL<<i))==0 &&
                    !Recent(b).HasValue)
                {
                    mode=data[i].Stamp;
                    ++Groups.slips;
                }
                else { Belt(i,b,false); continue; }
            }
            if(mode<0)
            {
                GroupTravel(i,b!,mode,warm && !packet);
                continue;
            }
            if(mode>=7)
            {
                int key=mode>>3;
                if((mode&4)!=0)
                {
                    if(Still(i,key)) { ++skip; continue; }
                    states[i]=0;
                    Hub(i,hubs[i]!);
                    continue;
                }
                ++Groups.external;
                if(proof[i]!=key || doors!=null && !StillFull(nodes[i].Start,key))
                {
                    states[i]=0;
                    Belt(i,b!,false);
                    continue;
                }
                mode&=3;
            }
            else if(mode>=5)
            {
                ref var edge=ref exits[nodes[i].Start];
                ++liveDoors;
                if(edge.Gate!.CouldReceiveFromPortEarlyExit(edge.Data.ConnectedPortToken))
                {
                    states[i]=0;
                    Belt(i,b!,true);
                    continue;
                }
                ++early;
                mode&=3;
            }
            if(mode==2)
            {
                // As in Inline, mode 2 is reserved for exact stock
                // consumers with low-power operation enabled.
                var meter=(Meter)Power(b!).Value;
                Low(b!)=Stored(meter).Value<Required(meter).Value;
                ++powered;
            }
            ref var c=ref Count(b!);
            ref var left=ref Left(ref c);
            if(left==1) { ++Groups.aged; c.ReportCategoryB(); }
            else
            {
                ++Month(ref c).CategoryB;
                --left;
            }
            ++done;
        }
        quiet+=done;
        idle+=skip;
        charge+=powered;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GroupTravel(int i,Transport b,int mode,bool warm)
    {
        modes[i]=mode> -16?0:mode+8;
        Meter? meter=null;
        if(((-mode)&7)==2)
        {
            ++charge;
            Moving(b)=false;
            meter=(Meter)Power(b).Value;
            Low(b)=Stored(meter).Value<Required(meter).Value;
        }
        ++Origin(b);
        ++Moved(b);
        Moving(b)=true;
        if(meter!=null && !Low(b))
        {
            if((groupFlags&Groups.Current)!=0 && Unpaid(meter)==0 && !meter.NotEnoughPower)
            {
                int need=Required(meter).Value;
                ref var supply=ref Stored(meter);
                if(warm && plans![i].Cost==need && plans[i].Charged==supply.Value)
                {
                    supply=plans[i].Balance;
                    ++Groups.projected;
                }
                else Watts(ref supply)=unchecked(supply.Value-need);
                Paid(meter)=true;
                Ledger(meter)=unchecked(Ledger(meter)+need);
                ++Groups.charges;
            }
            else meter.TryConsume(false);
        }
        Count(b).ReportCategoryA();
        ++glides;
        ++shifts;
    }
}
