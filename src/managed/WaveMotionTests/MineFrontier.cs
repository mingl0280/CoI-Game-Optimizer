using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Buildings.Mine;
using Mafi.Core.Terrain.Designation;
using Members=Mafi.Collections.Set<Mafi.Core.Terrain.Designation.TerrainDesignation>;
using Unreachable=Mafi.Collections.IReadOnlySet<Mafi.Core.Terrain.Designation.IDesignation>;

namespace CoISimProfiler;

// The b640 runtime writes the mining bitmap from updateBitmaps only.
// A fully mined designation cannot pass either the pending check or
// IsReadyToBeMined. Track transitions into and out of that state while
// keeping the exact original order for all remaining candidates.
internal static class MineFrontier
{
    private sealed class Identity : IEqualityComparer<TerrainDesignation>
    {
        public bool Equals(TerrainDesignation? x,TerrainDesignation? y)=>ReferenceEquals(x,y);
        public int GetHashCode(TerrainDesignation x)=>RuntimeHelpers.GetHashCode(x);
    }
    private sealed class State
    {
        internal readonly int Version;
        internal readonly TerrainDesignation[] All;
        internal readonly Dictionary<TerrainDesignation,int> Ordinals=new Dictionary<TerrainDesignation,int>(new Identity());
        internal readonly List<int> Candidates=new List<int>();
        internal readonly bool[] Relevant;
        internal int Waiting;
        internal TerrainDesignationProto? Mining,Level;
        internal State(Members set,int stamp)
        {
            Version=stamp;
            All=new TerrainDesignation[set.Count];
            Relevant=new bool[All.Length];
            int i=0;
            foreach(var d in set)
            {
                All[i]=d;
                Ordinals.Add(d,i);
                if(d.IsMiningNotFulfilled)Candidates.Add(i);
                ++i;
            }
        }
        internal void Configure(TerrainDesignationProto mine,TerrainDesignationProto level)
        {
            if(ReferenceEquals(Mining,mine) && ReferenceEquals(Level,level))return;
            Waiting=0;Mining=mine;Level=level;
            for(int i=0;i<All.Length;++i)
            {
                var id=All[i].Prototype.Id;
                Relevant[i]=id==mine.Id || id==level.Id;
            }
            foreach(int i in Candidates)if(Relevant[i])++Waiting;
        }
        internal void Change(TerrainDesignation designation)
        {
            if(!Ordinals.TryGetValue(designation,out int i))return;
            int at=Candidates.BinarySearch(i);
            bool now=designation.IsMiningNotFulfilled;
            if(now==(at>=0))return;
            if(now)Candidates.Insert(~at,i);
            else Candidates.RemoveAt(at);
            if(Relevant[i])Waiting+=now?1:-1;
            ++flips;
        }
        internal bool Verify(Members set)
        {
            ++checks;
            int active=0,pending=0,index=0;
            foreach(var d in set)
            {
                if(index>=All.Length || !ReferenceEquals(d,All[index]))return false;
                if(d.IsMiningNotFulfilled)
                {
                    if(active>=Candidates.Count || Candidates[active]!=index)return false;
                    if(Relevant[index])++pending;
                    ++active;
                }
                ++index;
            }
            return index==All.Length && active==Candidates.Count && pending==Waiting;
        }
    }

    private static readonly Type D=typeof(TerrainDesignation), Self=typeof(MineFrontier),Dispatch=typeof(MineDispatch);
    private static readonly AccessTools.FieldRef<Members,int> Stamp=AccessTools.FieldRefAccess<Members,int>("m_version");
    private static readonly Dictionary<Members,State> Tables=new Dictionary<Members,State>();
    private static int mode,builds,flips,events,reads,skipped,selected,queries,checks,errors,generation,seen,owner;
    private const int Full=0x1ffffff;
    internal static void Select(int flags)
    {
        if((uint)flags>3)throw new ArgumentOutOfRangeException(nameof(flags));
        Tables.Clear();mode=flags;owner=0;seen=Volatile.Read(ref generation);
        builds=flips=events=reads=skipped=selected=queries=checks=errors=0;
    }
    internal static void Reset()=>Select(0);
    internal static string Report()=>$"mf_mode={mode} mf_build={builds} mf_flips={flips} mf_events={events} mf_queries={queries} "+
        $"mf_reads={reads} mf_skip={skipped} mf_chosen={selected} mf_checks={checks} mf_mismatch={errors}";

