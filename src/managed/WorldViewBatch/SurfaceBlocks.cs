using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core.Terrain;
using Provider=Mafi.Core.Vehicles.VehicleSurfaceProvider;
using Entries=Mafi.Collections.Dict<Mafi.Tile2i,Mafi.Core.Vehicles.VehicleSurfaceProvider.SurfaceHeights>;

namespace CoISimProfiler;

// Build a conservative index of 8x8 blocks containing static vehicle
// surfaces. A one-tile halo admits even a 2x2 lookup with a single test.
// Never cache terrain, water, ramp or entity heights.
internal static class SurfaceBlocks
{
    private static int available,flags,thread,version,stride,width,size,stable,gap;
    private static int checks,builds,point,quad,blocked,cold,edits;
    private static Entries? source;
    private static ulong[] atlas=Array.Empty<ulong>();
    internal static void BeginWindow()
    {
        thread=Environment.CurrentManagedThreadId;
        checks=builds=point=quad=blocked=cold=edits=0;
    }
    internal static void Select(int requested)
    {
        if((uint)requested>3) throw new ArgumentOutOfRangeException(nameof(requested));
        flags=requested&available;
        BeginWindow();
    }
    internal static void Reset()
    {
        available=0;
        source=null;
        atlas=Array.Empty<ulong>();
        Select(0);
    }
    internal static string Report()=>FormattableString.Invariant(
        $"sb_cap={available} sb_mode={flags} sb_checks={checks} sb_build={builds} sb_edit={edits} sb_cold={cold} sb_blocked={blocked} sb_pt={point} sb_quad={quad}");
    private static void Mark(int block)=>atlas[block>>6]|=1UL<<block;
    private static void Rebuild(Entries entries)
    {
        int rows=1+(size-1)/width;
        stride=(width+7)>>3;
        int words=(stride*((rows+7)>>3)+63)>>6;
        if(atlas.Length!=words) atlas=new ulong[words];
        else Array.Clear(atlas,0,words);
        foreach(var pair in entries)
        {
            int x=pair.Key.X,y=pair.Key.Y;
            if((uint)x>=(uint)width || (uint)y>=(uint)rows) continue;
            int i=(x>>3)+(y>>3)*stride;
            Mark(i);
            if(x>0 && (x&7)==0)
            {
                Mark(i-1);
                if(y>0 && (y&7)==0) Mark(i-1-stride);
            }
            if(y>0 && (y&7)==0) Mark(i-stride);
        }
        ++builds;
    }

