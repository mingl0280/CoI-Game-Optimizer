using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Collections.ReadonlyCollections;
using Mafi.Core.PathFinding;
using Mafi.Core.Terrain;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Grid=Mafi.Core.PathFinding.ClearancePathabilityProvider;
using Row=Mafi.Numerics.UInt128;

namespace CoISimProfiler;

// b640 independent candidates. All keep order, time budgets and
// simulation events. In particular no terrain renderer is intercepted.
internal static class ServiceGrid
{
    internal const int DirtyCells=1, IntegerEstimate=2, RecoveryOrder=4, PackedWrites=8, Footprints=16;
    private static int mode;
    private static int batches,tiles,chunks,sorts,entries,estimates,writes,bitmaps;
    private static readonly AccessTools.FieldRef<Chunk,ulong> steep=AccessTools.FieldRefAccess<Chunk,ulong>("m_steepnessDirty");
    private static readonly AccessTools.FieldRef<Chunk,ulong> height=AccessTools.FieldRefAccess<Chunk,ulong>("m_heightClearanceDirty");
    private static readonly AccessTools.FieldRef<Chunk,bool> owes=AccessTools.FieldRefAccess<Chunk,bool>("m_simOwesRecomputeCharge");
    private sealed class Workspace
    {
        internal readonly int[] Counts=new int[768];
        internal readonly Tile2iAndIndex[] A=new Tile2iAndIndex[1024],B=new Tile2iAndIndex[1024];
    }
    [ThreadStatic] private static Workspace? storage;

    internal static void Select(int mask)
    {
        if((mask&~31)!=0) throw new ArgumentOutOfRangeException(nameof(mask));
        mode=mask;
        BeginWindow();
    }
    internal static void Reset(){ Select(0); storage=null; }
    internal static void BeginWindow()=>batches=tiles=chunks=sorts=entries=estimates=writes=bitmaps=0;
    internal static string Report()=>FormattableString.Invariant(
        $"sg_mode={mode} sg_batches={batches} sg_tiles={tiles} sg_new={chunks} sg_sorts={sorts} sg_ordered={entries} sg_estimates={estimates} sg_writes={writes} sg_bitmaps={bitmaps}");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dirty(Option<Chunk>[] data,int index,Set<Chunk> changed,ulong slopes,ulong clearance)
    {
        var item=data[index].ValueOrNull;
        if(item==null) return;
        ref ulong a=ref steep(item);
        ref ulong b=ref height(item);
        bool clean=(a|b)==0;
        owes(item)=true;
        a|=slopes;
        b|=clearance;
        if(clean) { changed.Add(item); ++chunks; }
    }

    private static bool Batch(TerrainManager terrain,Option<Chunk>[] data,Set<Chunk> changed,ReadOnlyArraySlice<Tile2iAndIndex> input)
    {
        if((mode&DirtyCells)==0 || input.Length<4) return false;
        ++batches;
        tiles+=input.Length;
        if(HeightServices.Slices.Grid(terrain,data,changed,input,Dirty)) return true;
        int width=terrain.Chunk8PerWidth;
        var lower=terrain.MinOnLimits;
        var upper=terrain.MaxOnLimitsExcl;
        foreach(var v in input)
        {
            int x=v.X,y=v.Y;
            if(x<lower.X || y<lower.Y || x>=upper.X || y>=upper.Y) continue;
            int p=(x>>3)+(y>>3)*width;
            int lx=x&7,ly=y&7;
            ulong bit=1UL<<((ly<<3)|lx);
            // Same first encounter order as the five individual marks.
            // No user callback is raised until the original set traversal.
            ulong a=bit|(lx==0?0:bit>>1)|(ly==0?0:bit>>8);
            ulong b=bit|((lx==0 || ly==0)?0:bit>>9);
            Dirty(data,p,changed,a,b);
            if(lx==0 && x!=0) Dirty(data,p-1,changed,bit<<7,ly==0?0:bit>>1);
            if(ly==0 && y!=0) Dirty(data,p-width,changed,bit<<56,lx==0?0:bit<<55);
            if(lx==0 && ly==0 && x!=0 && y!=0) Dirty(data,p-width-1,changed,0,1UL<<63);
        }
        return true;
    }

