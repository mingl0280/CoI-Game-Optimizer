using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Mafi.Core.Factory.Transports;

namespace CoISimProfiler;

internal sealed partial class FluxInline
{
    // A real, bounded write split. Only the simulation thread may qualify
    // a run. No worker ever inspects the next run, calls a virtual method,
    // debits an electricity consumer or touches a queue. The first callback,
    // notification, packet, foreign gate or rollover terminates the run.
    private struct Writes
    {
        internal int Quiet,Idle,Current,Moving,Proof;
    }

    private sealed class TailWriter : IDisposable
    {
        private const int Sleeping=0,Ready=1,Offered=2,Taken=3,Complete=4;
        private readonly Thread thread;
        private readonly AutoResetEvent signal=new AutoResetEvent(false);
        private int state,start,past;
        private volatile bool stopping;
        private FluxInline? graph;
        private Exception? failed;
        private Writes result;

        internal TailWriter()
        {
            thread=new Thread(Run){Name="CSL transport writes",IsBackground=true};
            thread.Start();
        }
        public void Dispose()
        {
            stopping=true;
            signal.Set();
            thread.Join();
            signal.Dispose();
            graph=null;
        }
        internal void Prime()
        {
            if(Volatile.Read(ref state)==Sleeping) signal.Set();
        }
        internal bool Give(FluxInline lane,int lo,int hi)
        {
            if(Volatile.Read(ref state)!=Ready) return false;
            graph=lane;
            start=lo;
            past=hi;
            if(Interlocked.CompareExchange(ref state,Offered,Ready)==Ready) return true;
            graph=null;
            return false;
        }
        internal bool Collect(bool force,out Writes changes)
        {
            // The owner can reclaim the entire suffix up until and
            // including the instant before the helper claims it.
            if(!force && Interlocked.CompareExchange(ref state,Ready,Offered)==Offered)
            {
                changes=default;
                graph=null;
                return false;
            }
            int spins=0;
            while(Volatile.Read(ref state)!=Complete)
            {
                if(++spins<512) Thread.SpinWait(1);
                else Thread.Yield();
            }
            changes=result;
            var e=failed;
            failed=null;
            graph=null;
            Volatile.Write(ref state,Ready);
            if(e!=null) throw new InvalidOperationException("Unexpected transport primitive failure",e);
            return true;
        }
        private void Run()
        {
            while(!stopping)
            {
                signal.WaitOne();
                if(stopping) break;
                Volatile.Write(ref state,Ready);
                long expires=Stopwatch.GetTimestamp()+Stopwatch.Frequency/500;
                int spins=0;
                while(!stopping)
                {
                    int code=Volatile.Read(ref state);
                    if(code==Offered && Interlocked.CompareExchange(ref state,Taken,Offered)==Offered)
                    {
                        try { result=graph!.ApplyRun(start,past); }
                        catch(Exception e) { failed=e; }
                        Volatile.Write(ref state,Complete);
                        expires=Stopwatch.GetTimestamp()+Stopwatch.Frequency/500;
                        continue;
                    }
                    // Return an unused helper to its wait handle between
                    // simulation steps, or after any abandoned traversal.
                    if(code==Ready && (++spins&63)==0 && Stopwatch.GetTimestamp()>=expires &&
                       Interlocked.CompareExchange(ref state,Sleeping,Ready)==Ready) break;
                    Thread.SpinWait(1);
                }
            }
        }
    }

