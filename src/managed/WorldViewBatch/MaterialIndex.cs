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
using Mafi.Core.Terrain.Designation;
using Areas=Mafi.Core.Terrain.Designation.TerrainDesignationsManager;
using Tile=Mafi.Tile2iAndIndex;
using Tiles=Mafi.Collections.ReadonlyCollections.ReadOnlyArraySlice<Mafi.Tile2iAndIndex>;
using Entries=Mafi.Collections.Dict<Mafi.Tile2i,Mafi.Core.Terrain.Designation.TerrainDesignation>;
using Test=System.Func<Mafi.Core.Terrain.Designation.ITerrainDesignationsManager,Mafi.Tile2iAndIndex,Mafi.HeightTilesF,bool,bool>;

namespace CoISimProfiler;

// Merge a read-only designation prefilter into the game's bitmap clear.
// Both InvokeTraced calls, their complete slices, receiver order, recursive
// event queue and try/finally are left intact. No rendering call is patched.
internal static class MaterialIndex
{
    private static readonly AccessTools.StructFieldRef<BitMap,ulong[]> words=
        AccessTools.StructFieldRefAccess<BitMap,ulong[]>("m_data");
    private static readonly AccessTools.FieldRef<Areas,BitMap> presence=
        AccessTools.FieldRefAccess<Areas,BitMap>("m_nonTerraformingDesignationsBitmap");
    private static readonly AccessTools.FieldRef<Areas,int> stride=
        AccessTools.FieldRefAccess<Areas,int>("m_designationBitmapWidth");
    private static readonly AccessTools.FieldRef<Areas,Entries> table=
        AccessTools.FieldRefAccess<Areas,Entries>("m_designations");
    private static readonly AccessTools.FieldRef<Entries,int> version=
        AccessTools.FieldRefAccess<Entries,int>("m_version");
    private static readonly AccessTools.FieldRef<Areas,TerrainManager> terrain=
        AccessTools.FieldRefAccess<Areas,TerrainManager>("<TerrainManager>k__BackingField");
    private static readonly int[] positions=new int[8192];
    private static Action<Areas,Tile,bool> changed=null!;
    private static MethodInfo forest=null!;
    private static Test? predicate;
    private static Areas? source;
    private static Entries? entries;
    private static Tile[]? buffer;
    private static ulong[]? original;
    private static int generation,width,size,count,hits,epoch;
    private static int available,flags,thread,batches,clears,visits,planned,skipped,used,expired,forests,masks;
    internal static void BeginWindow()
    {
        thread=Environment.CurrentManagedThreadId;
        batches=clears=visits=planned=skipped=used=expired=forests=masks=0;
    }
    internal static void Select(int requested)
    {
        if((uint)requested>7) throw new ArgumentOutOfRangeException(nameof(requested));
        flags=requested&available;
        buffer=null;
        BeginWindow();
    }
    internal static void Reset()
    {
        available=0;
        predicate=null;
        source=null;
        entries=null;
        original=null;
        Select(0);
    }
    internal static string Report()=>FormattableString.Invariant(
        $"mi_cap={available} mi_mode={flags} mi_batches={batches} mi_tiles={visits} mi_clears={clears} mi_plan={planned} mi_skip={skipped} mi_used={used} mi_expired={expired} mi_forest={forests} mi_masks={masks}");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Set(ulong[] bits,int n,int i)=>
        (uint)i<(uint)n && (bits[i>>6]&(1UL<<i))!=0;

