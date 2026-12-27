using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Notifications;
using Load=Mafi.Core.Factory.ElectricPower.ElectricityConsumer;
using Source=Mafi.Core.Factory.ElectricPower.IElectricityConsumerInternal;
using Row=CoISimProfiler.WaveGrid.Consumer;

namespace CoISimProfiler;

// b640. Cache only concrete type witnesses, never charges, requirements,
// priority or notification state. Every read ends before the native grid
// call. A failed witness causes a full original read on the untouched grid.
internal static class GridRead
{
    private static readonly ParallelOptions parallel=new ParallelOptions{MaxDegreeOfParallelism=4};
    private static readonly Action<int> worker=Run;
    private static int available,mode,calls,hits,misses,total,failed,busy,last;
    internal static bool Ready=>available==1;
    private static long elapsed;
    private static Load[] witness=Array.Empty<Load>();
    private static readonly int[] newTypes=new int[4];
    private static int length;
    private static Source[] data=null!;
    private static Row[] output=null!;

    internal static void BeginWindow()
    {
        calls=hits=misses=total=failed=0;
        elapsed=0;
    }
    internal static void Select(int choice)
    {
        if((uint)choice>2) throw new ArgumentOutOfRangeException(nameof(choice));
        mode=available==1?choice:0;
        BeginWindow();
    }
    internal static void Reset()
    {
        available=0;
        last=0;
        witness=Array.Empty<Load>();
        data=null!;
        output=null!;
        Select(0);
    }
    internal static string Report()=>FormattableString.Invariant(
        $"gr_cap={available} gr_mode={mode} gr_calls={calls} gr_rows={total} gr_cached={hits} gr_cast={misses} gr_stock={failed} gr_ms={elapsed*1000.0/Stopwatch.Frequency:F5}");

    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Load).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        bool Plain(Type t,string name,int n)
        {
            var m=AccessTools.DeclaredPropertyGetter(t,name);
            return m!=null && m.GetMethodBody()?.GetILAsByteArray()?.Length==n &&
                !(Harmony.GetPatchInfo(m)?.Owners.Count>0);
        }
        foreach(string n in new[]{"ProtoToken","PowerRequired","PowerCharged","IsEnabled","IsSurplusConsumer","DidConsumeLastTick"})
            if(!Plain(typeof(Load),n,7)) return;
        if(!Plain(typeof(Load),"NotEnoughPower",12) || !Plain(typeof(EntityNotificator),"IsActive",15) ||
            !Plain(typeof(EntityNotificator),"NotificationId",7) || !Plain(typeof(NotificationId),"IsValid",10)) return;
        available=1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Copy(Load p,ref Row r)
    {
        r.Token=p.ProtoToken;
        r.Required=p.PowerRequired.Value;
        r.Charged=p.PowerCharged.Value;
        r.Flags=(p.IsEnabled?1:0)|(p.IsSurplusConsumer?2:0)|(p.NotEnoughPower?4:0)|(p.DidConsumeLastTick?8:0);
    }

    private static int Fill(Source[] items,Load[] typed,Row[] dst,int from,int end)
    {
        int i=from,cold=0;
        while(i<end)
        {
            // Resolve references ahead of the scattered consumer reads.
            // Adjacent output rows share one contiguous 64-byte block.
            if(i+4<=end)
            {
                Load a=typed[i],b=typed[i+1],c=typed[i+2],d=typed[i+3];
                if(a!=null && b!=null && c!=null && d!=null &&
                    ReferenceEquals(a,items[i]) && ReferenceEquals(b,items[i+1]) &&
                    ReferenceEquals(c,items[i+2]) && ReferenceEquals(d,items[i+3]))
                {
                    Copy(a,ref dst[i]);
                    Copy(b,ref dst[i+1]);
                    Copy(c,ref dst[i+2]);
                    Copy(d,ref dst[i+3]);
                    i+=4;
                    continue;
                }
            }
            var old=typed[i];
            if(old==null || !ReferenceEquals(old,items[i]))
            {
                if(items[i] is not Load current || current.GetType()!=typeof(Load)) return -1;
                typed[i]=old=current;
                ++cold;
            }
            Copy(old,ref dst[i]);
            ++i;
        }
        return cold;
    }
    private static void Run(int lane)
    {
        int stride=(length>>4)<<2;
        newTypes[lane]=Fill(data,witness,output,lane*stride,lane==3?length:(lane+1)*stride);
    }
    internal static bool Try(Source[] items,int n,Row[] input)
    {
        if(mode==0 || n<256 || n>2000000 || n>items.Length || n>input.Length ||
           Interlocked.CompareExchange(ref busy,1,0)!=0) return false;
        long begin=Stopwatch.GetTimestamp();
        ++calls;
        try
        {
            if(witness.Length<n) witness=new Load[Math.Max(n,Math.Min(2000000,n+n/8))];
            else if(last>n) Array.Clear(witness,n,last-n);
            last=n;
            int cold;
            if(mode==2 && n>=2048)
            {
                data=items;
                output=input;
                length=n;
                ServiceLanes.Invoke(ServiceLanes.Grid,parallel,worker);
                cold=0;
                for(int i=0;i<4;++i)
                {
                    if(newTypes[i]<0) { ++failed; return false; }
                    cold+=newTypes[i];
                }
            }
            else
            {
                cold=Fill(items,witness,input,0,n);
                if(cold<0) { ++failed; return false; }
            }
            hits+=n-cold;
            misses+=cold;
            total+=n;
            return true;
        }
        finally
        {
            data=null!;
            output=null!;
            elapsed+=Stopwatch.GetTimestamp()-begin;
            Volatile.Write(ref busy,0);
        }
    }
}
