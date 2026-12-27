using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Terrain;
using Mafi.Core.Vehicles;
using Provider=Mafi.Core.Vehicles.VehicleSurfaceProvider;
using Entries=Mafi.Collections.Dict<Mafi.Tile2i,Mafi.Core.Vehicles.VehicleSurfaceProvider.SurfaceHeights>;

namespace CoISimProfiler;

// b640. Consolidate vehicle queries across motion, route building and the
// simulation-side lazy height read used by DynamicGroundEntityMb. No view,
// routing, terrain mutation or save hooks. Entity heights and terrain data
// are authoritative at every call, even in the middle of a simulation step.
internal static class SurfaceAtlas
{
    internal const int Single=1,Interpolated=2;
    private static int available,mode,thread,points,quads,checks,misses,entities,versionChanges,fallbacks;
    private static Entries? owner;
    private static int prior;
    private static readonly Hole[] empty=new Hole[32768];
    private static int gap,blocked;
    private struct Hole
    {
        internal int Version,X,Y;
        internal bool Valid;
    }
    internal static void BeginWindow()
    {
        thread=Environment.CurrentManagedThreadId;
        points=quads=checks=misses=entities=versionChanges=fallbacks=0;
    }
    internal static void Select(int flags)
    {
        if((uint)flags>3) throw new ArgumentOutOfRangeException(nameof(flags));
        mode=flags&available;
        BeginWindow();
    }
    internal static void Reset()
    {
        Select(0);
        owner=null;
        available=0;
        Array.Clear(empty,0,empty.Length);
    }
    internal static string Report()=>FormattableString.Invariant(
        $"sa_cap={available} sa_mode={mode} sa_single={points} sa_quad={quads} sa_checks={checks} sa_miss={misses} sa_entity={entities} sa_version={versionChanges} sa_fallback={fallbacks}");