    private static void Clear(Lyst<Tile> input,ref BitMap map,bool material,TerrainManager owner)
    {
        int n=input.Count,last=-1,actual=0;
        var array=input.GetBackingArray();
        var clear=words(ref map);
        bool prepare=material && (flags&2)!=0 && n>=8 && n<=positions.Length &&
            source!=null && ReferenceEquals(terrain(source),owner);
        if(material) buffer=null;
        if(prepare)
        {
            ref var lookup=ref presence(source!);
            entries=table(source!);
            original=words(ref lookup);
            width=stride(source!);
            size=lookup.Size;
            prepare=entries!=null && original!=null && width>0 && size>0 && ((size-1)>>6)<original.Length &&
                !ReferenceEquals(original,clear);
            if(prepare)
            {
                generation=version(entries!);
                buffer=array;
                count=n;
                hits=0;
                planned+=n;
            }
        }
        var bits=original!;
        int columns=width,limit=size,accepted=0;
        for(int k=0;k<n;k++)
        {
            var tile=array[k];
            int word=tile.IndexRaw>>6;
            if((uint)word>=(uint)clear.Length)
            {
                map.ClearBitsAround(tile.IndexRaw);
                buffer=null;
                prepare=false;
            }
            else if(word!=last)
            {
                clear[word]=0;
                last=word;
                ++actual;
            }
            if(!prepare) continue;
            int i=(tile.X>>2)+(tile.Y>>2)*columns;
            if(Set(bits,limit,i) || (tile.X&3)==0 && (Set(bits,limit,i-1) ||
               (tile.Y&3)==0 && Set(bits,limit,i-columns-1)) ||
               (tile.Y&3)==0 && Set(bits,limit,i-columns)) positions[accepted++]=k;
        }
        if(prepare) hits=accepted;
        visits+=n;
        clears+=actual;
    }
    private static bool Sweep(TerrainManager owner,Lyst<Tile> heights,Lyst<Tile> materials,
        ref BitMap heightMap,ref BitMap materialMap)
    {
        if(flags==0 || thread!=Environment.CurrentManagedThreadId || (flags&3)==0) return false;
        ++batches;
        ++epoch;
        if(heights.Count!=0) Clear(heights,ref heightMap,false,owner);
        Clear(materials,ref materialMap,true,owner);
        return true;
    }

    private static bool Valid(Areas a)
    {
        ref var lookup=ref presence(a);
        return ReferenceEquals(entries,table(a)) && version(entries!)==generation &&
            ReferenceEquals(words(ref lookup),original) && size==lookup.Size && stride(a)==width;
    }
    private static bool Dispatch(Areas a,Tile[] data,int start,int n)
    {
        if(thread!=Environment.CurrentManagedThreadId || (flags&2)==0) return false;
        var ready=buffer;
        buffer=null;
        if(!ReferenceEquals(a,source))
        {
            source=a;
            return false;
        }
        if(ready==null || !ReferenceEquals(data,ready) || n!=count || start!=0) return false;
        if(!Valid(a)) { ++expired; return false; }
        int done=0,limit=hits,stamp=epoch;
        int first=0;
        for(int i=first;i<limit;i++)
        {
            int next=positions[i];
            skipped+=next-done;
                changed(a,data[next],true);
            ++used;
            done=next+1;
            // A fulfilled designation can run arbitrary subscriber code.
            // The game's original method sees all still-pending positions
            // if the index changed during any such call.
            if(epoch!=stamp || !ReferenceEquals(a,source) || !Valid(a))
            {
                ++expired;
                for(int j=done;j<n;j++) changed(a,data[j],true);
                return true;
            }
        }
        skipped+=n-done;
        return true;
    }

