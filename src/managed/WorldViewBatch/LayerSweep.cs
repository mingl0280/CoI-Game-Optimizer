using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Products;
using Mafi.Core.Terrain;
using Layer=Mafi.Core.Terrain.TerrainMaterialThicknessSlim;
using Tile=Mafi.Tile2iAndIndex;
using Receivers=Mafi.Option<Mafi.Event<Mafi.Core.Terrain.MaterialConversionResult>>;

namespace CoISimProfiler;

// b640. Install after TerrainBurst. Keep the existing queue, event and
// overflow paths as fallbacks. Independent work is the full transformation
// of a tile value, including insertion, removal, and two-sided merging.
internal static class LayerSweep
{
    private static readonly Type simulation=typeof(TerrainManager).Assembly.GetType(
        "Mafi.Core.Terrain.Physics.TerrainDisruptionSimulator",true)!;
    private delegate int Stock(object owner,Tile[] sorted,int first,int end,int start,ref int count,
        ulong[] inQueue,ushort[] flags,TileMaterialLayers[] layers,ulong[] changed,ulong[] pending,
        Lyst<Tile> deferred,ThicknessTilesF[] dry,ThicknessTilesF[] wet,TerrainMaterialSlimId[] targets,
        Receivers[] callbacks,ThicknessTilesF depth,ThicknessTilesF limit);
    private static Stock original=null!;
    private static Func<object,Layer,int,int> append=null!;
    private static readonly ParallelOptions workers=new ParallelOptions{MaxDegreeOfParallelism=4};
    [ThreadStatic] private static Row[]? scratch;
    private static int available,mode,pages,parallel,scanned,skipped,shifted,removed,merged,replaced,pushed,stock,barriers;
    internal static void BeginWindow()=>pages=parallel=scanned=skipped=shifted=removed=merged=replaced=pushed=stock=barriers=0;
    internal static void Select(int flags)
    {
        if((uint)flags>2) throw new ArgumentOutOfRangeException(nameof(flags));
        mode=available==1?flags:0;
        BeginWindow();
    }
    internal static void Reset(){ available=0; scratch=null; Select(0); }
    internal static string Report()=>FormattableString.Invariant(
        $"ly_cap={available} ly_mode={mode} ly_pages={pages} ly_parallel={parallel} ly_rows={scanned} ly_skip={skipped} ly_insert={shifted} ly_remove={removed} ly_move={merged} ly_replace={replaced} ly_push={pushed} ly_stock={stock} ly_stop={barriers}");

