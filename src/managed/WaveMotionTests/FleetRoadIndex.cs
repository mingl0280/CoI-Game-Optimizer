using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Roads;
using Mafi.Core.Vehicles;
using FullSet=Mafi.Collections.Set<Mafi.Core.Entities.Dynamic.Vehicle>;
using All=Mafi.Collections.IReadOnlySet<Mafi.Core.Entities.Dynamic.Vehicle>;

namespace CoISimProfiler;

// Keep the original lazy cache timestamp, pool, per-entity insertions, vehicle
// order and observation point. Only narrow its source to the set of vehicles
// which could have a live road. A missed departure is harmless. The original
// getter in rebuildVehicleLocationCacheIfNeeded checks every returned item.
// All b640 writers which can acquire a road are observed immediately after
// the field store and before any virtual call or subsequent consumer.
internal static class FleetRoadIndex
{
    private sealed class Identity : IEqualityComparer<Vehicle>
    {
        public bool Equals(Vehicle? a,Vehicle? b)=>ReferenceEquals(a,b);
        public int GetHashCode(Vehicle v)=>RuntimeHelpers.GetHashCode(v);
    }
    private sealed class Table
    {
        internal readonly FullSet Members;
        internal readonly int Version,Epoch;
        internal readonly Dictionary<Vehicle,int> Order;
        internal readonly List<int> Keys=new List<int>();
        internal readonly List<Vehicle> Active=new List<Vehicle>();
        internal Table(FullSet s,int version,int epoch)
        {
            Members=s;Version=version;Epoch=epoch;
            Order=new Dictionary<Vehicle,int>(s.Count,new Identity());
            int index=0;
            foreach(var v in s)
            {
                Order.Add(v,index);
                if(v.CurrentRoadEntity.HasValue){Keys.Add(index);Active.Add(v);}
                ++index;
            }
        }
        internal void Change(Vehicle v)
        {
            if(!Order.TryGetValue(v,out int key))return;
            int i=Keys.BinarySearch(key);
            bool live=v.CurrentRoadEntity.HasValue;
            if((i>=0)==live)return;
            ++changes;
            if(live){Keys.Insert(~i,key);Active.Insert(~i,v);}
            else {Keys.RemoveAt(i);Active.RemoveAt(i);}
        }
        internal bool Verify()
        {
            ++checks;
            int i=0;
            foreach(var v in Members)
            {
                if(!v.CurrentRoadEntity.HasValue)continue;
                while(i<Active.Count && !Active[i].CurrentRoadEntity.HasValue)++i;
                if(i>=Active.Count || !ReferenceEquals(Active[i],v))return false;
                ++i;
            }
            while(i<Active.Count && !Active[i].CurrentRoadEntity.HasValue)++i;
            return i==Active.Count;
        }
    }

