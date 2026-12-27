using System;
using System.Runtime.InteropServices;
using System.Threading;
using Mafi;
using Mafi.Core.Products;
using Mafi.Core.Terrain;
using Tile=Mafi.Tile2iAndIndex;
using Receivers=Mafi.Option<Mafi.Event<Mafi.Core.Terrain.MaterialConversionResult>>;

namespace CoISimProfiler;

internal static unsafe class LayerNative
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Api();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Read(Tile* tiles,int n,ushort* flags,TileMaterialLayers* maps,ulong* pending,
        ThicknessTilesF* dry,ThicknessTilesF* wet,TerrainMaterialSlimId* targets,byte* callbacks,int count,
        int depth,int limit,void* output,int lead);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Write(Tile* tiles,int n,void* plan,TileMaterialLayers* maps,ulong* queued,ulong* changed,
        ulong* pending,int lead,out int spare);
    [DllImport("kernel32.dll",ExactSpelling=true,CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern IntPtr LoadLibraryExW(string file,IntPtr unused,uint flags);
    [DllImport("kernel32.dll",ExactSpelling=true,CharSet=CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr module,string symbol);
    [DllImport("kernel32.dll",ExactSpelling=true)] private static extern bool FreeLibrary(IntPtr module);
    private static IntPtr handle;
    private static Read read=null!;
    private static Write write=null!;
    private static int available,mode,reads,writes,spared;
    internal static bool Ready=>available!=0;
    internal static void BeginWindow()=>reads=writes=spared=0;
    internal static void Select(int flags)
    {
        if((uint)flags>7) throw new ArgumentOutOfRangeException(nameof(flags));
        mode=available!=0?flags:0;
        BeginWindow();
    }
    internal static void Reset()
    {
        LayerCycle.Close();
        available=mode=0;
        BeginWindow();
        read=null!; write=null!;
        if(handle!=IntPtr.Zero) { FreeLibrary(handle); handle=IntPtr.Zero; }
    }
    internal static string Report()=>FormattableString.Invariant(
        $"ln_cap={available} ln_mode={mode} ln_read={reads} ln_write={writes} ln_spared={spared}");
    internal static void Open(string root)=>OpenModule(System.IO.Path.Combine(root,"native","CoISimWave.dll"));
    private static void OpenModule(string file)
    {
        Reset();
        if(!System.IO.File.Exists(file) || IntPtr.Size!=8 || sizeof(Tile)!=8 || sizeof(TileMaterialLayers)!=24 ||
           sizeof(ThicknessTilesF)!=4 || sizeof(TerrainMaterialSlimId)!=1 ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b") ||
           typeof(TerrainManager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b")) return;
        var row=HarmonyLib.AccessTools.Inner(typeof(LayerScatter),"Row");
        if(row==null || !row.IsLayoutSequential || Marshal.SizeOf(row)!=36 ||
           Marshal.OffsetOf(row,"Kind").ToInt32()!=0 || Marshal.OffsetOf(row,"Enqueue").ToInt32()!=4 ||
           Marshal.OffsetOf(row,"Spill").ToInt32()!=8 || Marshal.OffsetOf(row,"Next").ToInt32()!=12) return;
        handle=LoadLibraryExW(System.IO.Path.GetFullPath(file),IntPtr.Zero,0x800);
        if(handle==IntPtr.Zero) return;
        var r=GetProcAddress(handle,"wave_layer_read");
        var w=GetProcAddress(handle,"wave_layer_commit");
        var api=GetProcAddress(handle,"wave_layer_abi");
        if(r==IntPtr.Zero || w==IntPtr.Zero || api==IntPtr.Zero ||
           Marshal.GetDelegateForFunctionPointer<Api>(api)()!=0x12418){ Reset(); return; }
        read=Marshal.GetDelegateForFunctionPointer<Read>(r);
        write=Marshal.GetDelegateForFunctionPointer<Write>(w);
        LayerCycle.Attach(handle,GetProcAddress);
        available=1;
    }
    // Page.Split must already have proved a strictly increasing in-range
    // slice and disjoint bitmap words. Callback references stay managed.
    internal static bool TryPlan<T>(int lane,Tile[] tiles,int first,int[] cut,T[] rows,TileMaterialLayers[] maps,
        ulong[] pending,ushort[] flags,ThicknessTilesF[] dry,ThicknessTilesF[] wet,TerrainMaterialSlimId[] targets,
        Receivers[] calls,int depth,int limit) where T:unmanaged
    {
        if((mode&1)==0 || sizeof(T)!=36) return false;
        int start=cut[lane],n=cut[lane+1]-start;
        int types=Math.Min(256,Math.Min(Math.Min(dry.Length,wet.Length),Math.Min(targets.Length,calls.Length)));
        if(n<=0 || n>1024 || start<0 || first<0 || start+n>rows.Length || start+n>tiles.Length-first || types<=0)
            return false;
        byte* blocked=stackalloc byte[256];
        for(int i=0;i<types;i++) blocked[i]=calls[i].HasValue?(byte)1:(byte)0;
        fixed(Tile* t=tiles) fixed(T* r=rows) fixed(TileMaterialLayers* m=maps) fixed(ulong* b=pending)
        fixed(ushort* f=flags) fixed(ThicknessTilesF* a=dry,w=wet) fixed(TerrainMaterialSlimId* d=targets)
            read(t+first+start,n,f,m,b,a,w,d,blocked,types,depth,limit,r+start,(mode&4)!=0?24:0);
        Interlocked.Add(ref reads,n);
        return true;
    }
    internal static bool TryApply<T>(int lane,Tile[] tiles,int first,int[] cut,T[] rows,TileMaterialLayers[] maps,
        ulong[] pending,ulong[] queued,ulong[] changed,int[] touches) where T:unmanaged
    {
        if((mode&2)==0 || sizeof(T)!=36) return false;
        int start=cut[lane],n=cut[lane+1]-start;
        if(n<=0 || n>1024 || start<0 || first<0 || start+n>rows.Length || start+n>tiles.Length-first) return false;
        int skip;
        fixed(Tile* t=tiles) fixed(T* r=rows) fixed(TileMaterialLayers* m=maps)
        fixed(ulong* b=pending,q=queued,c=changed)
            touches[lane]=write(t+first+start,n,r+start,m,q,c,b,(mode&4)!=0?24:0,out skip);
        Interlocked.Add(ref writes,n);
        Interlocked.Add(ref spared,skip);
        return true;
    }
}
