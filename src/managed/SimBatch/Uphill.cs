using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Physics;
using Mafi.Core.Utils;
using Tile=Mafi.Tile2iAndIndex;

namespace CoISimProfiler;

internal static partial class RockFlow
{
    // Separate from the FIFO statistics, including on queues shared with
    // the next step. A Set is never sorted and is cleared by the game.
    internal static unsafe class Uphill
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct Pool
        {
            internal TileMaterialLayerOverflow* Links;
            internal int* Stack;
            internal int Length,Space,Count,Capacity,Pops,Pushes;
            internal Tile* Hills;
            internal int Raised,Slots,Tail,Queued;
            internal fixed int Offsets[8];
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int Run(void* state,Pool* pool,Tile* input,int mainSize,int poolSize);
        internal static readonly AccessTools.StructFieldRef<LystStruct<TileMaterialLayerOverflow>,int> links=
            AccessTools.StructFieldRefAccess<LystStruct<TileMaterialLayerOverflow>,int>("<Count>k__BackingField");
        internal static readonly AccessTools.StructFieldRef<LystStruct<int>,int> free=
            AccessTools.StructFieldRefAccess<LystStruct<int>,int>("<Count>k__BackingField");
        internal static Run? execute;
        private static bool enabled;
        internal static int groups,items,calls,moves,commits,restored,added,propagated,stock,capacity;
        internal static void Begin()=>groups=items=calls=moves=commits=restored=added=propagated=stock=capacity=0;
        internal static void Reset(){enabled=false;execute=null;Begin();}
        internal static void Select(bool on)
        {
            Begin();
            enabled=on && execute!=null && Native.Enabled && (mode&1)!=0 &&
                AccessTools.Field(typeof(Native),"extended")?.GetValue(null) is true;
        }
        internal static string Report()=>
            $"uph_cap={(execute!=null?1:0)} uph_mode={(enabled?1:0)} uph_pass={groups} uph_tiles={items} uph_calls={calls} uph_native={commits} uph_clear={restored} uph_moves={moves} uph_queue={added} uph_raise={propagated} uph_stock={stock} uph_space={capacity}";
        private static bool Visit(object owner,Set<Tile> pending,int step)
        {
            // Level nine has different propagation rules. Small or malformed
            // work lists are not converted to an indexed pass.
            if(!enabled || thread!=Environment.CurrentManagedThreadId || (uint)step>=9 ||
               pending.Count<20 || pending.Count>8000 || !ReferenceEquals(active?.Owner,owner))return false;
            return active!.Higher(pending,step);
        }
        private static IEnumerable<CodeInstruction> Transpose(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
        {
            var code=instructions.ToList();
            int begin=code.FindIndex(c=>c.operand is MethodInfo m && m.Name=="Them")+1;
            int clear=code.FindIndex(begin,c=>c.operand is MethodInfo m && m.Name=="Clear")-2;
            if(begin<=0 || clear!=begin+25 || code[begin].opcode!=OpCodes.Ldarg_0 ||
               !(code[begin+1].operand is FieldInfo field) || field.Name!="m_uphillTilesToUpdateRead" ||
               !(code[begin+2].operand is MethodInfo name) || name.Name!="GetEnumerator" ||
               code[begin+15].opcode!=OpCodes.Ldloc_S || code[begin+15].LocalIndex()!=4 ||
               !(code[begin+16].operand is MethodInfo body) || body.MetadataToken!=0x060055c2 ||
               code[clear].opcode!=OpCodes.Ldarg_0 ||
               code[clear+1].operand as FieldInfo!=field || code[clear].blocks.Any() || code[begin].blocks.Any())
                throw new NotSupportedException("Unknown b640 uphill loop");
            var done=generator.DefineLabel();
            code[clear].labels.Add(done);
            code.InsertRange(begin,new[]{
                new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[begin]),
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldfld,field),
                code[begin+15].Clone(),
                CodeInstruction.Call(typeof(Uphill),nameof(Visit)),
                new CodeInstruction(OpCodes.Brtrue,done)
            });
            return code;
        }
        internal static void Install(Harmony harmony)
        {
            Reset();
            if(available!=3 || physics.Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
               typeof(Set<Tile>).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b") ||
               sizeof(Pool)!=96 || sizeof(Batch)!=168 || sizeof(TileMaterialLayerOverflow)!=8 ||
               AccessTools.GetDeclaredMethods(typeof(Set<Tile>))
                   .Where(m=>m.Name=="GetEnumerator" || m.Name=="get_Count" || m.Name=="Clear")
                   .Any(m=>Harmony.GetPatchInfo(m)?.Owners.Count>0))return;
            var method=physics.Module.ResolveMethod(0x060055bc)!;
            var info=Harmony.GetPatchInfo(method);
            if(info==null || info.Transpilers.Count!=1 || info.Transpilers[0].PatchMethod.DeclaringType!=typeof(RockFlow))return;
            Run candidate;
            try
            {
                candidate=WaveGrid.Bind<Run>("wave_rock_uphill");
                if(candidate(null,null,null,sizeof(Batch),sizeof(Pool))!=0x640b ||
                   candidate(null,null,null,sizeof(Batch),sizeof(Pool)-1)!=0)return;
            }
            catch(EntryPointNotFoundException){return;}
            harmony.Patch(method,transpiler:new HarmonyMethod(typeof(Uphill),nameof(Transpose)));
            execute=candidate;
        }
    }

    private sealed partial class Solver
    {
        private Tile[] high=Array.Empty<Tile>();
        internal unsafe bool Higher(Set<Tile> input,int level)
        {
            var a=store;
            if(a==null || a.Neighbors.Length!=8 || a.Properties.Length==0 || Rng is not XorRsr128PlusGenerator r ||
               r.GetType()!=typeof(XorRsr128PlusGenerator) || !Valid())return false;
            var next=uphillWrite(Owner);
            if(next==null || ReferenceEquals(next,input)) return false;
            ref var data=ref world(Terrain);
            int size=data.Flags.Length;
            var record=data.ChangedTiles;
            var before=bits(ref record);
            var queueFlags=bits(ref suppressed(Terrain));
            var pending=bits(ref deferred(Terrain));
            int words=(size+63)>>6;
            if(before==null || queueFlags==null || pending==null || before.Length<words ||
               queueFlags.Length<words || pending.Length<words || size<9 || data.Width>=size/2) return false;
            int n=input.Count,pos=0;
            if(high.Length<n)high=new Tile[Math.Min(8000,n*2)];
            foreach(var tile in input)high[pos++]=tile;
            if(pos!=n)return false;
            ++RockFlow.Uphill.groups;
            RockFlow.Uphill.items+=n;
            var output=changedTiles(Terrain);
            ref int length=ref count(Pending);
            ref int last=ref tail(Pending);
            ref ulong lo=ref left(r);
            ref ulong hi=ref right(r);
            fixed(ushort* flags=data.Flags)
            fixed(HeightTilesF* heights=data.Heights)
            fixed(TileMaterialLayers* maps=data.MaterialLayers)
            fixed(ulong* clear=queueFlags,edit=before,touched=pending)
            fixed(Material* lookup=a.Properties)
            fixed(byte* recipe=a.Equal)
            fixed(Tile* outgoing=a.Outgoing,work=high,wake=a.Wake)
            fixed(Notice* notice=a.Notices)
            {
                var batch=new Batch{Flags=flags,Heights=heights,Cells=maps,Changed=edit,Suppressed=clear,Deferred=touched,
                    Types=lookup,Equal=recipe,Send=outgoing,Messages=notice,Width=data.Width,Size=size,
                    Queued=Queued,Ignore=Ignore,Count=a.Properties.Length,Emit=a.Listener.RegisteredEventsCount>0?1:0};
                pos=0;
                while(pos<n)
                {
                    // The stock suffix may reallocate any of these three arrays.
                    var ring=content(Pending);
                    ref var links=ref data.MaterialLayersOverflow;
                    ref var free=ref data.MaterialLayersOverflowFreeIndices;
                    var linkArray=links.GetBackingArray();
                    var freeArray=free.GetBackingArray();
                    ref int allocated=ref RockFlow.Uphill.links(ref links);
                    ref int space=ref RockFlow.Uphill.free(ref free);
                    fixed(Tile* delta=ring)
                    fixed(TileMaterialLayerOverflow* list=linkArray)
                    fixed(int* stack=freeArray)
                    {
                        var pool=new RockFlow.Uphill.Pool{Links=list,Stack=stack,Length=allocated,Space=linkArray?.Length??0,
                            Count=space,Capacity=freeArray?.Length??0,Hills=wake,Tail=last,Slots=ring.Length-length};
                        for(int j=0;j<8;++j)pool.Offsets[j]=a.Neighbors[j];
                        batch.A=lo; batch.B=hi;
                        batch.Length=n-pos; batch.Queue=delta; batch.Capacity=ring.Length;
                        ++RockFlow.Uphill.calls;
                            RockFlow.Uphill.execute!(&batch,&pool,work+pos,sizeof(Batch),sizeof(RockFlow.Uphill.Pool));
                        allocated=pool.Length; space=pool.Count;
                        last=pool.Tail;length+=pool.Queued;
                        for(int j=0;j<pool.Raised;++j)next.Add(wake[j]);
                        RockFlow.Uphill.propagated+=pool.Raised;
                        RockFlow.Uphill.added+=pool.Queued;
                    }
                    lo=batch.A; hi=batch.B;
                    for(int j=0;j<batch.Pushed;++j)output.Add(outgoing[j]);
                    for(int j=0;j<batch.Notices;++j)a.Events.Add(new TerrainCollapse(notice[j].Position,notice[j].Kind));
                    RockFlow.Uphill.commits+=batch.Done;
                    RockFlow.Uphill.restored+=batch.Skips;
                    RockFlow.Uphill.moves+=batch.Moved;
                    pos+=batch.Done;
                    if(pos==n)break;
                    if(batch.Reason==8)++RockFlow.Uphill.capacity;
                    int stop=Math.Min(n,pos+(batch.Done==0?4:1));
                    // The original inner method receives an already cleared bit,
                    // whether or not this Set item was in the primary queue.
                    while(pos<stop)
                    {
                        var tile=work[pos++];
                        data.Flags[tile.IndexRaw]&=(ushort)~Queued;
                        Original(tile,level);
                        ++RockFlow.Uphill.stock;
                    }
                }
            }
            return true;
        }
    }
}