    private static readonly Type Driving=typeof(DrivingEntity),Self=typeof(FleetRoadIndex);
    private static readonly AccessTools.FieldRef<FullSet,int> Stamp=AccessTools.FieldRefAccess<FullSet,int>("m_version");
    private static int mode,queries,builds,changes,checks,errors,reads,skipped,owner,revision;
    private static Table? table;
    internal static void Select(int flags)
    {
        if((uint)flags>2)throw new ArgumentOutOfRangeException(nameof(flags));
        mode=flags;table=null;owner=0;
        queries=builds=changes=checks=errors=reads=skipped=0;
    }
    internal static void Reset()=>Select(0);
    internal static string Report()=>$"ri_mode={mode} ri_queries={queries} ri_build={builds} ri_changes={changes} "+
        $"ri_reads={reads} ri_skip={skipped} ri_checks={checks} ri_mismatch={errors}";
    private static MethodInfo Find(Type type,string name,int length)
    {
        var method=AccessTools.DeclaredMethod(type,name);
        if(method?.GetMethodBody()?.GetILAsByteArray()?.Length!=length ||
           Harmony.GetPatchInfo(method)?.Owners.Count>0)
            throw new NotSupportedException("Modified road cache "+name);
        return method;
    }
    internal static void Install(Harmony h)
    {
        if(Driving.Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))
            throw new NotSupportedException("Road cache version");
        Reset();
        Find(Driving,"get_CurrentRoadEntity",17);
        Find(typeof(VehiclesManager),"get_AllVehicles",7);
        var target=Find(typeof(RoadsManager),"rebuildVehicleLocationCacheIfNeeded",290);
        var sites=new[]{Find(Driving,"SetDrivingOnRoad",299),Find(Driving,"initAfterLoad",225),
            Find(Driving,"<handleDrivingForwardsOnRoad>g__advanceTargetAlongRoadIfNeeded|142_0",562),
            Find(Driving,"ClearRoadDrivingState",39)};
        foreach(var m in sites)h.Patch(m,transpiler:new HarmonyMethod(Self,nameof(Watch)));
        h.Patch(target,transpiler:new HarmonyMethod(Self,nameof(Narrow)));
    }

    private static IEnumerable<CodeInstruction> Watch(IEnumerable<CodeInstruction> instructions,MethodBase original)
    {
        var c=instructions.ToList();
        var field=AccessTools.DeclaredField(Driving,"m_currentRoadSegment");
        int index=original.Name switch {
            "SetDrivingOnRoad"=>26,"initAfterLoad"=>16,"ClearRoadDrivingState"=>2,_=>126
        };
        if(index==2 ? (c[2].opcode!=OpCodes.Initobj || !Equals(c[1].operand,field)) :
            (c[index].opcode!=OpCodes.Stfld || !Equals(c[index].operand,field)))
            throw new NotSupportedException("Unexpected road store");
        c.InsertRange(index+1,new[]{new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.Call(Self,nameof(Changed))});
        return c;
    }
    private static IEnumerable<CodeInstruction> Narrow(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        if(c.Count!=85 || !c[34].Calls(AccessTools.DeclaredMethod(typeof(VehiclesManager),"get_AllVehicles")) ||
           c[35].opcode!=OpCodes.Callvirt || !(c[35].operand is MethodInfo m) ||
           m.DeclaringType!=typeof(IEnumerable<Vehicle>) || m.Name!="GetEnumerator")
            throw new NotSupportedException("Unexpected road loop");
        c[35].opcode=OpCodes.Call;c[35].operand=AccessTools.DeclaredMethod(Self,nameof(Candidates));
        return c;
    }
    internal static void Changed(DrivingEntity entity)
    {
        if(mode==0 || !(entity is Vehicle v))return;
        if(owner!=Thread.CurrentThread.ManagedThreadId){Interlocked.Increment(ref revision);return;}
        table?.Change(v);
    }
    internal static IEnumerator<Vehicle> Candidates(All all)
    {
        if(mode==0 || errors!=0 || !(all is FullSet set) || set.GetType()!=typeof(FullSet))
            return all.GetEnumerator();
        int thread=Thread.CurrentThread.ManagedThreadId;
        if(owner==0)Interlocked.CompareExchange(ref owner,thread,0);
        if(owner!=thread)return all.GetEnumerator();
        int version=Stamp(set),epoch=Volatile.Read(ref revision);
        var t=table;
        if(t==null || !ReferenceEquals(set,t.Members) || version!=t.Version || epoch!=t.Epoch ||
           set.Count!=t.Order.Count)
        {
            t=new Table(set,version,epoch);
            if(version!=Stamp(set) || epoch!=Volatile.Read(ref revision))return all.GetEnumerator();
            table=t;++builds;
        }
        ++queries;
        if((mode==2 || (queries&63)==1) && !t.Verify())
        {
            ++errors;table=null;return all.GetEnumerator();
        }
        reads+=t.Active.Count;skipped+=set.Count-t.Active.Count;
        return t.Active.GetEnumerator();
    }
}