    private const int Barrier=-2,StockLayer=-1,Idle=0,Move=1,Insert=2,Remove=3,Replace=4,Push=5;
    private struct Row
    {
        internal int Kind;
        internal Layer Spill;
        internal TileMaterialLayers Next;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref Layer At(ref TileMaterialLayers l,int i)
    {
        if(i==0) return ref l.First;
        if(i==1) return ref l.Second;
        if(i==2) return ref l.Third;
        return ref l.Fourth;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Bump(ref Layer x,uint height)
    {
        if((x.RawData>>8)+height>0xffffff) return false;
        x=new Layer(x.RawData+(height<<8));
        return true;
    }
    private static void Collapse(ref TileMaterialLayers l,int k)
    {
        if(k==0) l.First=l.Second;
        if(k<=1) l.Second=l.Third;
        if(k<=2) l.Third=l.Fourth;
        l.Fourth=default;
        --l.Count;
    }
    private static int Convert(ref TileMaterialLayers l,int k,uint h,uint target,uint amount,int limit,out Layer spill)
    {
        spill=default;
        if(target==0 || h==0) return StockLayer;
        bool up=k>0 && (At(ref l,k-1).RawData&255)==target;
        bool down=k<3 && (At(ref l,k+1).RawData&255)==target;
        if(h>amount)
        {
            if(up || down && h<=limit)
            {
                if(!Bump(ref At(ref l,up?k-1:k+1),amount)) return StockLayer;
                ref Layer src=ref At(ref l,k);
                src=new Layer(src.RawData-(amount<<8));
                return Move;
            }
            ref Layer x=ref At(ref l,k);
            x=new Layer(x.RawData-(amount<<8));
            if(l.Count>=4) spill=l.Fourth;
            l.Fourth=l.Third;
            if(k<=1) l.Third=l.Second;
            if(k==0) l.Second=l.First;
            x=new Layer((amount<<8)|target);
            ++l.Count;
            return l.Count>4?Push:Insert;
        }
        // Collapse of a full 4-slot tile can pull a fifth layer out of
        // a shared free list. Never read or mutate that list on workers.
        if(l.Count>4) return StockLayer;
        if(!up && !down)
        {
            At(ref l,k)=new Layer((h<<8)|target);
            return Replace;
        }
        if(!Bump(ref At(ref l,up?k-1:k+1),h)) return StockLayer;
        Collapse(ref l,k);
        if(up && down)
        {
            if(!Bump(ref At(ref l,k-1),At(ref l,k).RawData>>8)) return StockLayer;
            Collapse(ref l,k);
        }
        return Remove;
    }

    private struct Source
    {
        internal Tile[] Tiles;
        internal ushort[] Flags;
        internal TileMaterialLayers[] Layers;
        internal ThicknessTilesF[] Dry,Wet;
        internal TerrainMaterialSlimId[] Targets;
        internal Receivers[] Callbacks;
        internal int Depth,Limit;

        internal int Calculate(int id,out TileMaterialLayers next,out Layer spill)
        {
            spill=default;
            if((uint)id>=(uint)Flags.Length || (uint)id>=(uint)Layers.Length) { next=default; return Barrier; }
            next=Layers[id];
            if(next.Count<=0) return Barrier;
            var rates=(Flags[id]&4)==0?Dry:Wet;
            int depth=Depth;
            for(int k=0;k<4 && k<next.Count && depth>0;k++)
            {
                uint raw=At(ref next,k).RawData;
                int material=(int)(raw&255);
                if((uint)material>=(uint)rates.Length) return Barrier;
                int amount=rates[material].Value.RawValue;
                if(amount>0)
                {
                    if((uint)material>=(uint)Callbacks.Length || Callbacks[material].HasValue ||
                       (uint)material>=(uint)Targets.Length) return Barrier;
                    return Convert(ref next,k,raw>>8,Targets[material].Value,(uint)amount,Limit,out spill);
                }
                depth-=(int)(raw>>8);
            }
            return Idle;
        }
    }

    private static Row[] Plan(Source q,int first,int n)
    {
        var rows=scratch??=new Row[1024];
        Parallel.For(0,4,workers,lane=>{
            int end=(lane+1)*n/4;
            for(int i=lane*n/4;i<end;i++)
                rows[i].Kind=q.Calculate(q.Tiles[first+i].IndexRaw,out rows[i].Next,out rows[i].Spill);
        });
        return rows;
    }
    private static int Run(object owner,Tile[] sorted,int first,int end,int start,ref int count,
        ulong[] inQueue,ushort[] flags,TileMaterialLayers[] layers,ulong[] changed,ulong[] pending,
        Lyst<Tile> deferred,ThicknessTilesF[] dry,ThicknessTilesF[] wet,TerrainMaterialSlimId[] targets,
        Receivers[] callbacks,ThicknessTilesF depth,ThicknessTilesF limit)
    {
        if(mode==0) return original(owner,sorted,first,end,start,ref count,inQueue,flags,layers,changed,pending,
            deferred,dry,wet,targets,callbacks,depth,limit);
        ++pages;
        var s=new Source{Tiles=sorted,Flags=flags,Layers=layers,Dry=dry,Wet=wet,Targets=targets,
            Callbacks=callbacks,Depth=depth.Value.RawValue,Limit=limit.Value.RawValue};
        Row[]? rows=null;
        if(mode==2 && first==start && end-first>=512 && end-first<=1024)
        {
            ++parallel;
            rows=Plan(s,first,end-first);
        }
        int previous=-1;
        for(int i=first;i<end;i++)
        {
            ++scanned;
            var tile=sorted[i];
            int id=tile.IndexRaw;
            // A duplicate observes all prior changes on that tile.
            if(id<=previous) rows=null;
            previous=id;
            int kind;
            TileMaterialLayers next;
            Layer spill;
            if(rows==null) kind=s.Calculate(id,out next,out spill);
            else { ref var row=ref rows[i-first]; kind=row.Kind; next=row.Next; spill=row.Spill; }
            if(kind<0)
            {
                if(kind==Barrier)
                {
                    // Original handles this item and any callback. A new
                    // invocation reloads all live buffers after an event.
                    ++barriers;
                    return i;
                }
                ++stock;
                int j=original(owner,sorted,i,i+1,start,ref count,inQueue,flags,layers,changed,pending,
                    deferred,dry,wet,targets,callbacks,depth,limit);
                if(j!=i+1) return j;
                continue;
            }
            int word=id>>6;
            ulong mask=1UL<<id;
            inQueue[word]&=~mask;
            --count;
            if(kind==Idle) { ++skipped; continue; }
            // The size and free-list order of the shared overflow table
            // are observable. Let the game allocate each link in order.
            if(kind==Push) { next.OverflowIndex=append(owner,spill,next.OverflowIndex); ++pushed; }
            layers[id]=next;
            changed[word]|=mask;
            if((pending[word]&mask)==0)
            {
                pending[word]|=mask;
                deferred.Add(tile);
            }
            switch(kind)
            {
                case Move: ++merged; break;
                case Insert: ++shifted; break;
                case Remove: ++removed; break;
                case Replace: ++replaced; break;
            }
        }
        return end;
    }
    private static IEnumerable<CodeInstruction> Substitute(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        var sites=c.Where(i=>i.operand is MethodInfo m && m.DeclaringType==typeof(TerrainBurst) && m.Name=="Sweep").ToArray();
        if(sites.Length==1) sites[0].operand=AccessTools.DeclaredMethod(typeof(LayerSweep),nameof(Run));
        else if(sites.Length>1 || available!=0) throw new NotSupportedException("Layer sweep");
        return c;
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(TerrainManager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        var update=AccessTools.DeclaredMethod(simulation,"Update");
        var info=Harmony.GetPatchInfo(update);
        if(info==null || !info.Transpilers.Any(p=>p.PatchMethod.DeclaringType==typeof(TerrainBurst)) ||
           info.Transpilers.Any(p=>p.PatchMethod.DeclaringType!=typeof(TerrainBurst) &&
               p.PatchMethod.DeclaringType!=typeof(ServiceSpan))) return;
        var data=AccessTools.Inner(typeof(TerrainManager),"TerrainData");
        foreach(var m in AccessTools.GetDeclaredMethods(data))
            if((m.Name.StartsWith("PushNew",StringComparison.Ordinal) ||
                m.Name.StartsWith("Remove",StringComparison.Ordinal)) && Harmony.GetPatchInfo(m)?.Owners.Count>0) return;
        var push=AccessTools.DeclaredMethod(data,"AddLayerToOverflow");
        if(push.GetMethodBody()?.GetILAsByteArray()?.Length!=84 || Harmony.GetPatchInfo(push)?.Owners.Count>0) return;
        var emit=new DynamicMethod("LayerSweep_Spill",typeof(int),new[]{typeof(object),typeof(Layer),typeof(int)},
            typeof(LayerSweep),true);
        var il=emit.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass,simulation);
        il.Emit(OpCodes.Ldfld,AccessTools.DeclaredField(simulation,"m_terrainManager"));
        il.Emit(OpCodes.Ldflda,AccessTools.DeclaredField(typeof(TerrainManager),"m_data"));
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call,push);
        il.Emit(OpCodes.Ret);
        append=(Func<object,Layer,int,int>)emit.CreateDelegate(typeof(Func<object,Layer,int,int>));
        original=(Stock)AccessTools.DeclaredMethod(typeof(TerrainBurst),"Sweep").CreateDelegate(typeof(Stock));
        h.Patch(update,transpiler:new HarmonyMethod(typeof(LayerSweep),nameof(Substitute)){priority=Priority.Last});
        available=1;
    }
}