    private static IEnumerable<CodeInstruction> BatchLoop(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=75 || (c[2].operand as MethodInfo)?.Name!="Clear" ||
            (c[57].operand as FieldInfo)?.Name!="m_newlyDirtiedChunksTmp" ||
            (c[65].operand as MethodInfo)?.Name!="MarkPfDataAndOverlapNeighborsDirty")
            throw new NotSupportedException("Dirty cells");
        var next=generator.DefineLabel();
        c[56].labels.Add(next);
        c.InsertRange(3,new[]{new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.LoadField(typeof(Grid),"TerrainManager"),
            new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.LoadField(typeof(Grid),"m_data"),
            new CodeInstruction(OpCodes.Ldarg_0),c[57].Clone(),new CodeInstruction(OpCodes.Ldarg_1),
            CodeInstruction.Call(typeof(ServiceGrid),nameof(Batch)),new CodeInstruction(OpCodes.Brtrue,next)});
        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Small(int n)=>unchecked((uint)(n+65536))<=131072;
    private static bool Cost(Tile2i start,VehiclePfNode node,Tile2i goal,int length,out Fix32 cost)
    {
        cost=default;
        if((mode&IntegerEstimate)==0 || unchecked((uint)length)>65536) return false;
        var center=node.Area.CenterCoord;
        if(!Small(start.X) || !Small(start.Y) || !Small(center.X) || !Small(center.Y) || !Small(goal.X) || !Small(goal.Y))
            return false;
        int x=goal.X-center.X,y=goal.Y-center.Y;
        long raw=(Math.Abs(x)+Math.Abs(y))<<10;
        if(length>0)
        {
            long cross=Math.Abs((long)x*(goal.Y-start.Y)-(long)y*(goal.X-start.X));
            // Fix64 truncates the integral division before rounding the
            // resulting nonnegative quotient to 10 fractional bits.
            raw+=((cross<<6)+length)/(length<<1);
            if(raw>int.MaxValue) return false;
        }
        cost=Fix32.FromRaw((int)raw);
        ++estimates;
        return true;
    }

