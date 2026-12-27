using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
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

// b640 following LayerSweep. The game sorts by raw tile index. Partition
// strictly increasing pages on *word* boundaries, separating the three
// bitmap writes and tile writes from the ordered queue and overflow free
// list. A page with callbacks, out-of-range values, or aliases does not
// commit any speculative work: the whole page takes the previous path.
internal static partial class LayerScatter
{
    private static readonly Type simulation=typeof(TerrainManager).Assembly.GetType(
        "Mafi.Core.Terrain.Physics.TerrainDisruptionSimulator",true)!;
    private delegate int Stock(object owner,Tile[] sorted,int first,int end,int start,ref int count,
        ulong[] inQueue,ushort[] flags,TileMaterialLayers[] layers,ulong[] changed,ulong[] pending,
        Lyst<Tile> deferred,ThicknessTilesF[] dry,ThicknessTilesF[] wet,TerrainMaterialSlimId[] targets,
        Receivers[] callbacks,ThicknessTilesF depth,ThicknessTilesF limit);
    private delegate int Transform(ref TileMaterialLayers data,int k,uint h,uint target,uint amount,int limit,out Layer spill);
    private static Stock previous=null!;
    private static Transform convert=null!;
    private static Func<object,Layer,int,int> append=null!;
    private static readonly ParallelOptions workers=new ParallelOptions{MaxDegreeOfParallelism=4};
    [ThreadStatic] private static Row[]? scratch;
    private static int available,mode,pages,commits,rows,alias,stop,queue,spill,stock,words;
    private static long classify,ordered,apply;
    internal static void BeginWindow()
    {
        LayerCycle.BeginWindow();
        pages=commits=rows=alias=stop=queue=spill=stock=words=0;
        classify=ordered=apply=0;
    }
    internal static void Select(int flags)
    {
        if((uint)flags>2) throw new ArgumentOutOfRangeException(nameof(flags));
        mode=available==1?flags:0;
        BeginWindow();
    }
    internal static void Reset()
    {
        LayerCycle.Reset();
        available=0; scratch=null; Select(0);
    }
    private static double Ms(long ticks)=>ticks*1000.0/Stopwatch.Frequency;
    internal static string Report()=>
        LayerCycle.Report()+" "+
        FormattableString.Invariant(
        $"lx_cap={available} lx_mode={mode} lx_pages={pages} lx_commit={commits} lx_rows={rows} lx_alias={alias} lx_stop={stop} lx_queue={queue} lx_push={spill} lx_stock={stock} lx_words={words} lx_read_ms={Ms(classify):F4} lx_order_ms={Ms(ordered):F4} lx_write_ms={Ms(apply):F4}");

