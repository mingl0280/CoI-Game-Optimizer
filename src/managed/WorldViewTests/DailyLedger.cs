using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Maintenance;
using Provider=Mafi.Core.Maintenance.EntityMaintenanceProvider;
using Manager=Mafi.Core.Maintenance.MaintenanceManager;
using Stats=Mafi.Core.Maintenance.MaintenanceManager.ConsumptionLastTick;

namespace CoISimProfiler;

// Group identical daily charges by their actual configuration, costs
// and fixed-point debit. Keep all providers in original priority order.
// Every read affecting stock availability remains on the simulation thread.
internal static class DailyLedger
{
    private struct Entry
    {
        internal int Monthly,Maximum,Extra,Capacity,Base,Replenish,Threshold,Due,Full;
    }
    private static readonly Entry[] cache=new Entry[8192];
    private static bool installed,enabled,cheatPrefix;
    private static int attempts,accepted,hits,shortage;
    internal static void Select(bool on) { enabled=installed && on; BeginWindow(); }
    internal static void Reset() { installed=cheatPrefix=false; Select(false); Array.Clear(cache,0,cache.Length); }
    internal static void BeginWindow() { attempts=accepted=hits=shortage=0; }
    internal static string Report()=>FormattableString.Invariant(
        $"dl_on={(enabled?1:0)} dl_calls={attempts} dl_fast={accepted} dl_hits={hits} dl_short={shortage} dl_cheat={(cheatPrefix?1:0)}");

    private static bool Full(Manager manager,Provider provider,ref MaintenanceCosts costs,Fix64 charge,
        ref Stats totals,ref PartialQuantity monthlyMax,ref PartialQuantity monthly,
        ref PartialQuantity stock,ref PartialQuantity used,ref PartialQuantity unreported,out Fix32 overlay)
    {
        overlay=default;
        if(!enabled) return false;
        ++attempts;
        var status=provider.Status;
        if(status.IsBroken || status.CurrentBreakdownChance!=Percent.Zero ||
           status.MaintenancePointsCurrent!=status.MaintenancePointsMax ||
           manager.Config is not MaintenanceConfig cfg || cfg.GetType()!=typeof(MaintenanceConfig)) return false;
        int full=status.MaintenancePointsMax.Value.RawValue;
        int max=costs.MaxMaintenancePerMonth.Value.RawValue;
        int month=costs.MaintenancePerMonth.Value.RawValue;
        long scaled=charge.RawValue;
        long prior=provider.UnpaidMaintenance.RawValue;
        // Remainders are held in twenty fractional bits. Only the upper
        // ten are billed. Other values remain with the native ledger.
        if(full<=0 || max<=0 || month<=0 || month>max || scaled<=0 || scaled>((long)month<<10) ||
           prior<0 || prior>=1024 || max>(1<<23)) return false;
        long accrued=prior+scaled/30;
        int due=(int)(accrued>>10);
        if(due>=full) return false;
        // Buffer.RemoveAsMuchAs uses the integer portion of stock.
        if((stock.Value.RawValue&~1023)<due) { ++shortage; return false; }
        int extra=costs.ExtraBufferDuration.Ticks,capacity=cfg.BufferMaxCapacity.Ticks;
        int minimum=cfg.BaseReplenishPerMonth.Value.RawValue;
        int replenish=cfg.MaxReplenishSpeed.RawValue;
        int threshold=cfg.ReliabilityIssuesStartAt.RawValue;
        int kind=scaled==((long)month<<10)?0:2;
        ref Entry e=ref cache[unchecked((provider.ProtoToken*4+kind+(due&1))&8191)];
        if(e.Monthly!=month || e.Maximum!=max || e.Extra!=extra || e.Capacity!=capacity ||
           e.Base!=minimum || e.Replenish!=replenish || e.Threshold!=threshold || e.Due!=due || e.Full!=full)
        {
            if(extra<0 || capacity<0 || (long)capacity+extra>Duration.FromDays(3600).Ticks ||
               minimum<0 || minimum>(1<<23) || cfg.MaxReplenishSpeed<Percent.Zero ||
               cfg.MaxReplenishSpeed>Percent.Hundred*32 || cfg.ReliabilityIssuesStartAt>Percent.Hundred ||
               cfg.ReliabilityIssuesStartAt<Percent.Zero) return false;
            var maximum=costs.MaxMaintenancePerMonth*(cfg.BufferMaxCapacity+costs.ExtraBufferDuration).Months.ToIntCeiled();
            if(maximum.Value.RawValue!=full) return false;
            var before=Fix32.FromRaw(full-due);
            if(Percent.FromRatio(before,maximum.Value,false)<cfg.ReliabilityIssuesStartAt) return false;
            var rate=(cfg.MaxReplenishSpeed/2).Max(Percent.Hundred);
            var limit=(cfg.BaseReplenishPerMonth+costs.MaintenancePerMonth.ScaledBy(rate))/30;
            if(limit.Value.RawValue<due) return false;
            e=new Entry {Monthly=month,Maximum=max,Extra=extra,Capacity=capacity,Base=minimum,
                Replenish=replenish,Threshold=threshold,Due=due,Full=full};
        }
        else ++hits;

        // The full charge is available. The original debit and refill
        // return to the same status without RNG. The original overlay
        // and notification calls are still executed by the injected IL.
        overlay=Fix32.FromRaw((int)((scaled+512)>>10));
        var demand=new PartialQuantity(overlay);
        totals.MaxPossibleConsumption+=costs.MaintenancePerMonth;
        totals.Demand+=demand;
        monthlyMax+=costs.MaintenancePerMonth;
        monthly+=demand;
        provider.UnpaidMaintenance=Fix64.FromRaw(accrued&1023);
        if(due>0)
        {
            var spent=new PartialQuantity(Fix32.FromRaw(due));
            stock-=spent;
            used+=spent;
            unreported+=spent;
        }
        ++accepted;
        return true;
    }