    private static MethodInfo Get(Type t,string n)=>AccessTools.DeclaredMethod(t,n)??throw new MissingMethodException(t.Name,n);
    internal static void Install(Harmony h)
    {
        if(D.Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))
            throw new NotSupportedException("Mining bitmap version");
        Reset();
        var map=Get(D,"updateBitmaps");var set=Get(D,"setMiningFulfilledAt");
        if(map.GetMethodBody()?.GetILAsByteArray()?.Length!=318 || set.GetMethodBody()?.GetILAsByteArray()?.Length!=44)
            throw new NotSupportedException("Unexpected mining bitmap writers");
        foreach(var method in AccessTools.GetDeclaredMethods(D).Where(m=>m.Name=="get_IsMiningFulfilled" ||
            m.Name=="get_IsMiningNotFulfilled" || m.Name=="IsReadyToBeMined" || m.Name==map.Name || m.Name==set.Name))
            if(Harmony.GetPatchInfo(method)?.Owners.Count>0)throw new NotSupportedException("Modified "+method.Name);
        h.Patch(map,transpiler:new HarmonyMethod(Self,nameof(Watch)));
        h.Patch(Get(D,"DeserializeData"),prefix:new HarmonyMethod(Self,nameof(Invalidate)));
        h.Patch(Get(Dispatch,"TryPending"),transpiler:new HarmonyMethod(Self,nameof(Intercept)));
        h.Patch(Get(Dispatch,"TryCollect"),transpiler:new HarmonyMethod(Self,nameof(Intercept)));
    }
    private static void Invalidate()=>Interlocked.Increment(ref generation);
    private static void Changed(TerrainDesignation d)
    {
        if(mode==0 || owner==0)return;
        if(owner!=Thread.CurrentThread.ManagedThreadId){Invalidate();return;}
        ++events;
        foreach(var pair in Tables)pair.Value.Change(d);
    }
    private static State? Use(MineTower tower)
    {
        if(!(tower.ManagedDesignations is Members set) || set.GetType()!=typeof(Members) || errors!=0)return null;
        int id=Thread.CurrentThread.ManagedThreadId;
        int epoch=Volatile.Read(ref generation);
        if(owner!=id || epoch!=seen){Tables.Clear();owner=id;seen=epoch;}
        int version=Stamp(set);
        if(!Tables.TryGetValue(set,out var state) || state.Version!=version || state.All.Length!=set.Count)
        {
            if(Tables.Count>256)Tables.Clear();
            state=new State(set,version);
            if(Stamp(set)!=version || Volatile.Read(ref generation)!=seen)return null;
            Tables[set]=state;++builds;
        }
        if((++queries&127)==1 && !state.Verify(set))
        {
            ++errors;Tables.Clear();return null;
        }
        return state;
    }
    private static bool Pending(MineTower tower,TerrainDesignationProto mine,TerrainDesignationProto level,out bool result)
    {
        result=false;
        if((mode&1)==0)return false;
        var state=Use(tower);
        if(state==null)return false;
        state.Configure(mine,level);
        result=state.Waiting!=0;
        skipped+=state.All.Length;
        return true;
    }
    private static bool Collect(MineTower tower,bool amphibious,RelTile1i limit,bool overflow,bool check,
        Unreachable unreachable,Lyst<TerrainDesignation> cache)
    {
        if((mode&2)==0)return false;
        var state=Use(tower);
        if(state==null)return false;
        skipped+=state.All.Length-state.Candidates.Count;
        reads+=state.Candidates.Count;
        foreach(int i in state.Candidates)
        {
            var d=state.All[i];
            if(d.IsReadyToBeMined(amphibious,limit) && d.CanBeAssigned(overflow) && (!check || !unreachable.Contains(d)))
            {
                cache.Add(d);++selected;
            }
        }
        return true;
    }

    private static IEnumerable<CodeInstruction> Intercept(IEnumerable<CodeInstruction> instructions,MethodBase original,ILGenerator generator)
    {
        var c=instructions.ToList();
        bool pending=original.Name=="TryPending";
        var replacement=Get(Self,pending?nameof(Pending):nameof(Collect));
        if(!replacement.GetParameters().Select(p=>p.ParameterType).SequenceEqual(original.GetParameters().Select(p=>p.ParameterType)))
            throw new NotSupportedException("Mining hook signature");
        var branch=generator.DefineLabel();c[0].labels.Add(branch);
        var p=new List<CodeInstruction>{new CodeInstruction(OpCodes.Ldc_I4,pending?MineDispatch.Pending:MineDispatch.Dig),
            new CodeInstruction(OpCodes.Call,Get(Dispatch,"Active")),new CodeInstruction(OpCodes.Brfalse,branch)};
        for(int i=0;i<original.GetParameters().Length;++i)p.Add(CodeInstruction.LoadArgument(i));
        p.Add(new CodeInstruction(OpCodes.Call,replacement));p.Add(new CodeInstruction(OpCodes.Brfalse,branch));
        p.Add(new CodeInstruction(OpCodes.Ldc_I4_1));p.Add(new CodeInstruction(OpCodes.Ret));
        p.AddRange(c);return p;
    }
    private static IEnumerable<CodeInstruction> Watch(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=107 || !c[87].Calls(Get(D,"setMiningFulfilledAt")) || c[84].opcode!=OpCodes.Ldarg_0)
            throw new NotSupportedException("Mining transition layout");
        var previous=generator.DeclareLocal(typeof(bool));
        var bit=AccessTools.DeclaredField(D,"m_tilesFulfilledMiningBitmap");
        var unchanged=generator.DefineLabel();c[88].labels.Add(unchanged);
        c.InsertRange(88,new[]{new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldfld,bit),
            new CodeInstruction(OpCodes.Ldc_I4,Full),new CodeInstruction(OpCodes.Ceq),
            new CodeInstruction(OpCodes.Ldloc,previous),new CodeInstruction(OpCodes.Beq,unchanged),
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Call,Get(Self,nameof(Changed)))});
        c.InsertRange(84,new[]{new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[84]),new CodeInstruction(OpCodes.Ldfld,bit),
            new CodeInstruction(OpCodes.Ldc_I4,Full),new CodeInstruction(OpCodes.Ceq),new CodeInstruction(OpCodes.Stloc,previous)});
        return c;
    }
}