    private const int Barrier=-2,StockLayer=-1,Idle=0,Push=5;
    private struct Row
    {
        internal int Kind;
        internal bool Enqueue;
        internal Layer Spill;
        internal TileMaterialLayers Next;
    }
    private sealed class Page
    {
        internal Tile[] Tiles=null!;
        internal ushort[] Flags=null!;
        internal TileMaterialLayers[] Layers=null!;
        internal ulong[] Pending=null!,Changed=null!,InQueue=null!;
        internal ThicknessTilesF[] Dry=null!,Wet=null!;
        internal TerrainMaterialSlimId[] Targets=null!;
        internal Receivers[] Calls=null!;
        internal int Depth,Limit,First,N;
        internal readonly int[] Cut=new int[5],Touches=new int[4];
        internal Row[] Plan=null!;
        internal bool Split()
        {
            int max=Tiles[First+N-1].IndexRaw;
            if((uint)max>=(uint)Math.Min(Flags.Length,Layers.Length) ||
                max>>6>=Math.Min(Math.Min(Pending.Length,Changed.Length),InQueue.Length) ||
                ReferenceEquals(Changed,Pending) || ReferenceEquals(InQueue,Changed) ||
                ReferenceEquals(InQueue,Pending)) return false;
            int last=-1,lane=1;
            for(int i=0;i<N;++i)
            {
                int raw=Tiles[First+i].IndexRaw;
                if(raw<=last) return false;
                if(lane<4 && i>=lane*N/4 && (last>>6)!=(raw>>6)) Cut[lane++]=i;
                last=raw;
            }
            Cut[4]=N;
            return lane==4;
        }
        private int Read(int id,out TileMaterialLayers next,out Layer tail)
        {
            next=Layers[id]; tail=default;
            if(next.Count<=0) return Barrier;
            var rates=(Flags[id]&4)==0?Dry:Wet;
            int depth=Depth;
            for(int k=0;k<4 && k<next.Count && depth>0;k++)
            {
                uint raw=(k==0?next.First:k==1?next.Second:k==2?next.Third:next.Fourth).RawData;
                int material=(int)(raw&255);
                if((uint)material>=(uint)rates.Length) return Barrier;
                int amount=rates[material].Value.RawValue;
                if(amount>0)
                {
                    if((uint)material>=(uint)Calls.Length || Calls[material].HasValue ||
                       (uint)material>=(uint)Targets.Length || Targets[material].Value==0 || raw>>8==0)
                        return Barrier;
                    int kind=convert(ref next,k,raw>>8,Targets[material].Value,(uint)amount,Limit,out tail);
                    // Reserve the original path for legitimate fifth-layer
                    // removal. Malformed inputs can log or call user code.
                    if(kind==StockLayer && !(Layers[id].Count>4 && raw>>8<=(uint)amount)) return Barrier;
                    return kind;
                }
                depth-=(int)(raw>>8);
            }
            return Idle;
        }
        internal void Prepare(int lane)
        {
            if(LayerNative.TryPlan(lane,Tiles,First,Cut,Plan,Layers,Pending,Flags,Dry,Wet,Targets,Calls,Depth,Limit)) return;
            for(int i=Cut[lane];i<Cut[lane+1];i++)
            {
                int raw=Tiles[First+i].IndexRaw;
                ref var r=ref Plan[i];
                r.Kind=Read(raw,out r.Next,out r.Spill);
                r.Enqueue=r.Kind>Idle && (Pending[raw>>6]&(1UL<<raw))==0;
            }
        }
        internal void Commit(int lane)
        {
            if(LayerNative.TryApply(lane,Tiles,First,Cut,Plan,Layers,Pending,InQueue,Changed,Touches)) return;
            int top=Cut[lane+1],n=0;
            for(int i=Cut[lane];i<top;)
            {
                int word=Tiles[First+i].IndexRaw>>6;
                ulong clear=0,set=0;
                do
                {
                    ref var r=ref Plan[i];
                    int raw=Tiles[First+i].IndexRaw;
                    if(r.Kind>=Idle)
                    {
                        ulong mask=1UL<<raw;
                        clear|=mask;
                        if(r.Kind>Idle)
                        {
                            Layers[raw]=r.Next;
                            set|=mask;
                        }
                    }
                    ++i;
                }
                while(i<top && Tiles[First+i].IndexRaw>>6==word);
                if(clear!=0) InQueue[word]&=~clear;
                if(set!=0)
                {
                    Changed[word]|=set;
                    Pending[word]|=set;
                }
                ++n;
            }
            Touches[lane]=n;
        }
    }