    private static IEnumerable<CodeInstruction> Loop(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=295 || (c[118].operand as MethodInfo)?.Name!="GetRefAt" ||
           (c[190].operand as MethodInfo)?.Name!="RecordChargedTodayForOverlays" ||
           (c[219].operand as MethodInfo)?.Name!="setMaintenanceCost" ||
           (c[120].operand as LocalBuilder)?.LocalIndex!=12 || (c[112].operand as LocalBuilder)?.LocalIndex!=8 ||
           (c[92].operand as LocalBuilder)?.LocalIndex!=10 ||
           (c[115].operand as LocalBuilder)?.LocalIndex!=6 || (c[84].operand as LocalBuilder)?.LocalIndex!=9)
            throw new NotSupportedException("Maintenance daily loop");
        var original=generator.DefineLabel();
        var next=generator.DefineLabel();
        var overlay=generator.DeclareLocal(typeof(Fix32));
        var buffer=AccessTools.Inner(typeof(Manager),"Buffer");
        c[120].labels.Add(original);
        c[220].labels.Add(next);
        var path=new List<CodeInstruction>{new CodeInstruction(OpCodes.Ldarg_0),c[112].Clone(),c[84].Clone(),
            new CodeInstruction(OpCodes.Ldloc,c[92].operand),c[120].Clone()};
        foreach(string name in new[]{"<MonthlyNeededMaintenanceMax>k__BackingField","<MonthlyNeededMaintenance>k__BackingField",
            "m_quantity","m_consumedThisMonth","m_consumedUnreportedPartial"})
        {
            path.Add(c[115].Clone());
            path.Add(new CodeInstruction(OpCodes.Ldflda,AccessTools.Field(buffer,name)));
        }
        path.AddRange(new[]{new CodeInstruction(OpCodes.Ldloca,overlay),CodeInstruction.Call(typeof(DailyLedger),nameof(Full)),
            new CodeInstruction(OpCodes.Brfalse,original),c[112].Clone(),new CodeInstruction(OpCodes.Ldloc,overlay),
            new CodeInstruction(OpCodes.Ldloc_1),c[190].Clone(),c[112].Clone(),c[112].Clone(),c[153].Clone(),
            c[82].Clone(),new CodeInstruction(OpCodes.Br,next)});
        c.InsertRange(120,path);
        return c;
    }

    // Cheat++ 1.5.10 and 1.6.2 use a parameterless bool prefix. Harmony still
    // runs that exact prefix first. If it requests a repair sweep and
    // skips onNewDay, none of the transpiled loop will be reached.
    private static bool Compatible(MethodInfo target)
    {
        var p=Harmony.GetPatchInfo(target);
        if(p==null || p.Owners.Count==0) return true;
        if(!ModCompatibility.Active("cheat-plus-plus")) return false;
        if(target.DeclaringType!=typeof(Manager) || target.Name!="onNewDay" ||
           p.Prefixes.Count!=1 || p.Postfixes.Count!=0 || p.Transpilers.Count!=0 || p.Finalizers.Count!=0 ||
           p.InnerPrefixes.Count!=0 || p.InnerPostfixes.Count!=0) return false;
        var prefix=p.Prefixes[0];
        var m=prefix.PatchMethod;
        if(prefix.owner!="com.cheat-plus-plus.mod" || m==null || !m.IsStatic || m.ReturnType!=typeof(bool) ||
           m.GetParameters().Length!=0 || m.Name!="MaintenancePrefix" ||
           m.DeclaringType?.FullName!="CheatPP.CheatPPPatches" || m.Module.Assembly.GetName().Name!="Cheat++" ||
           !((m.Module.ModuleVersionId==new Guid("61cc063a-05ea-4fc1-800a-fa915aaa0f42") && m.MetadataToken==0x06000179) ||
             (m.Module.ModuleVersionId==new Guid("371d9d15-976c-4794-8822-5fc95eadadac") && m.MetadataToken==0x0600017c)) ||
           m.GetMethodBody()?.GetILAsByteArray()?.Length!=21 ||
           Harmony.GetPatchInfo(m)?.Owners.Count>0) return false;
        cheatPrefix=true;
        return true;
    }

    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Manager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))
            throw new NotSupportedException("Unknown maintenance ledger");
        var buffer=AccessTools.Inner(typeof(Manager),"Buffer");
        foreach(var item in new (Type type,string name,int size)[]{
            (typeof(Manager),"onNewDay",1072),(typeof(Manager),"setMaintenanceCost",500),
            (typeof(Manager),"getMaxMaintenance",40),(typeof(Manager),"computeBreakdownChance",107),
            (typeof(Manager),"hasReliabilityIssues",45),(buffer,"RemoveAsMuchAs",138),(buffer,"get_Quantity",12),
            (typeof(Provider),"set_UnpaidMaintenance",8),(typeof(Provider),"get_UnpaidMaintenance",7),
            (typeof(Provider),"get_Status",7),(typeof(Provider),"get_Costs",7),
            (typeof(Provider),"RecordChargedTodayForOverlays",44),(typeof(Provider),"SetMaintenanceStatus",107)})
        {
            var m=AccessTools.DeclaredMethod(item.type,item.name);
            if(m==null || m.GetMethodBody()?.GetILAsByteArray()?.Length!=item.size)
                throw new NotSupportedException("Changed maintenance target "+item.name);
            if(!Compatible(m))
            {
                // All later maintenance optimizations require this exact
                // transpiler. Leave the whole chain to the current owner.
                Reset();
                return;
            }
        }
        h.Patch(AccessTools.DeclaredMethod(typeof(Manager),"onNewDay"),transpiler:new HarmonyMethod(typeof(DailyLedger),nameof(Loop)));
        installed=true;
    }
}