    internal static partial class Ribbon
    {
        internal const int Small=16,Pair=32,Wait=64;
        private static TailWriter? helper;
        private static long ranges,eligible,borrowed,paired,reclaim,busy,rollover;
        internal static void Prepare(int mask)
        {
            if((mask&Pair)!=0)
            {
                helper??=new TailWriter();
                helper.Prime();
            }
            else Stop();
            ranges=eligible=borrowed=paired=reclaim=busy=rollover=0;
        }
        internal static void Stop()
        {
            helper?.Dispose();
            helper=null;
        }
        private static string ParallelReport()=>
            $" rb_blocks={ranges} rb_batch={eligible} rb_split={paired} rb_other={borrowed} rb_reclaim={reclaim} rb_late={busy} rb_boundary={rollover}";
        private static void InstallPair(Harmony h)
        {
            foreach(string name in new[]{nameof(SealRun),nameof(ApplyRun)})
            {
                var fn=AccessTools.DeclaredMethod(typeof(FluxInline),name);
                Check(fn);
                h.Patch(fn,transpiler:new HarmonyMethod(typeof(FluxInline),nameof(GroupBind)));
            }
        }
        internal static void Pulse()=>helper?.Prime();
        internal static void Commit(FluxInline net,int begin,int end,int mask)
        {
            ++ranges;
            eligible+=end-begin;
            var writer=(mask&Pair)==0?null:helper;
            int middle=begin+((end-begin)>>1);
            if(writer==null || !writer.Give(net,middle,end))
            {
                if(writer!=null) ++busy;
                net.AccountRun(net.ApplyRun(begin,end));
                return;
            }
            Writes head=default,tail=default;
            bool ran=false;
            try { head=net.ApplyRun(begin,middle); }
            finally { ran=writer.Collect((mask&Wait)!=0,out tail); }
            if(!ran)
            {
                ++reclaim;
                tail=net.ApplyRun(middle,end);
            }
            else
            {
                ++paired;
                borrowed+=end-middle;
            }
            net.AccountRun(head);
            net.AccountRun(tail);
        }
        internal static void Rollover()=>++rollover;
    }

    // Qualify the longest prefix at the current real cursor. Earlier
    // entities in that prefix write only disjoint transport primitives.
    // The owned roster constructor has already rejected duplicated IDs.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int SealRun(int i,int end)
    {
        var data=ribbon!;
        var marks=modes;
        for(;i<end;++i)
        {
            int mode=marks[i];
            if(mode==4) continue;
            ref var item=ref data[i];
            if(mode<0)
            {
                // No consumer write or power notification in this class.
                if(((-mode)&7)!=1) break;
            }
            else if(mode>7)
            {
                var m=item.Machine;
                int key=mode>>3;
                if(m==null || proof[item.Proof]!=key) break;
                ref var d=ref doors![item.Edge];
                if(d.Match==null || d.Match.SlimId.Value+1!=key ||
                   !Flux.Islands.Full(m,d.Match,ref d.Seen)) break;
                mode&=7;
                if(mode==4) continue;
                if(mode!=1 && mode!=2) break;
            }
            else if(mode!=1 && mode!=2) break;
            var t=item.Belt;
            if(t==null || (mode==2 && item.Power==null)) break;
            if(Left(ref Count(t))==1) { Ribbon.Rollover(); break; }
        }
        return i;
    }

    // This is the complete worker write set. Never use game callbacks
    // here. Even the counter call must be handled later, at its own row,
    // if the preflight observed a rollover. Electricity is read-only.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Writes ApplyRun(int i,int end)
    {
        var data=ribbon!;
        var marks=modes;
        Writes totals=default;
        for(;i<end;++i)
        {
            int mode=marks[i];
            if(mode>7) { mode&=7; ++totals.Proof; }
            if(mode==4) { ++totals.Idle; continue; }
            ref var item=ref data[i];
            var t=item.Belt!;
            ref var c=ref Count(t);
            if(mode<0)
            {
                marks[i]=mode> -16?0:mode+8;
                ++Origin(t);
                ++Moved(t);
                Moving(t)=true;
                ++Month(ref c).CategoryA;
                ++totals.Moving;
            }
            else
            {
                if(mode==2)
                {
                    var meter=item.Power!;
                    Low(t)=Stored(meter).Value<Required(meter).Value;
                    ++totals.Current;
                }
                ++Month(ref c).CategoryB;
                ++totals.Quiet;
            }
            --Left(ref c);
        }
        return totals;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AccountRun(Writes counts)
    {
        quiet+=counts.Quiet;
        idle+=counts.Idle;
        charge+=counts.Current;
        shifts+=counts.Moving;
        glides+=counts.Moving;
        Ribbon.direct+=counts.Proof;
        Ribbon.skip+=counts.Idle;
        Ribbon.moving+=counts.Moving;
    }
}
