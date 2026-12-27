using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Vehicles;
using Input=Mafi.Core.Vehicles.RegisteredInputBuffer;
using Output=Mafi.Core.Vehicles.RegisteredOutputBuffer;
using Registry=Mafi.Core.Vehicles.VehicleBuffersRegistry;

namespace CoISimProfiler;

// Move the repeat-until-eligible part of tryBalanceBuffers into one small
// method. Continue using the actual List enumerator, in particular its
// failure and disposal semantics after an assignment callback. The first
// reachable pair re-enters stock code before ocean / truck / routing work.
internal static class FleetPairs
{
    private const int Cursor=1,Fields=2,Regions=4;
    private static int cap,mode,calls,rows,qualified,partial,breaks,ready;
    private static Func<Registry,RegisteredBufferBase,bool> unreachable=null!;
    internal static void BeginWindow()=>calls=rows=qualified=partial=breaks=ready=0;
    internal static void Select(int requested)
    {
        if((uint)requested>7 || requested!=0 && (requested&Cursor)==0) throw new ArgumentOutOfRangeException(nameof(requested));
        mode=requested&cap;
        BeginWindow();
    }
    internal static string Report()=>
        $"pair_cap={cap} pair_mode={mode} pair_loop={calls} pair_rows={rows} pair_ok={qualified} pair_part={partial} pair_break={breaks} pair_ready={ready}";
    internal static void Reset(){ cap=0; Select(0); }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasOutput(Input buffer)
    {
        var b=buffer.EntityAsAssignee.ValueOrNull;
        return b!=null && b.AssignedOutputs.Count>0;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasInput(Output buffer)
    {
        var b=buffer.EntityAsAssignee.ValueOrNull;
        return b!=null && b.AssignedInputs.Count>0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Advance(ref List<Input>.Enumerator it,Output source,Quantity threshold,int? best,
        ref int? pending,ref Input target,ref int priority,ref bool? need,
        ref bool assignedOutputs,ref bool assignedInputs,ref bool inputVehicles,ref bool outputVehicles,
        ref Quantity available,ref Quantity optimal,Registry registry,bool inspect,
        ref ulong targetMask,ref ulong sourceMask,ref bool linked)
    {
        ++calls;
        bool fields=(mode&Fields)!=0;
        int n=0;
        while(it.MoveNext())
        {
            ++n;
            target=it.Current;
            int a=target.CombinedPriorityCached,b=source.CombinedPriorityCached;
            priority=unchecked(a<b?a*100+b:b*100+a);
            need=null;
            if(best.HasValue && best.GetValueOrDefault()<priority) { ++breaks; break; }
            if(target.RawPriorityCached>14 && source.RawPriorityCached>14) continue;
            assignedOutputs=fields?HasOutput(target):target.HasAssignedOutputEntities;
            assignedInputs=fields?HasInput(source):source.HasAssignedInputEntities;
            inputVehicles=target.NumberOfVehiclesAssigned>0;
            outputVehicles=source.NumberOfVehiclesAssigned>0;
            bool free=(target.IsConstructionBuffer || !assignedOutputs && !inputVehicles) &&
                      (source.IsConstructionBuffer || !assignedInputs && !outputVehicles);
            if(pending.HasValue && pending.GetValueOrDefault()<priority && free) continue;
            if(!target.IsConstructionBuffer && target.Entity is Storage sink &&
                source.Entity is Storage origin && sink.IsChainedTo(origin)) continue;
            if(fields)
            {
                var supply=source.AvailableQuantityCached;
                var space=target.RemainingCapacityCached;
                available=supply.Value<space.Value?supply:space;
                var request=target.OptimalQuantityOrMaxCached;
                var limit=source.OptimalQuantityOrMaxCached;
                optimal=request.Value<limit.Value?request:limit;
            }
            else
            {
                available=source.AvailableQuantityCached.Min(target.RemainingCapacityCached);
                optimal=target.OptimalQuantityOrMaxCached.Min(source.OptimalQuantityOrMaxCached);
            }
            var min=fields?(optimal.Value<threshold.Value?optimal:threshold):optimal.Min(threshold);
            if(!(min.IsPositive && min<=available))
            {
                if(!pending.HasValue && free && target.OptimalQuantityOrMaxCached.IsPositive &&
                   target.RemainingCapacityCached>=min)
                {
                    pending=priority;
                    ++partial;
                }
                continue;
            }
            ++qualified;
            if((mode&Regions)!=0)
            {
                if(inspect && (unreachable(registry,source) || unreachable(registry,target))) continue;
                targetMask=source.IsConstructionBuffer?target.CanConstructMask:target.ZoneMask;
                sourceMask=target.IsConstructionBuffer?source.CanConstructMask:source.ZoneMask;
                linked=assignedOutputs && assignedInputs &&
                    target.EntityAsAssignee.Value.AssignedOutputs.Contains(source.EntityAsAssignee.Value);
                if((targetMask&sourceMask)==0 && !linked) continue;
                bool restricted=assignedOutputs && !target.IgnoreAssignedEntities &&
                    !target.EntityAsAssignee.Value.AllowNonAssignedOutput ||
                    assignedInputs && !source.IgnoreAssignedEntities;
                if(restricted && !linked) continue;
            }
            ++ready;
            rows+=n;
            return true;
        }
        rows+=n;
        return false;
    }

    private static IEnumerable<CodeInstruction> Fuse(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        int delta=c.Count-1116;
        // MatchBands.Scan adds three groups inside the *downstream*
        // truck loop, after the priority tests but before input.MoveNext.
        int step=748+delta;
        if(delta!=0 && (delta!=35 || (c[362].operand as MethodInfo)?.DeclaringType?.FullName!="CoISimProfiler.MatchBands" ||
             (c[362].operand as MethodInfo)?.Name!="Begin") ||
           (c[104].operand as MethodInfo)?.Name!="get_Current" ||
           (c[110].operand as MethodInfo)?.Name!="ComputeCombinedPriority" ||
           (c[115].operand as FieldInfo)?.Name!="currentPriority" ||
           (c[141].operand as MethodInfo)?.Name!="get_HasAssignedOutputEntities" ||
           (c[207].operand as MethodInfo)?.Name!="IsChainedTo" ||
           c[256].opcode!=OpCodes.Ldloc_1 || (c[262].operand as MethodInfo)?.Name!="isKnownUnreachableForAllTrucks" ||
           c[324].opcode!=OpCodes.Ldloc_S || (c[315].operand as MethodInfo)?.Name!="get_AllowNonAssignedOutput" ||
           c[step].opcode!=OpCodes.Ldloca_S ||
           (c[step+1].operand as MethodInfo)?.Name!="MoveNext" || c[step+2].opcode!=OpCodes.Brtrue ||
           c[step+3].opcode!=OpCodes.Leave || c[step].labels.Count==0 || c[step].blocks.Count!=0)
            throw new NotSupportedException("Unexpected dispatch in vehicle registry");
        var old=generator.DefineLabel();
        var accept=generator.DefineLabel();
        var route=generator.DefineLabel();
        var stop=generator.DefineLabel();
        c[256].labels.Add(accept);
        c[324].labels.Add(route);
        var gate=CodeInstruction.LoadField(typeof(FleetPairs),nameof(mode)).MoveLabelsFrom(c[step]);
        c[step].labels.Add(old);
        var add=new List<CodeInstruction>{
            gate,new CodeInstruction(OpCodes.Ldc_I4_1),new CodeInstruction(OpCodes.And),
            new CodeInstruction(OpCodes.Brfalse,old),
            c[step].Clone(),c[108].Clone(),new CodeInstruction(OpCodes.Ldarg_3),c[118].Clone(),c[119].Clone()
        };
        foreach(int k in new[]{13,17,18,19,20,21,22,23,27,28})
            add.Add(new CodeInstruction(OpCodes.Ldloca_S,(byte)k));
        add.Add(new CodeInstruction(OpCodes.Ldarg_0));
        add.Add(c[256].Clone()); add.Add(c[257].Clone()); add.Add(c[258].Clone());
        foreach(int k in new[]{31,32,33}) add.Add(new CodeInstruction(OpCodes.Ldloca_S,(byte)k));
        add.Add(CodeInstruction.Call(typeof(FleetPairs),nameof(Advance)));
        add.Add(new CodeInstruction(OpCodes.Brfalse,stop));
        add.Add(CodeInstruction.LoadField(typeof(FleetPairs),nameof(mode)));
        add.Add(new CodeInstruction(OpCodes.Ldc_I4_4));
        add.Add(new CodeInstruction(OpCodes.And));
        add.Add(new CodeInstruction(OpCodes.Brtrue,route));
        add.Add(new CodeInstruction(OpCodes.Br,accept));
        add.Add(c[step+3].Clone().WithLabels(stop));
        c.InsertRange(step,add);
        return c;
    }
    private static bool Compatible(MethodInfo scan)
    {
        var p=Harmony.GetPatchInfo(scan);
        if(p==null || p.Transpilers.Count==0) return true;
        if(p.Transpilers.Count>2) return false;
        // The known ATD patch only changes four truck comparisons in the
        // downstream code. Its exact call sites remain in the original body.
        bool bands=false,atd=false;
        foreach(var patch in p.Transpilers) {
            var f=patch.PatchMethod;
            if(!bands && f.Module==typeof(FleetPairs).Module && f.DeclaringType?.FullName=="CoISimProfiler.MatchBands" && f.Name=="Scan")
                bands=true;
            else if(!atd && AtdBuild.Known(f.Module.ModuleVersionId) &&
                f.MetadataToken==AtdBuild.SorterToken(f.Module.ModuleVersionId) && f.Name=="CompareOreSorterMatchingEntity") atd=true;
            else return false;
        }
        return true;
    }
    internal static int Install(Harmony owner)
    {
        Reset();
        if(typeof(Registry).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return 0;
        bool Clean(Type t,string name)
        {
            var info=AccessTools.DeclaredMethod(t,name);
            return info!=null && !(Harmony.GetPatchInfo(info)?.Owners.Count>0);
        }
        var method=AccessTools.DeclaredMethod(typeof(Registry),"tryBalanceBuffers");
        if(method?.MetadataToken!=0x06002da2 || method.GetMethodBody()?.GetILAsByteArray()?.Length!=3656 ||
           !Compatible(method) || !Clean(typeof(Registry),"ComputeCombinedPriority") ||
           !AccessTools.GetDeclaredMethods(typeof(MafiMath))
               .Where(m=>m.Name=="Max" || m.Name=="Min").All(m=>!(Harmony.GetPatchInfo(m)?.Owners.Count>0))) return 0;
        owner.Patch(method,transpiler:new HarmonyMethod(typeof(FleetPairs),nameof(Fuse)){priority=Priority.VeryLow});
        cap=Cursor;
        if(Clean(typeof(Input),"get_HasAssignedOutputEntities") && Clean(typeof(Output),"get_HasAssignedInputEntities") &&
           Clean(typeof(Quantity),"Min") &&
           AccessTools.GetDeclaredConstructors(typeof(Quantity)).All(m=>!(Harmony.GetPatchInfo(m)?.Owners.Count>0)) &&
           AccessTools.GetDeclaredMethods(typeof(Mafi.Collections.IReadOnlyCollectionExtensions))
               .Where(m=>m.Name=="IsNotEmpty").All(m=>!(Harmony.GetPatchInfo(m)?.Owners.Count>0))) cap|=Fields;
        if(Clean(typeof(Registry),"isKnownUnreachableForAllTrucks")) {
            unreachable=(Func<Registry,RegisteredBufferBase,bool>)AccessTools.DeclaredMethod(typeof(Registry),"isKnownUnreachableForAllTrucks")
                .CreateDelegate(typeof(Func<Registry,RegisteredBufferBase,bool>));
            cap|=Regions;
        }
        return cap;
    }
}
