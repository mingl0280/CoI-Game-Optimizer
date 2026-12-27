using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace CoISimProfiler;

// Synchronous four-way ranges for the verified grid reads, material
// pages and daily projections. Lane zero remains on the calling thread.
// No Unity calls or simulation callback is scheduled on the other lanes.
internal static class ServiceLanes
{
    internal const int Grid=1,Layers=2,Daily=4;
    private static readonly object gate=new object();
    private static Crew? workers;
    private static int mode,busy,grids,batches,ledgers,nested,missed,failed;
    private static long wall,wait;
    private sealed class Crew : IDisposable
    {
        private readonly Thread[] threads=new Thread[3];
        private readonly AutoResetEvent[] kick=new AutoResetEvent[3];
        private readonly AutoResetEvent joined=new AutoResetEvent(false);
        private Action<int>? operation;
        private Exception? trouble;
        private int stop,started,issued,finished,remaining;
        private bool likelyNext;
        internal Crew()
        {
            try
            {
                for(int i=0;i<3;i++)
                {
                    int id=i;
                    kick[i]=new AutoResetEvent(false);
                    var thread=threads[i]=new Thread(()=>Watch(id))
                        {IsBackground=true,Name="CoISimLab service "+(i+1)};
                    thread.Start();
                    ++started;
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Execute(int i)
        {
            try { operation!(i); }
            catch(Exception e) { Interlocked.CompareExchange(ref trouble,e,null); }
        }
        private void Watch(int id)
        {
            int seen=0;
            while(Volatile.Read(ref stop)==0)
            {
                int token=Volatile.Read(ref issued);
                if(token==seen)
                {
                    kick[id].WaitOne();
                    continue;
                }
                seen=token;
                bool soon=likelyNext;
                Execute(id+1);
                if(Interlocked.Decrement(ref remaining)==0)
                {
                    Volatile.Write(ref finished,token);
                    joined.Set();
                }
                // A material read is normally followed by a write after
                // one brief ordered pass. Bound the spin, then go to sleep.
                if(soon)
                    for(int j=0;j<32 && Volatile.Read(ref issued)==seen;j++) Thread.SpinWait(20);
            }
        }
        internal void Call(Action<int> action,bool warm)
        {
            operation=action;
            remaining=3;
            likelyNext=warm;
            int token=unchecked(issued+1);
            Volatile.Write(ref issued,token);
            kick[0].Set(); kick[1].Set(); kick[2].Set();
            Execute(0);
            long t=Stopwatch.GetTimestamp();
            for(int j=0;j<24 && Volatile.Read(ref finished)!=token;j++) Thread.SpinWait(20);
            while(Volatile.Read(ref finished)!=token) joined.WaitOne();
            wait+=Stopwatch.GetTimestamp()-t;
            // The finished epoch, not a possibly stale wake-up, is the
            // completion barrier. None of the workers retain the input.
            operation=null;
            var ex=trouble; trouble=null;
            if(ex!=null) throw new AggregateException(ex);
        }
        public void Dispose()
        {
            Volatile.Write(ref stop,1);
            for(int i=0;i<started;i++) kick[i].Set();
            for(int i=0;i<started;i++) threads[i].Join();
            for(int i=0;i<3;i++) kick[i]?.Dispose();
            joined.Dispose();
        }
    }
    internal static void BeginWindow()
    {
        grids=batches=ledgers=nested=missed=failed=0;
        wall=wait=0;
    }
    internal static void Select(int flags)
    {
        if((uint)flags>7) throw new ArgumentOutOfRangeException(nameof(flags));
        lock(gate)
        {
            if(busy!=0) throw new InvalidOperationException("Reentrant service setup");
            BeginWindow();
            mode=flags;
            if(flags!=0 && workers==null)
            {
                try { workers=new Crew(); }
                catch(Exception) { mode=0; ++failed; }
            }
        }
    }
    internal static void Reset()
    {
        lock(gate)
        {
            if(busy!=0) throw new InvalidOperationException("Reentrant service shutdown");
            mode=0;
            workers?.Dispose();
            workers=null;
            BeginWindow();
        }
    }
    internal static void Invoke(int group,ParallelOptions fallback,Action<int> action,bool warm=false)
    {
        if((mode&group)==0)
        {
            Parallel.For(0,4,fallback,action);
            return;
        }
        if(!Monitor.TryEnter(gate))
        {
            Interlocked.Increment(ref nested);
            for(int i=0;i<4;i++) action(i);
            return;
        }
        try
        {
            if(workers==null || busy!=0)
            {
                ++missed;
                for(int i=0;i<4;i++) action(i);
                return;
            }
            busy=1;
            if(group==Grid) ++grids;
            else if(group==Layers) ++batches;
            else ++ledgers;
            var t=Stopwatch.GetTimestamp();
            try { workers.Call(action,warm); }
            finally { wall+=Stopwatch.GetTimestamp()-t; busy=0; }
        }
        finally { Monitor.Exit(gate); }
    }
    internal static string Report()=>FormattableString.Invariant(
        $"slv_mode={mode} slv_grid={grids} slv_layers={batches} slv_daily={ledgers} slv_nested={nested} slv_miss={missed} slv_failed={failed} slv_ms={wall*1000.0/Stopwatch.Frequency:F4} slv_wait_ms={wait*1000.0/Stopwatch.Frequency:F4}");
}