    private static bool Empty(Entries entries,int generation,int w,int n,int x,int y)
    {
        ++checks;
        if(!ReferenceEquals(entries,source) || version!=generation || w!=width || n!=size)
        {
            source=entries;
            version=generation;
            width=w;
            size=n;
            // Frequent edits should never turn a point lookup into repeated
            // whole-table scans. Wait for a stable run after each mutation.
            stable=128;
            ++edits;
        }
        if(stable>0)
        {
            if(--stable!=0) { ++cold; return false; }
            if(!entries.HasDefaultComparer || entries.Count>200000 || w>65536 || n>134217728)
            { stable=128; ++cold; return false; }
            Rebuild(entries);
        }
        int i=(x>>3)+(y>>3)*stride;
        if((atlas[i>>6]&(1UL<<i))==0) return true;
        ++blocked;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int At(int i,bool water,HeightTilesF[] heights,ushort[] states,TileSurfaceData[] surfaces)
    {
        int h=water && (states[i]&4)!=0?0:heights[i].Value.RawValue;
        int raw=surfaces[i].RawValue;
        if((raw&255)==0) return h;
        int floor=((raw>>19)<<10)+gap;
        if((raw&2048)!=0) floor+=128+(((raw>>17)&3)<<8);
        return h>floor?h:floor;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Lerp(int from,int to,int fraction)
    {
        if(from==to) return from;
        long d=(long)(to-from)*fraction;
        return from+(int)((d+(d<0?-50000:50000))/100000);
    }

    private static bool Point(Tile2i tile,bool water,ref bool built,int w,Entries entries,int generation,
        HeightTilesF[] heights,ushort[] states,TileSurfaceData[] surfaces,out HeightTilesF result)
    {
        result=default;
        int x=tile.X,y=tile.Y,n=heights.Length;
        if(thread!=Environment.CurrentManagedThreadId || x<0 || y<0 || x>=w ||
           (long)y*w+x>=n || n>states.Length || n>surfaces.Length ||
           !Empty(entries,generation,w,n,x,y)) return false;
        ++point;
        built=true;
        result=new HeightTilesF(Fix32.FromRaw(At(y*w+x,water,heights,states,surfaces)));
        return true;
    }
    private static bool Quad(Tile2f pos,bool water,int w,Entries entries,int generation,
        HeightTilesF[] heights,ushort[] states,TileSurfaceData[] surfaces,out HeightTilesF result)
    {
        result=default;
        int x=pos.X.RawValue>>10,y=pos.Y.RawValue>>10,n=heights.Length;
        if(thread!=Environment.CurrentManagedThreadId || x<0 || y<0 || w<2 || x>=w-1 ||
           ((long)y+1)*w+x+1>=n || n>states.Length || n>surfaces.Length ||
           !Empty(entries,generation,w,n,x,y)) return false;
        int i=y*w+x;
        int a=At(i,water,heights,states,surfaces), b=At(i+1,water,heights,states,surfaces);
        int c=At(i+w,water,heights,states,surfaces), d=At(i+w+1,water,heights,states,surfaces);
        const int limit=1<<29;
        if((uint)(a+limit)>2*limit || (uint)(b+limit)>2*limit ||
           (uint)(c+limit)>2*limit || (uint)(d+limit)>2*limit) return false;
        ++quad;
        int fy=((pos.Y.RawValue&1023)*100000)>>10;
        int fx=((pos.X.RawValue&1023)*100000)>>10;
        result=new HeightTilesF(Fix32.FromRaw(Lerp(Lerp(a,c,fy),Lerp(b,d,fy),fx)));
        return true;
    }
    private static IEnumerable<CodeInstruction> Bind(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        int call=c.FindIndex(i=>i.operand is MethodInfo m && m.DeclaringType==typeof(SurfaceAtlas) &&
            (m.Name==nameof(Point) || m.Name==nameof(Quad)));
        if(call<0 && available==0) return c;
        if(call<=6 || (c[0].operand as FieldInfo)?.DeclaringType!=typeof(SurfaceAtlas) ||
           c[3].opcode!=OpCodes.Brfalse || c[call+1].opcode!=OpCodes.Brfalse || c[call+3].opcode!=OpCodes.Ret)
            throw new NotSupportedException("Expected SurfaceAtlas dispatch");
        var code=c.Take(call+4).Select(i=>i.Clone()).ToList();
        var fallback=generator.DefineLabel();
        c[0].labels.Add(fallback);
        code[0]=CodeInstruction.LoadField(typeof(SurfaceBlocks),nameof(flags));
        code[3].operand=fallback;
        code[call]=CodeInstruction.Call(typeof(SurfaceBlocks),((MethodInfo)c[call].operand).Name);
        code[call+1].operand=fallback;
        c.InsertRange(0,code);
        return c;
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Provider).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        var methods=new[]{"GetVehicleSurfaceAt","GetInterpolatedVehicleSurfaceAt"}
            .Select(s=>AccessTools.DeclaredMethod(typeof(Provider),s)).ToArray();
        foreach(var m in methods)
        {
            var p=Harmony.GetPatchInfo(m);
            if(p==null || p.Transpilers.Count!=1 || p.Transpilers[0].PatchMethod.DeclaringType!=typeof(SurfaceAtlas) ||
               p.Prefixes.Count+p.Postfixes.Count+p.Finalizers.Count!=0) return;
        }
        if(AccessTools.GetDeclaredMethods(typeof(Entries)).Any(m=>Harmony.GetPatchInfo(m)?.Owners.Count>0)) return;
        gap=Provider.SURFACE_REL_HEIGHT.Value.RawValue;
        foreach(var m in methods)
            h.Patch(m,transpiler:new HarmonyMethod(typeof(SurfaceBlocks),nameof(Bind)){priority=Priority.Last});
        available=3;
    }
}