    private static IEnumerable<CodeInstruction> Estimate(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        var result=generator.DeclareLocal(typeof(Fix32));
        var original=generator.DefineLabel();
        c[0].labels.Add(original);
        c.InsertRange(0,new[]{new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Ldarg_2),new CodeInstruction(OpCodes.Ldarg_3),
            new CodeInstruction(OpCodes.Ldloca,result),CodeInstruction.Call(typeof(ServiceGrid),nameof(Cost)),
            new CodeInstruction(OpCodes.Brfalse,original),new CodeInstruction(OpCodes.Ldloc,result),new CodeInstruction(OpCodes.Ret)});
        return c;
    }

    // Preserve the exact 1024-tile queue slices. Three byte passes are
    // enough for a nonnegative map index up to 16M. Validate before
    // copying back so abnormal data can still use the original sort.
    internal static void Order(Tile2iAndIndex[] array,int first,int count,IComparer<Tile2iAndIndex> comparer)
    {
        if((mode&RecoveryOrder)==0 || count<80 || count>1024)
        { Array.Sort(array,first,count,comparer); return; }
        var tmp=storage??=new Workspace();
        var bins=tmp.Counts; var a=tmp.A; var b=tmp.B;
        Array.Clear(bins,0,bins.Length);
        for(int i=first;i<first+count;++i)
        {
            int raw=array[i].IndexRaw;
            if(unchecked((uint)raw)>0xffffff) { Array.Sort(array,first,count,comparer); return; }
            ++bins[raw&255];
            ++bins[256+((raw>>8)&255)];
            ++bins[512+(raw>>16)];
        }
        for(int offset=0;offset<768;offset+=256)
        {
            int n=0;
            for(int i=offset;i<offset+256;i++) { int size=bins[i]; bins[i]=n; n+=size; }
        }
        for(int i=first;i<first+count;i++) a[bins[array[i].IndexRaw&255]++]=array[i];
        for(int i=0;i<count;i++) b[bins[256+((a[i].IndexRaw>>8)&255)]++]=a[i];
        for(int i=0;i<count;i++) a[bins[512+(b[i].IndexRaw>>16)]++]=b[i];
        for(int i=1;i<count;i++)
            if(a[i-1].IndexRaw==a[i].IndexRaw && (a[i-1].X!=a[i].X || a[i-1].Y!=a[i].Y))
            { Array.Sort(array,first,count,comparer); return; }
        Array.Copy(a,0,array,first,count);
        ++sorts;
        entries+=count;
    }
    private static IEnumerable<CodeInstruction> QueueOrder(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        if(c.Count!=113 || c[45].operand is not MethodInfo m || m.Name!="Sort" ||
           m.DeclaringType!=typeof(Array) || (c[44].operand as FieldInfo)?.DeclaringType?.Name!="Tile2iAndIndexByRawIndexComparer")
            throw new NotSupportedException("Recovery queue");
        c[45]=CodeInstruction.Call(typeof(ServiceGrid),nameof(Order)).MoveLabelsFrom(c[45]);
        return c;
    }

    // 12 packed ten-bit tiles per row, including four overlap columns.
    // Split a crossing write at x=6. Preserve unrelated high bits even
    // if callers pass a value wider than an individual clearance field.
    private static bool Write(Row[] rows,int index,int shift,uint value,uint clear)
    {
        if((mode&PackedWrites)==0 || unchecked((uint)shift)>110) return false;
        var prior=rows[index];
        ulong high=prior.ValueHigh,low=prior.ValueLow;
        if(shift>=64) high=(high&~((ulong)clear<<(shift-64)))|((ulong)value<<(shift-64));
        else
        {
            low=(low&~((ulong)clear<<shift))|((ulong)value<<shift);
            if(shift>32) high=(high&~((ulong)clear>>(64-shift)))|((ulong)value>>(64-shift));
        }
        rows[index]=new Row(high,low);
        ++writes;
        return true;
    }
    private static IEnumerable<CodeInstruction> Rows(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=35 || c[23].operand is not FieldInfo mask || c[17].opcode!=OpCodes.Stloc_2 ||
           c[33].opcode!=OpCodes.Stelem) throw new NotSupportedException("Packed clearance");
        int clear=mask.Name switch { "RESET_PATHABILITY_MASK"=>3,"RESET_STEEPNESS_MASK"=>12,
            "RESET_CLEARANCE_MASK"=>1008,_=>throw new NotSupportedException(mask.Name)};
        var original=generator.DefineLabel();
        c[18].labels.Add(original);
        c.InsertRange(18,new[]{new CodeInstruction(OpCodes.Ldloc_0),new CodeInstruction(OpCodes.Ldloc_1),
            new CodeInstruction(OpCodes.Ldloc_2),new CodeInstruction(OpCodes.Ldarg_2),new CodeInstruction(OpCodes.Ldc_I4,clear),
            CodeInstruction.Call(typeof(ServiceGrid),nameof(Write)),new CodeInstruction(OpCodes.Brfalse,original),
            new CodeInstruction(OpCodes.Ret)});
        return c;
    }

    // A 12x12 clearance window consists of twelve packed rows, with
    // up to four overlap columns/rows. Work on six 10-bit tiles at
    // once. Adding 511 to each lane's low nine bits raises bit 9 iff
    // the lane was nonzero. No carry can reach the following lane.
    private const ulong Units=1UL|(1UL<<10)|(1UL<<20)|(1UL<<30)|(1UL<<40)|(1UL<<50);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Occupied(ulong fields)
    {
        const ulong low=Units*511,high=Units<<9;
        const ulong gather=1UL|(1UL<<9)|(1UL<<18)|(1UL<<27)|(1UL<<36)|(1UL<<45);
        ulong peaks=(fields|((fields&low)+low))&high;
        return (uint)((unchecked(peaks*gather)>>54)&63);
    }

    private static bool Bitmap(Row[] rows,int start,Row query,RelTile1i clearance,out PathabilityBitmap result)
    {
        result=default;
        if((mode&Footprints)==0 && !ClearanceSlab.Footprints) return false;
        int w=clearance.Value;
        if(w<1 || w>5 || query.ValueHigh!=0) return false;
        ulong mask=(query.ValueLow&1023)*Units;
        if(query.ValueLow!=(mask&((1UL<<(10*w))-1))) return false;
        ulong blocked=0;
        for(int y=7;y>=0;--y)
        {
            int index=start+y;
            var row=rows[index];
            ulong a=row.ValueLow,b=row.ValueHigh;
            for(int j=1;j<w;++j)
            {
                var extra=rows[index+j];
                a|=extra.ValueLow;
                b|=extra.ValueHigh;
            }
            uint occupied=Occupied(a&mask)|(Occupied(((a>>60)|(b<<4))&mask)<<6);
            if(w>=2) occupied|=occupied>>1;
            if(w>=4) occupied|=occupied>>2;
            if(w==3 || w==5) occupied|=occupied>>1;
            blocked=(blocked<<8)|(occupied&255);
        }
        result=new PathabilityBitmap(~blocked);
        ++bitmaps;
        return true;
    }

    private static IEnumerable<CodeInstruction> Footprint(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=83 || (c[21].operand as MethodInfo)?.Name!="ExtractClearanceFromMask" ||
           c[56].opcode!=OpCodes.Ldloc_S || (c[48].operand as MethodInfo)?.Name!="SetNotPathableAt")
            throw new NotSupportedException("Pathability footprint");
        var original=generator.DefineLabel();
        var result=generator.DeclareLocal(typeof(PathabilityBitmap));
        c[23].labels.Add(original);
        c.InsertRange(23,new[]{new CodeInstruction(OpCodes.Ldloc_1),new CodeInstruction(OpCodes.Ldloc_2),
            new CodeInstruction(OpCodes.Ldloc_3),c[56].Clone(),new CodeInstruction(OpCodes.Ldloca,result),
            CodeInstruction.Call(typeof(ServiceGrid),nameof(Bitmap)),new CodeInstruction(OpCodes.Brfalse,original),
            new CodeInstruction(OpCodes.Ldloc,result),new CodeInstruction(OpCodes.Ret)});
        return c;
    }

    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Grid).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))
            throw new NotSupportedException("Unknown grid");
        var recovery=typeof(Grid).Assembly.GetType("Mafi.Core.Terrain.Physics.TerrainDisruptionSimulator",true)!;
        var finder=typeof(Grid).Assembly.GetType("Mafi.Core.PathFinding.VehiclePathFinder",true)!;
        foreach(var item in new (Type type,string name,int bytes,string? rewrite)[]{
            (typeof(Grid),"markSteepnessBitAndTrack",66,null),(typeof(Grid),"markClearanceBitAndTrack",66,null),
            (typeof(Chunk),"MarkSteepnessDirtyBitOnly",79,null),(typeof(Chunk),"MarkHeightClearanceDirtyBitOnly",79,null),
            (typeof(TerrainManager),"IsOffLimitsOrInvalid",91,null),(typeof(Grid),"onHeightChangedBatch",235,nameof(BatchLoop)),
            (finder,"estPathCost",96,nameof(Estimate)),(recovery,"Update",300,nameof(QueueOrder)),
            (typeof(Chunk),"computePathabilityBitmap",203,nameof(Footprint)),
            (typeof(Chunk),"updateSteepnessInternal",97,nameof(Rows)),(typeof(Chunk),"updateHeightClearanceInternal",97,nameof(Rows)),
            (typeof(Chunk),"updatePathabilityInternal",97,nameof(Rows))})
        {
            var m=AccessTools.DeclaredMethod(item.type,item.name);
            if(m==null || m.GetMethodBody()?.GetILAsByteArray()?.Length!=item.bytes || Harmony.GetPatchInfo(m)?.Owners.Count>0)
                throw new NotSupportedException("Changed grid target "+item.name);
            if(item.rewrite!=null) h.Patch(m,transpiler:new HarmonyMethod(typeof(ServiceGrid),item.rewrite));
        }
    }
}