    private static int Run(object owner,Tile[] sorted,int first,int end,int start,ref int count,
        ulong[] inQueue,ushort[] flags,TileMaterialLayers[] layers,ulong[] changed,ulong[] pending,
        Lyst<Tile> deferred,ThicknessTilesF[] dry,ThicknessTilesF[] wet,TerrainMaterialSlimId[] targets,
        Receivers[] callbacks,ThicknessTilesF depth,ThicknessTilesF limit)
    {
        int n=end-first;
        if(mode!=0 && first==start && n>=512 && n<=1024)
        {
            ++pages;
            long t=Stopwatch.GetTimestamp();
            var q=new Page{Tiles=sorted,First=first,N=n,Flags=flags,Layers=layers,Dry=dry,Wet=wet,Targets=targets,
                Calls=callbacks,Depth=depth.Value.RawValue,Limit=limit.Value.RawValue,
                Plan=scratch??=new Row[1024],Pending=pending,Changed=changed,InQueue=inQueue};
            if(!q.Split() || ReferenceEquals(sorted,deferred.GetBackingArray()))
            {
                ++alias;
                goto Fallback;
            }
            var plan=q.Plan;
            bool direct=LayerCycle.Read(sorted,first,n,plan,layers,pending,flags,dry,wet,targets,callbacks,q.Depth,q.Limit);
            if(!direct)
            ServiceLanes.Invoke(ServiceLanes.Layers,workers,q.Prepare,true);
            for(int i=0;i<n;i++)
                if(plan[i].Kind==Barrier)
                {
                    ++stop;
                    classify+=Stopwatch.GetTimestamp()-t;
                    goto Fallback;
                }
            long mid=Stopwatch.GetTimestamp();
            classify+=mid-t;
            // Only these operations share state across distinct tile IDs:
            // preserve the original insertion and free-list order. Stock
            // rows do not emit callbacks on a validated page, and each
            // updates only the pending bit corresponding to its own ID.
            for(int i=0;i<n;i++)
            {
                ref var row=ref plan[i];
                if(row.Kind==StockLayer)
                {
                    int j=previous(owner,sorted,first+i,first+i+1,start,ref count,inQueue,flags,layers,changed,
                        pending,deferred,dry,wet,targets,callbacks,depth,limit);
                    if(j!=first+i+1) throw new InvalidOperationException("Changed material policy");
                    ++stock;
                    continue;
                }
                --count;
                if(row.Kind==Push)
                {
                    row.Next.OverflowIndex=append(owner,row.Spill,row.Next.OverflowIndex);
                    ++spill;
                }
                if(row.Enqueue)
                {
                    deferred.Add(sorted[first+i]);
                    ++queue;
                }
            }
            t=Stopwatch.GetTimestamp();
            ordered+=t-mid;
            if(!direct || !LayerCycle.Write(sorted,first,n,plan,layers,pending,inQueue,changed,q.Touches))
            {
            if(mode==2) ServiceLanes.Invoke(ServiceLanes.Layers,workers,q.Commit);
            else for(int j=0;j<4;j++) q.Commit(j);
            }
            apply+=Stopwatch.GetTimestamp()-t;
            ++commits;
            rows+=n;
            words+=q.Touches[0]+q.Touches[1]+q.Touches[2]+q.Touches[3];
            return end;
        }
        Fallback:
        return previous(owner,sorted,first,end,start,ref count,inQueue,flags,layers,changed,pending,deferred,
            dry,wet,targets,callbacks,depth,limit);
    }
    private static IEnumerable<CodeInstruction> Substitute(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        var sites=c.Where(i=>i.operand is MethodInfo m && m.DeclaringType==typeof(LayerSweep) && m.Name=="Run").ToArray();
        if(sites.Length==1) sites[0].operand=AccessTools.DeclaredMethod(typeof(LayerScatter),nameof(Run));
        else if(sites.Length>1 || available!=0) throw new NotSupportedException("Layer scatter");
        return c;
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(TerrainManager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        var update=AccessTools.DeclaredMethod(simulation,"Update");
        var info=Harmony.GetPatchInfo(update);
        if(info==null || !info.Transpilers.Any(p=>p.PatchMethod.DeclaringType==typeof(LayerSweep)) ||
           info.Transpilers.Any(p=>p.PatchMethod.DeclaringType!=typeof(TerrainBurst) &&
               p.PatchMethod.DeclaringType!=typeof(LayerSweep) && p.PatchMethod.DeclaringType!=typeof(ServiceSpan))) return;
        foreach(var t in new[]{typeof(TerrainManager),simulation})
            foreach(var m in AccessTools.GetDeclaredMethods(t))
                if((m.Name.StartsWith("convertMaterialIn",StringComparison.OrdinalIgnoreCase) ||
                    m.Name=="recoverTile" || m.Name=="addDeferredMaterialChange") &&
                    Harmony.GetPatchInfo(m) is Patches p && p.Owners.Count>0 &&
                    (m.Name!="recoverTile" || p.Prefixes.Count+p.Postfixes.Count+p.Finalizers.Count!=0 ||
                     p.Transpilers.Any(x=>x.PatchMethod.DeclaringType!=typeof(MaterialWave)))) return;
        append=(Func<object,Layer,int,int>)AccessTools.DeclaredField(typeof(LayerSweep),"append").GetValue(null)!;
        if(append==null) return;
        convert=(Transform)AccessTools.DeclaredMethod(typeof(LayerSweep),"Convert").CreateDelegate(typeof(Transform));
        previous=(Stock)AccessTools.DeclaredMethod(typeof(LayerSweep),"Run").CreateDelegate(typeof(Stock));
        h.Patch(update,transpiler:new HarmonyMethod(typeof(LayerScatter),nameof(Substitute)){priority=Priority.Last});
        available=1;
    }
}
