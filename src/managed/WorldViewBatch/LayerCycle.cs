using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Products;
using Mafi.Core.Terrain;
using Tile=Mafi.Tile2iAndIndex;
using Tiles=Mafi.Collections.ReadonlyCollections.ReadOnlyArraySlice<Mafi.Tile2iAndIndex>;
using Receivers=Mafi.Option<Mafi.Event<Mafi.Core.Terrain.MaterialConversionResult>>;

namespace CoISimProfiler;

// b640. Dispatch one whole recovery page to the existing prefetch kernel.
// Keep all allocations, callback boundaries and the overflow free-list on
// the simulation thread in their original order. This option owns LayerNative
// mode selection, and must be selected after all existing layer options.
internal static unsafe class LayerCycle
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Version();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Sort(Tile* items,int n);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Send(Tile* items,int n,ulong* seen,int words,int total,Tile** streams,int* counts);
    private static Sort sort=null!;
    private static Send send=null!;
    private static readonly AccessTools.StructFieldRef<LystStruct<Tile>,int> length=
        AccessTools.StructFieldRefAccess<LystStruct<Tile>,int>("<Count>k__BackingField");
    private static readonly AccessTools.StructFieldRef<BitMap,ulong[]> words=
        AccessTools.StructFieldRefAccess<BitMap,ulong[]>("m_data");
    private static readonly AccessTools.StructFieldRef<Tiles,Tile[]> array=
        AccessTools.StructFieldRefAccess<Tiles,Tile[]>("m_array");
    private static readonly AccessTools.StructFieldRef<Tiles,int> first=
        AccessTools.StructFieldRefAccess<Tiles,int>("m_startIndex");

    [ThreadStatic] private static int[]? span;
    private static int enabled,read,write,visits,inserted,radix,native,peak;
    private static long ticks;
    internal static bool QueueEnabled=>(enabled&10)!=0;
    internal static string Report()=>FormattableString.Invariant(
        $"lc_mode={enabled} lc_read={read} lc_write={write} lc_visits={visits} lc_add={inserted} lc_radix={radix} lc_native={native} lc_peak={peak} lc_queue_ms={ticks*1000.0/Stopwatch.Frequency:F5}");
    internal static void BeginWindow() { read=write=visits=inserted=radix=native=peak=0; ticks=0; }
    internal static void Reset() { enabled=0; span=null; BeginWindow(); }
    internal static void Close() { Reset(); sort=null!; send=null!; }
    internal static void Attach(IntPtr module,Func<IntPtr,string,IntPtr> get)
    {
        Close();
        var api=get(module,"wave_cycle_abi");
        var order=get(module,"wave_cycle_sort");
        var submit=get(module,"wave_cycle_enqueue");
        if(api==IntPtr.Zero || order==IntPtr.Zero || submit==IntPtr.Zero || sizeof(Tile)!=8 ||
           Marshal.GetDelegateForFunctionPointer<Version>(api)()!=0x00010808) return;
        sort=Marshal.GetDelegateForFunctionPointer<Sort>(order);
        send=Marshal.GetDelegateForFunctionPointer<Send>(submit);
    }
    internal static void Select(int value)
    {
        if((uint)value>15) throw new ArgumentOutOfRangeException(nameof(value));
        bool Clean(Type t,string name)
        {
            var method=AccessTools.DeclaredMethod(t,name);
            return method!=null && !(Harmony.GetPatchInfo(method)?.Owners.Count>0);
        }
        if(typeof(TerrainManager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(BitMap).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) value=0;
        if(!LayerNative.Ready) value&=~1;
        if(sort==null || send==null) value&=~12;
        if((value&10)!=0 && (!Clean(typeof(BitMap),"SetBitReportChanged") || !Clean(typeof(BitMap),"getBitArrayIndex") ||
           !Clean(typeof(BitMap),"getBitMask"))) value&=~10;
        if((value&8)!=0 && (!Clean(typeof(LystStruct<Tile>),"get_Count") || !Clean(typeof(LystStruct<Tile>),"set_Count") ||
           !Clean(typeof(LystStruct<Tile>),"GetBackingArray") ||
           Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(LystStruct<Tile>),"Add",new[]{typeof(Tile)}))?.Owners.Count>0)) value&=~8;
        enabled=value;
        LayerNative.Select((value&1)!=0?7:0);
        BeginWindow();
    }

    internal static bool Order(Tile[] items,int start,int count,ref int high)
    {
        if((enabled&4)==0 || (uint)start>(uint)items.Length || count<80 || count>1024 || items.Length-start<count) return false;
        int result;
        fixed(Tile* input=items) result=sort(input+start,count);
        if(result==0) return false;
        if(result==2) ++high;
        ++radix;
        return true;
    }
    private static bool QueuePage(Tile[] source,int start,int n,ulong[] seen,ref int total,int at,LystStruct<Tile>[] lanes)
    {
        if(n>1048576) return false;
        int capacity=(n+7)>>3;
        Tile** output=stackalloc Tile*[8];
        int* added=stackalloc int[8];
        for(int i=0;i<8;++i)
        {
            ref var lane=ref lanes[(at-i)&63];
            var buffer=lane.GetBackingArray();
            int used=lane.Count;
            if(buffer==null || ReferenceEquals(buffer,source) || (uint)used>(uint)buffer.Length || buffer.Length-used<capacity)
                return false;
            for(int j=0;j<i;j++)
                if(ReferenceEquals(buffer,lanes[(at-j)&63].GetBackingArray())) return false;
            added[i]=0;
        }
        int count;
        fixed(Tile* a=lanes[at&63].GetBackingArray(), b=lanes[(at-1)&63].GetBackingArray(),
                    c=lanes[(at-2)&63].GetBackingArray(), d=lanes[(at-3)&63].GetBackingArray(),
                    e=lanes[(at-4)&63].GetBackingArray(), f=lanes[(at-5)&63].GetBackingArray(),
                    g=lanes[(at-6)&63].GetBackingArray(), h=lanes[(at-7)&63].GetBackingArray(), input=source)
        fixed(ulong* bits=seen)
        {
            output[0]=a; output[1]=b; output[2]=c; output[3]=d;
            output[4]=e; output[5]=f; output[6]=g; output[7]=h;
            for(int j=0;j<8;j++) output[j]+=lanes[(at-j)&63].Count;
            count=send(input+start,n,bits,seen.Length,total,output,added);
        }
        if(count<0) return false;
        total=unchecked(total+count);
        for(int j=0;j<8;j++) length(ref lanes[(at-j)&63])+=added[j];
        native+=n;
        return true;
    }

    internal static bool Read<T>(Tile[] sorted,int start,int count,T[] rows,TileMaterialLayers[] layers,
        ulong[] pending,ushort[] flags,ThicknessTilesF[] dry,ThicknessTilesF[] wet,TerrainMaterialSlimId[] targets,
        Receivers[] callbacks,int depth,int limit) where T:unmanaged
    {
        if((enabled&1)==0) return false;
        var cuts=span??=new int[2];
        cuts[1]=count;
        if(!LayerNative.TryPlan(0,sorted,start,cuts,rows,layers,pending,flags,dry,wet,targets,callbacks,depth,limit)) return false;
        read+=count;
        return true;
    }
    internal static bool Write<T>(Tile[] sorted,int start,int count,T[] rows,TileMaterialLayers[] layers,
        ulong[] pending,ulong[] queued,ulong[] changed,int[] touches) where T:unmanaged
    {
        var cuts=span??=new int[2];
        cuts[1]=count;
        if(!LayerNative.TryApply(0,sorted,start,cuts,rows,layers,pending,queued,changed,touches)) return false;
        write+=count;
        return true;
    }

    // Height and material batches share one rolling bitmap. Do not clear or
    // sort the input. Append only on a real bit transition, preserving the
    // original LystStruct.Add operation including growth of the eight queues.
    internal static bool Enqueue(Tiles input,ref BitMap seen,ref int total,int current,LystStruct<Tile>[] queues)
    {
        if((enabled&10)==0 || input.Length<32 || (uint)current>=64 || queues.Length!=64) return false;
        var bits=words(ref seen);
        var data=array(ref input);
        int start=first(ref input);
        if(bits==null || data==null || (uint)start>(uint)data.Length || data.Length-start<input.Length) return false;
        long begin=Stopwatch.GetTimestamp();
        int n=input.Length,prior=total;
        peak=Math.Max(peak,n);
        if((enabled&8)!=0 && QueuePage(data,start,n,bits,ref total,current-1,queues))
        {
            visits+=n; inserted+=total-prior;
            ticks+=Stopwatch.GetTimestamp()-begin;
            return true;
        }
        if((enabled&2)==0) return false;
        for(int i=start;i<start+n;i++)
        {
            var tile=data[i];
            int raw=tile.IndexRaw;
            int word=raw>>6;
            if((uint)word>=(uint)bits.Length)
            {
                // Keep the game's error hook. A malformed index is an
                // observable operation, not a negative occupancy witness.
                seen.SetBitReportChanged(raw);
                continue;
            }
            ulong row=bits[word],bit=1UL<<raw;
            if((row&bit)!=0) continue;
            bits[word]=row|bit;
            ++total;
            queues[(current-1-(total&7))&63].Add(tile);
        }
        visits+=n; inserted+=total-prior;
        ticks+=Stopwatch.GetTimestamp()-begin;
        return true;
    }
}