    private static HeightTilesF Target(TerrainDesignation designation,Tile2i tile)
    {
        // The b640 tree-planting predicate never loads its target-height
        // argument. Keep the original predicate and manager calls, including
        // farmability, occupancy, ocean state and all completion events.
        if((flags&4)!=0 && thread==Environment.CurrentManagedThreadId &&
           designation.Prototype is TerrainDesignationProto p &&
           !p.IsFulfilledMiningFn.HasValue && !p.IsFulfilledDumpingFn.HasValue)
        {
            var fn=p.IsFulfilledFn.ValueOrNull;
            if(fn!=null && (ReferenceEquals(fn,predicate) ||
               fn.Method==forest && fn.GetInvocationList().Length==1))
            {
                predicate=fn;
                var origin=designation.OriginTileCoord;
                if((uint)(tile.X-origin.X)<=4 && (uint)(tile.Y-origin.Y)<=4)
                {
                    ++forests;
                    return default;
                }
            }
        }
        return designation.GetTargetHeightAt(tile);
    }
    private static void Combine(RelTile2i offset,bool mined,bool dumped,bool complete,
        ref uint mine,ref uint dump,ref uint all)
    {
        uint mask=1u<<(offset.X+5*offset.Y);
        mine=mined?mine|mask:mine&~mask;
        dump=dumped?dump|mask:dump&~mask;
        all=complete?all|mask:all&~mask;
        ++masks;
    }
    private static IEnumerable<CodeInstruction> Hooks(IEnumerable<CodeInstruction> instructions,
        ILGenerator generator,MethodBase __originalMethod)
    {
        var c=instructions.ToList();
        var t=__originalMethod.DeclaringType;
        void Add(int first,int last,List<CodeInstruction> code)
        {
            var fallback=generator.DefineLabel();
            var end=generator.DefineLabel();
            code[0].MoveLabelsFrom(c[first]).MoveBlocksFrom(c[first]);
            c[first].labels.Add(fallback);
            if(last>=0)
            {
                code.Add(new CodeInstruction(OpCodes.Brtrue,end));
                c[last].labels.Add(end);
            }
            else
            {
                code.Add(new CodeInstruction(OpCodes.Brfalse,fallback));
                code.Add(new CodeInstruction(OpCodes.Ret));
            }
            c.InsertRange(first,code);
        }
        if(t==typeof(TerrainManager))
        {
            if(c.Count<90 || (c[43].operand as MethodInfo)?.Name!="ClearBitsAround" ||
               (c[58].operand as MethodInfo)?.Name!="ClearBitsAround" ||
               c[32].opcode!=OpCodes.Ldloc_0 || c[62].opcode!=OpCodes.Ldloc_0 ||
               c[32].blocks.Any(b=>b.blockType!=ExceptionBlockType.BeginExceptionBlock) || c[62].blocks.Count!=0)
                throw new NotSupportedException("Material clear");
            Add(32,62,new List<CodeInstruction>{
                new CodeInstruction(OpCodes.Ldarg_0),c[32].Clone(),c[47].Clone(),c[39].Clone(),c[40].Clone(),
                c[54].Clone(),c[55].Clone(),CodeInstruction.Call(typeof(MaterialIndex),nameof(Sweep))});
        }
        else if(t==typeof(Areas))
        {
            var add=new List<CodeInstruction>{new CodeInstruction(OpCodes.Ldarg_0)};
            foreach(string field in new[]{"m_array","m_startIndex","m_count"})
            {
                add.Add(new CodeInstruction(OpCodes.Ldarga_S,(byte)1));
                add.Add(CodeInstruction.LoadField(typeof(Tiles),field));
            }
            add.Add(CodeInstruction.Call(typeof(MaterialIndex),nameof(Dispatch)));
            Add(0,-1,add);
        }
        else if(__originalMethod.Name=="TileChanged")
        {
            if(c.Count!=8 || (c[5].operand as MethodInfo)?.Name!="GetTargetHeightAt")
                throw new NotSupportedException("Area target");
            c[5]=CodeInstruction.Call(typeof(MaterialIndex),nameof(Target)).MoveLabelsFrom(c[5]);
        }
        else
        {
            if(c.Count!=107 || (c[87].operand as MethodInfo)?.Name!="setMiningFulfilledAt" ||
               (c[91].operand as MethodInfo)?.Name!="setDumpingFulfilledAt" ||
               (c[95].operand as MethodInfo)?.Name!="setFulfilledAt")
                throw new NotSupportedException("Area masks");
            var original=generator.DefineLabel();
            var end=generator.DefineLabel();
            var gate=CodeInstruction.LoadField(typeof(MaterialIndex),nameof(flags)).MoveLabelsFrom(c[84]);
            c[84].labels.Add(original);
            c[96].labels.Add(end);
            var add=new List<CodeInstruction>{gate,new CodeInstruction(OpCodes.Ldc_I4_4),
                new CodeInstruction(OpCodes.And),new CodeInstruction(OpCodes.Brfalse,original),
                c[85].Clone(),c[86].Clone(),c[90].Clone(),c[94].Clone()};
            foreach(string f in new[]{"m_tilesFulfilledMiningBitmap","m_tilesFulfilledDumpingBitmap","m_tilesFulfilledBitmap"})
            {
                add.Add(new CodeInstruction(OpCodes.Ldarg_0));
                add.Add(CodeInstruction.LoadField(typeof(TerrainDesignation),f,true));
            }
            add.Add(CodeInstruction.Call(typeof(MaterialIndex),nameof(Combine)));
            add.Add(new CodeInstruction(OpCodes.Br,end));
            c.InsertRange(84,add);
        }
        return c;
    }

    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(TerrainManager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        bool Clean(MethodInfo? method)=>method!=null && !(Harmony.GetPatchInfo(method)?.Owners.Count>0);
        void Patch(MethodInfo method)=>h.Patch(method,transpiler:new HarmonyMethod(typeof(MaterialIndex),
            nameof(Hooks)){priority=Priority.Last});
        var flush=AccessTools.DeclaredMethod(typeof(TerrainManager),"FlushDeferredEvents");
        bool free=!(Harmony.GetPatchInfo(flush)?.Transpilers.Any(x=>x.PatchMethod.DeclaringType?.FullName!=
            "CoISimProfiler.SimulationProbe")??false);
        if(free && Clean(AccessTools.DeclaredMethod(typeof(BitMap),"ClearBitsAround")) &&
           flush.GetMethodBody()?.GetILAsByteArray()?.Length==293)
        {
            Patch(flush);
            available|=1;
            var area=AccessTools.DeclaredMethod(typeof(Areas),"onMaterialChangedBatch");
            var p=Harmony.GetPatchInfo(area);
            if(p!=null && p.Transpilers.Any(x=>x.PatchMethod.DeclaringType==typeof(EndCompact)) &&
               p.Transpilers.All(x=>x.PatchMethod.DeclaringType==typeof(EndCompact) ||
                    x.PatchMethod.DeclaringType==typeof(MaterialWave)) &&
               p.Prefixes.Concat(p.Postfixes).All(x=>x.PatchMethod.DeclaringType==typeof(MaterialWave)) &&
               AccessTools.GetDeclaredMethods(typeof(Entries)).All(Clean) &&
               new[]{"onTileChanged","tileChangedInternal","designationOriginToIndex"}.All(k=>
                    Clean(AccessTools.DeclaredMethod(typeof(Areas),k))))
            {
                changed=(Action<Areas,Tile,bool>)AccessTools.DeclaredMethod(typeof(Areas),"tileChangedInternal")
                    .CreateDelegate(typeof(Action<Areas,Tile,bool>));
                Patch(area);
                available|=2;
            }
        }
        var t=typeof(TerrainDesignation);
        var data=t.Assembly.GetType("Mafi.Core.Data.TerrainDesignationsData",true)!;
        forest=AccessTools.DeclaredMethod(AccessTools.Inner(data,"<>c"),"<RegisterData>b__0_0");
        var relative=AccessTools.DeclaredMethod(t,"GetTargetHeightAt",new[]{typeof(RelTile2i)});
        var q=Harmony.GetPatchInfo(relative);
        if(Clean(forest) && (q==null || q.Prefixes.Count+q.Postfixes.Count+q.Finalizers.Count==0 &&
            q.Transpilers.All(x=>x.PatchMethod.DeclaringType==typeof(MaterialScatter))) &&
           AccessTools.GetDeclaredMethods(t).Where(m=>new[]{"ContainsPosition","get_OriginTileCoord","getMask",
            "get_Data","updateBitmaps","TileChanged","setMiningFulfilledAt","setDumpingFulfilledAt",
            "setFulfilledAt"}.Contains(m.Name)).All(Clean) &&
           Clean(AccessTools.DeclaredMethod(t,"GetTargetHeightAt",new[]{typeof(Tile2i)})))
        {
            Patch(AccessTools.DeclaredMethod(t,"updateBitmaps"));
            Patch(AccessTools.DeclaredMethod(t,"TileChanged"));
            available|=4;
        }
    }
}