    // Mafi.Dict increments m_version when inserting, replacing or removing
    // a key. GetRefValue may change an existing record without incrementing
    // it. Cache absent keys only. Read present records live, including
    // construction state, even if the version is unchanged.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Bind(Entries entries,int version)
    {
        if(!ReferenceEquals(entries,owner))
        {
            owner=entries;
            prior=version;
            Array.Clear(empty,0,empty.Length);
        }
        else if(version!=prior)
        {
            if(version<prior) Array.Clear(empty,0,empty.Length);
            prior=version;
            ++versionChanges;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int At(int x,int y,int i,bool water,Entries entries,int version,
        HeightTilesF[] heights,ushort[] flags,TileSurfaceData[] surfaces,out bool built)
    {
        ++checks;
        int key=unchecked((x*73856093 ^ y*19349663)&32767);
        ref var h=ref empty[key];
        if(!h.Valid || h.Version!=version || h.X!=x || h.Y!=y)
        {
            ++misses;
            if(entries.TryGetValue(new Tile2i(x,y),out var e))
            {
                ++entities;
                if(e.Height.Value.RawValue==blocked)
                {
                    built=false;
                    return water && (flags[i]&4)!=0 ? 0 : heights[i].Value.RawValue;
                }
                built=e.Count==e.ConstructedCount;
                return e.Height.Value.RawValue;
            }
            h.Valid=true;
            h.Version=version;
            h.X=x;
            h.Y=y;
        }
        built=true;
        int terrain=water && (flags[i]&4)!=0 ? 0 : heights[i].Value.RawValue;
        int raw=surfaces[i].RawValue;
        if((raw&255)==0) return terrain;
        // TileSurfaceData.Height: signed high 13 bits, plus (n+1/2)/4
        // for the four ramp offsets. All values are exact multiples of 128.
        int floor=((raw>>19)<<10)+gap;
        if((raw&2048)!=0) floor+=128+(((raw>>17)&3)<<8);
        return floor>terrain?floor:terrain;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Lerp(int from,int to,int fraction)
    {
        if(from==to) return from;
        long d=(long)(to-from)*fraction;
        return from+(int)((d+(d<0?-50000:50000))/100000);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Valid(int x,int y,int w,int pad,HeightTilesF[] heights,ushort[] flags,TileSurfaceData[] surfaces)
    {
        if(x<0 || y<0 || x>=w-pad) return false;
        long last=((long)y+pad)*w+x+pad;
        return last<heights.Length && last<flags.Length && last<surfaces.Length;
    }
    private static bool Point(Tile2i tile,bool water,ref bool built,int w,Entries entries,int version,
        HeightTilesF[] heights,ushort[] flags,TileSurfaceData[] surfaces,out HeightTilesF result)
    {
        result=default;
        if(thread!=Environment.CurrentManagedThreadId) return false;
        int x=tile.X,y=tile.Y;
        if(!Valid(x,y,w,0,heights,flags,surfaces)) { ++fallbacks; return false; }
        Bind(entries,version);
        ++points;
        result=new HeightTilesF(Fix32.FromRaw(At(x,y,y*w+x,water,entries,version,heights,flags,surfaces,out built)));
        return true;
    }

    private static bool Quad(Tile2f pos,bool water,int w,Entries entries,int version,HeightTilesF[] heights,
        ushort[] flags,TileSurfaceData[] surfaces,out HeightTilesF result)
    {
        result=default;
        if(thread!=Environment.CurrentManagedThreadId) return false;
        int x=pos.X.RawValue>>10,y=pos.Y.RawValue>>10;
        if(!Valid(x,y,w,1,heights,flags,surfaces)) { ++fallbacks; return false; }
        Bind(entries,version);
        int i=y*w+x;
        int a=At(x,y,i,water,entries,version,heights,flags,surfaces,out _);
        int b=At(x+1,y,i+1,water,entries,version,heights,flags,surfaces,out _);
        int c=At(x,y+1,i+w,water,entries,version,heights,flags,surfaces,out _);
        int d=At(x+1,y+1,i+w+1,water,entries,version,heights,flags,surfaces,out _);
        const int safe=1<<29;
        if((uint)(a+safe)>2*safe || (uint)(b+safe)>2*safe || (uint)(c+safe)>2*safe || (uint)(d+safe)>2*safe)
        { ++fallbacks; return false; }
        ++quads;
        // Preserve the original Y-then-X order and the truncation in
        // Fix32.ToPercent() before the signed Percent.Apply roundings.
        int fy=((pos.Y.RawValue&1023)*100000)>>10;
        int fx=((pos.X.RawValue&1023)*100000)>>10;
        result=new HeightTilesF(Fix32.FromRaw(Lerp(Lerp(a,c,fy),Lerp(b,d,fy),fx)));
        return true;
    }

    private static IEnumerable<CodeInstruction> Dispatch(IEnumerable<CodeInstruction> instructions,
        ILGenerator generator,MethodBase __originalMethod)
    {
        var c=instructions.ToList();
        bool quad=__originalMethod.Name=="GetInterpolatedVehicleSurfaceAt";
        if(c.Count!=(quad?64:47) || (c[quad?5:4].operand as MethodInfo)?.Name!=
            (quad?"GetVehicleSurfaceAt":"GetEntityVehicleSurfaceAt")) throw new NotSupportedException("Vehicle heights");
        var original=generator.DefineLabel();
        var result=generator.DeclareLocal(typeof(HeightTilesF));
        var data=AccessTools.Inner(typeof(TerrainManager),"TerrainData");
        var add=new List<CodeInstruction>{
            CodeInstruction.LoadField(typeof(SurfaceAtlas),nameof(mode)),
            new CodeInstruction(quad?OpCodes.Ldc_I4_2:OpCodes.Ldc_I4_1),
            new CodeInstruction(OpCodes.And),new CodeInstruction(OpCodes.Brfalse,original),
            new CodeInstruction(OpCodes.Ldarg_1),new CodeInstruction(OpCodes.Ldarg_2)
        };
        void Terrain()
        {
            add.Add(new CodeInstruction(OpCodes.Ldarg_0));
            add.Add(CodeInstruction.LoadField(typeof(Provider),"m_terrainManager"));
        }
        if(!quad) add.Add(new CodeInstruction(OpCodes.Ldarg_3));
        Terrain();
        add.Add(CodeInstruction.LoadField(typeof(TerrainManager),"<TerrainWidth>k__BackingField"));
        add.Add(new CodeInstruction(OpCodes.Ldarg_0));
        add.Add(CodeInstruction.LoadField(typeof(Provider),"m_surfaceHeights"));
        add.Add(new CodeInstruction(OpCodes.Dup));
        add.Add(CodeInstruction.LoadField(typeof(Entries),"m_version"));
        foreach(var field in new[]{"Heights","Flags","Surfaces"})
        {
            Terrain();
            add.Add(CodeInstruction.LoadField(typeof(TerrainManager),"m_data",true));
            add.Add(CodeInstruction.LoadField(data,field));
        }
        add.Add(new CodeInstruction(OpCodes.Ldloca,result));
        add.Add(CodeInstruction.Call(typeof(SurfaceAtlas),quad?nameof(Quad):nameof(Point)));
        add.Add(new CodeInstruction(OpCodes.Brfalse,original));
        add.Add(new CodeInstruction(OpCodes.Ldloc,result));
        add.Add(new CodeInstruction(OpCodes.Ret));
        c[0].labels.Add(original);
        c.InsertRange(0,add);
        return c;
    }

    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(TerrainManager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        foreach(var t in new[]{typeof(Provider),typeof(TerrainManager),typeof(TileSurfaceData),typeof(Entries)})
            foreach(var m in AccessTools.GetDeclaredMethods(t))
                if(new[]{"GetVehicleSurfaceAt","GetInterpolatedVehicleSurfaceAt","GetEntityVehicleSurfaceAt",
                    "GetHeight","GetTileIndex","IsOcean","GetHeightOrOceanSurface","TryGetTileSurface",
                    "get_TerrainWidth","get_IsValid","get_IsRamp","get_Height","insert","TryGetValue","TryRemove"}.Contains(m.Name) &&
                    Harmony.GetPatchInfo(m)?.Owners.Count>0) return;
        gap=Provider.SURFACE_REL_HEIGHT.Value.RawValue;
        blocked=Provider.VEHICLE_INACCESSIBLE_HEIGHT.Value.RawValue;
        foreach(var s in new[]{"GetVehicleSurfaceAt","GetInterpolatedVehicleSurfaceAt"})
            h.Patch(AccessTools.DeclaredMethod(typeof(Provider),s),transpiler:new HarmonyMethod(typeof(SurfaceAtlas),nameof(Dispatch)));
        available=Single|Interpolated;
    }
}
