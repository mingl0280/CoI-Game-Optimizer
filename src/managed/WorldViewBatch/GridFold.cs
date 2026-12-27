using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Mafi.Core.Factory.ElectricPower;
using Source=Mafi.Core.Factory.ElectricPower.IElectricityConsumerInternal;
using Load=Mafi.Core.Factory.ElectricPower.ElectricityConsumer;

namespace CoISimProfiler;

// Parallel read and accounting in the same pass. A run contains only
// consumers using the same generator eligibility rule. No grant or live
// write occurs until all ordered runs have succeeded.
internal static unsafe partial class WaveGrid
{
    private static FoldPlan? folding;
    private static int foldMode;
    internal static void FoldSelect(int requested)
    {
        if((uint)requested>1) throw new ArgumentOutOfRangeException(nameof(requested));
        foldMode=B640 && GridRead.Ready?requested:0;
        if(foldMode!=0 && folding==null) folding=new FoldPlan();
        folding?.Clear();
    }
    internal static void FoldReset() { folding=null; foldMode=0; }
    internal static string FoldReport()=>"gf_mode="+foldMode+" "+(folding?.Report()??"gf_rows=0 gf_pass=0 gf_stock=0 gf_runs=0 gf_checks=0 gf_ms=0");
    private static bool FoldEnabled(int n,int k)=>foldMode!=0 && n>=2048 && n<=2000000 && k<=8192;

    private sealed class FoldPlan
    {
        private readonly ParallelOptions limit=new ParallelOptions{MaxDegreeOfParallelism=4};
        private readonly Action<int> run;
        private readonly Segment[] segments={new Segment(),new Segment(),new Segment(),new Segment()};
        private Source[] list=null!;
        private Load[] typed=Array.Empty<Load>();
        private int length,bins;
        private long rows,passes,rejected,runs,audits,ticks;
        internal FoldPlan()=>run=Gather;
        internal void Clear()=>rows=passes=rejected=runs=audits=ticks=0;
        internal string Report()=>FormattableString.Invariant($"gf_rows={rows} gf_pass={passes} gf_stock={rejected} gf_runs={runs} gf_checks={audits} gf_ms={ticks*1000.0/Stopwatch.Frequency:F5}");

        private struct Demand { internal long Amount; internal int Last; }
        private sealed class Segment
        {
            internal Stat[] Sum=Array.Empty<Stat>();
            internal Demand[] Need=Array.Empty<Demand>();
            internal int Start,Count,Changes,Grants;
        }

        private void Gather(int id)
        {
            var part=segments[id];
            int width=(length>>4)<<2;
            int from=id*width,past=id==3?length:from+width;
            Reserve(ref part.Sum,bins);
            Reserve(ref part.Need,past-from);
            var totals=part.Sum;
            Array.Clear(totals,0,bins);
            var need=part.Need;
            var witnesses=typed;
            var sourceList=list;
            var writes=dirty;
            int groups=0,grants=0,head=from,last=0;
            long current=0;
            part.Count=-1;
            for(int i=from;i<past;++i)
            {
                var c=witnesses[i];
                if(c==null || !ReferenceEquals(c,sourceList[i]))
                {
                    if(!(sourceList[i] is Load actual) || actual.GetType()!=typeof(Load)) return;
                    witnesses[i]=c=actual;
                }
                if(c.IsEnabled)
                {
                    int token=c.ProtoToken,required=c.PowerRequired.Value,held=c.PowerCharged.Value;
                    if((token|required|held)<0) return;
                    ref var stat=ref totals[token<bins?token:0];
                    stat.Max=unchecked(stat.Max+required);
                    int amount=required-held;
                    if(amount>0)
                    {
                        if(c.NotEnoughPower) return;
                        long delta=c.IsSurplusConsumer?-amount:amount;
                        if(current!=0 && (current^delta)<0)
                        {
                            need[groups++]=new Demand{Amount=current,Last=last};
                            current=0;
                        }
                        current+=delta;
                        last=amount;
                        stat.Demand=unchecked(stat.Demand+amount);
                        stat.Consumed=unchecked(stat.Consumed+amount);
                        writes[head++]=i;
                        ++grants;
                        continue;
                    }
                }
                if(c.DidConsumeLastTick) writes[head++]=~i;
            }
            if(current!=0) need[groups++]=new Demand{Amount=current,Last=last};
            part.Start=from; part.Changes=head-from; part.Grants=grants; part.Count=groups;
        }

        private int Finish(int g,ref Ledger book)
        {
            if((uint)book.Current>(uint)g) return 0;
            book.Changed=book.Grants=0;
            foreach(var part in segments)
            {
                if(part.Count<0) return 0;
                var sums=part.Sum;
                for(int i=0;i<bins;i++)
                {
                    ref var a=ref proto[i]; ref var b=ref sums[i];
                    a.Max=unchecked(a.Max+b.Max);
                    a.Demand=unchecked(a.Demand+b.Demand);
                    a.Consumed=unchecked(a.Consumed+b.Consumed);
                }
                if(part.Changes!=0 && part.Start!=book.Changed) Array.Copy(dirty,part.Start,dirty,book.Changed,part.Changes);
                book.Changed+=part.Changes;
                book.Grants+=part.Grants;
                runs+=part.Count;
                for(int j=0;j<part.Count;++j)
                {
                    long signed=part.Need[j].Amount;
                    bool surplus=signed<0;
                    long left=surplus?-signed:signed;
                    if(surplus) book.Extra=unchecked(book.Extra+(int)left);
                    else book.Demand=unchecked(book.Demand+(int)left);
                    book.Consumed=unchecked(book.Consumed+(int)left);
                    // A following consumer in this run has exactly the same
                    // eligibility and will observe all newly exhausted rows.
                    // The last consumer must retain every lagging cursor:
                    // the next run can test a different surplus predicate.
                    int last=part.Need[j].Last;
                    if(left>last && !Draw(ref book,g,left-last,surplus,true)) return 0;
                    if(!Draw(ref book,g,last,surplus,false)) return 0;
                }
            }
            return 1;
        }

        private static bool Draw(ref Ledger book,int g,long left,bool surplus,bool more)
        {
            for(int k=book.Current;k<g && left>0;k++)
            {
                ref var generator=ref source[k];
                if(surplus && generator.Surplus==0) break;
                if(generator.Quantity<=0) { ++book.Current; continue; }
                int take=left<generator.Quantity?(int)left:generator.Quantity;
                generator.Quantity-=take; left-=take;
                if(more && left>0) ++book.Current;
            }
            if(left>0 && book.Available>0)
            {
                int take=left<book.Available?(int)left:book.Available;
                book.Available-=take;
                left-=take;
            }
            return left==0 || book.Ignore!=0;
        }

        internal int Process(Source[] src,int n,int g,int k,ref Ledger book)
        {
            long start=Stopwatch.GetTimestamp();
            Reserve(ref typed,n);
            if(length>n) Array.Clear(typed,n,length-n);
            length=n; bins=k; list=src; rows+=n;
            try
            {
                ServiceLanes.Invoke(ServiceLanes.Grid,limit,run);
            }
            finally { list=null!; }
            int ok=Finish(g,ref book);
            ticks+=Stopwatch.GetTimestamp()-start;
            if(ok==1) ++passes; else ++rejected;
            return ok;
        }
    }
}
