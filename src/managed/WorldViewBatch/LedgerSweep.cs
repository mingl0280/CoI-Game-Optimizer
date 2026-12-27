using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Collections.ReadonlyCollections;
using Mafi.Core;
using Mafi.Core.Entities;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Maintenance;
using Mafi.Core.Notifications;
using Mafi.Core.Utils;
using Manager=Mafi.Core.Maintenance.MaintenanceManager;
using Provider=Mafi.Core.Maintenance.EntityMaintenanceProvider;
using Stats=Mafi.Core.Maintenance.MaintenanceManager.ConsumptionLastTick;

namespace CoISimProfiler;

// b640, after DailyLedger and EndCompact. Move contiguous, entirely
// callback-free machine and transport debits into a single ordered loop.
// Never replace the entry method: the existing mod prefix and the original
// reporting, shortage, notification and breakdown paths remain active.
internal static class LedgerSweep
{
    private static int available,mode,weight,threshold,rateLimit,tickLimit;
    private static int lists,segments,calls,paid,skip,unhandled,guards,planned,accepted,discarded;
    private static readonly ParallelOptions options=new ParallelOptions{MaxDegreeOfParallelism=4};
    private static Row[] scratch=Array.Empty<Row>();
    internal static void BeginWindow()=>lists=segments=calls=paid=skip=unhandled=guards=planned=accepted=discarded=0;
    internal static void Select(int requested)
    {
        if((uint)requested>2) throw new ArgumentOutOfRangeException(nameof(requested));
        mode=available!=0?requested:0;
        BeginWindow();
    }
    internal static void Reset()
    {
        Select(0);
        available=0;
        scratch=Array.Empty<Row>();
    }
    internal static string Report()=>FormattableString.Invariant(
        $"ls_cap={available} ls_mode={mode} ls_lists={lists} ls_segments={segments} ls_seen={calls} ls_paid={paid} ls_skip={skip} ls_class={unhandled} ls_guard={guards} ls_plan={planned} ls_accept={accepted} ls_discard={discarded}");

    private struct Policy
    {
        internal int Idle,Capacity,Slots;
        internal GameDate Date;
    }
    private struct Row
    {
        internal const int Foreign=-2,Original=-1,Skip=0,Pay=1;
        internal int Kind,Slot,Month,Demand,Before,Due,After,Average,OldAverage,OldDay;
    }
    private delegate void Read(Provider p,ref Policy policy,ref Row row);
    private delegate bool Write(Provider p,ref Row row,GameDate date);
    private static Read inspect=null!;
    private static Write commit=null!;

    // All getters used before the final write are simple field loads on
    // these exact types. No mod, vehicle job, notification or RNG callback
    // can be reached here. The caller checks stock in priority order.
    private static void Check(Provider p,ref Policy policy,ref Row row,ref MaintenanceStatus status,
        ref MaintenanceCosts costs,bool broken,ref EntityNotificator notification,Fix32 average,GameDate prior)
    {
        row.Kind=Row.Foreign;
        if(p.GetType()!=typeof(Provider) || !(p.Entity is Entity entity)) return;
        var type=entity.GetType();
        bool idle;
        if(type==typeof(Machine)) idle=(int)((Machine)entity).CurrentState!=10;
        else if(type==typeof(Transport)) idle=!((Transport)entity).IsMoving;
        else return;
        if(entity.IsDestroyed || (!entity.IsEnabled && !status.IsBroken)) { row.Kind=Row.Skip; return; }
        row.Kind=Row.Original;
        int max=costs.MaxMaintenancePerMonth.Value.RawValue;
        if(max<=0 || max>1<<23) return;
        int month=costs.MaintenancePerMonth.Value.RawValue;
        if(month<=0 || (idle && policy.Idle==0)) { row.Kind=Row.Skip; return; }
        if(month>max || broken || status.IsBroken || status.CurrentBreakdownChance.RawValue!=0 ||
           notification.NotificationId.IsValid || policy.Date.Value-prior.Value>1) return;
        int full=status.MaintenancePointsMax.Value.RawValue;
        int extra=costs.ExtraBufferDuration.Ticks;
        long unpaid=p.UnpaidMaintenance.RawValue;
        if(full<=0 || full!=status.MaintenancePointsCurrent.Value.RawValue ||
           (ulong)unpaid>=1024 || extra<0 || extra>tickLimit-policy.Capacity ||
           ((policy.Capacity+extra+599)/600)*max!=full) return;
        long scaled=(long)month*(idle?policy.Idle:1024);
        long due=unpaid+scaled/30;
        if((due>>10)>full/8) return;
        int token=p.ProtoToken;
        if(token<0) return;
        int demand=(int)((scaled+512)>>10);
        long diff=(long)demand-average.RawValue;
        int change=(int)((Math.Abs(diff)*weight+1023)>>10);
        row.Kind=Row.Pay;
        row.Slot=token>=policy.Slots?0:token;
        row.Month=month;
        row.Demand=demand;
        row.Before=(int)unpaid;
        row.Due=(int)(due>>10);
        row.After=(int)(due&1023);
        row.Average=unchecked(average.RawValue+(diff>0?change:-change));
        row.OldAverage=average.RawValue;
        row.OldDay=prior.Value;
    }
    private static bool Store(Provider p,ref Row row,GameDate date,ref Fix32 average,ref GameDate day)
    {
        // Repeated provider references would see the earlier row's writes.
        // Reject any outdated read before performing the first mutation.
        if(p.UnpaidMaintenance.RawValue!=row.Before || average.RawValue!=row.OldAverage || day.Value!=row.OldDay)
            return false;
        p.UnpaidMaintenance=Fix64.FromRaw(row.After);
        average=Fix32.FromRaw(row.Average);
        day=date;
        return true;
    }

    private static void Prepare(Provider[] providers,int count,Policy policy)
    {
        if(scratch.Length<count) scratch=new Row[count];
        var rows=scratch;
        Parallel.For(0,4,options,i=>{
            var cfg=policy;
            int end=(i+1)*count/4;
            for(int k=i*count/4;k<end;k++)
            {
                var p=providers[k];
                if(p==null) rows[k].Kind=Row.Foreign;
                else inspect(p,ref cfg,ref rows[k]);
            }
        });
        planned+=count;
    }

    // The stock enumerator still advances to and executes every original
    // row that failed admission. After any such call a new segment starts
    // with live fields. No precomputed row survives a callback boundary.
    private static void Segment(Manager manager,Fix32 idle,GameDate date,IIndexable<Provider> list,ref int cursor,
        ref LystStruct<Stats> current,ref PartialQuantity maximum,ref PartialQuantity monthly,
        ref PartialQuantity stock,ref PartialQuantity used,ref PartialQuantity unreported)
    {
        if(list is not Lyst<Provider> source || source.GetType()!=typeof(Lyst<Provider>)) return;
        int count=source.Count,first=cursor+1;
        if(first>=count || first<0 || current.Count<=0 || manager.Config is not MaintenanceConfig cfg) return;
        if(first==0) ++lists;
        int capacity=cfg.BufferMaxCapacity.Ticks;
        int minimum=cfg.BaseReplenishPerMonth.Value.RawValue;
        if((uint)idle.RawValue>1024 || (uint)capacity>(uint)tickLimit ||
           (uint)(minimum-30)>(1<<23)-30 || (uint)cfg.MaxReplenishSpeed.RawValue>(uint)rateLimit ||
           (uint)cfg.ReliabilityIssuesStartAt.RawValue>(uint)threshold) return;
        var providers=source.GetBackingArray();
        var stats=current.GetBackingArray();
        var policy=new Policy{Idle=idle.RawValue,Capacity=capacity,Date=date,Slots=current.Count};
        bool queued=mode==2 && first==0 && count>=2048 && count<=1000000;
        if(queued) Prepare(providers,count,policy);
        int max=maximum.Value.RawValue,need=monthly.Value.RawValue,remaining=stock.Value.RawValue;
        int spent=used.Value.RawValue,pending=unreported.Value.RawValue;
        Row row=default;
        int i=first;
        for(;i<count;i++)
        {
            ++calls;
            var p=providers[i];
            if(p==null) break;
            if(queued) row=scratch[i];
            else inspect(p,ref policy,ref row);
            if(row.Kind==Row.Skip) { ++skip; continue; }
            if(row.Kind!=Row.Pay)
            {
                if(row.Kind==Row.Foreign) ++unhandled;
                else ++guards;
                break;
            }
            ref var t=ref stats[row.Slot];
            int m=t.MaxPossibleConsumption.Value.RawValue,n=t.Demand.Value.RawValue;
            if((remaining&~1023)<row.Due || max>int.MaxValue-row.Month || need>int.MaxValue-row.Demand ||
               m>int.MaxValue-row.Month || n>int.MaxValue-row.Demand || spent>int.MaxValue-row.Due ||
               pending>int.MaxValue-row.Due || !commit(p,ref row,date)) { ++guards; break; }
            t.MaxPossibleConsumption=new PartialQuantity(Fix32.FromRaw(m+row.Month));
            t.Demand=new PartialQuantity(Fix32.FromRaw(n+row.Demand));
            max+=row.Month;
            need+=row.Demand;
            spent+=row.Due;
            pending+=row.Due;
            remaining-=row.Due;
            ++paid;
        }
        if(queued) { accepted+=i; discarded+=count-i; }
        if(i<=first) return;
        ++segments;
        cursor=i-1;
        maximum=new PartialQuantity(Fix32.FromRaw(max));
        monthly=new PartialQuantity(Fix32.FromRaw(need));
        stock=new PartialQuantity(Fix32.FromRaw(remaining));
        used=new PartialQuantity(Fix32.FromRaw(spent));
        unreported=new PartialQuantity(Fix32.FromRaw(pending));
    }

    private static IEnumerable<CodeInstruction> Batch(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        int i=c.FindIndex(x=>x.operand is MethodInfo m && m.Name=="MoveNext" &&
            m.DeclaringType==typeof(IndexableEnumerator<Provider>))-1;
        if(i<200 || (c[50].operand as MethodInfo)?.Name!="get_SortedProviders" ||
           (c[118].operand as MethodInfo)?.Name!="GetRefAt" || c[i].opcode!=OpCodes.Ldloca_S ||
           (c[i].operand as LocalBuilder)?.LocalIndex!=7 || c[i].labels.Count==0)
            throw new NotSupportedException("Maintenance provider enumeration");
        var original=generator.DefineLabel();
        var gate=CodeInstruction.LoadField(typeof(LedgerSweep),nameof(mode)).MoveLabelsFrom(c[i]);
        c[i].labels.Add(original);
        var it=typeof(IndexableEnumerator<Provider>);
        var buffer=AccessTools.Inner(typeof(Manager),"Buffer");
        var add=new List<CodeInstruction>{
            gate,new CodeInstruction(OpCodes.Brfalse,original),
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldloc_0),new CodeInstruction(OpCodes.Ldloc_1),
            c[i].Clone(),CodeInstruction.LoadField(it,"m_indexable"),
            c[i].Clone(),CodeInstruction.LoadField(it,"m_index",true)
        };
        foreach(var field in new[]{"ConsumptionStatsCache","<MonthlyNeededMaintenanceMax>k__BackingField",
            "<MonthlyNeededMaintenance>k__BackingField","m_quantity","m_consumedThisMonth","m_consumedUnreportedPartial"})
        {
            add.Add(c[115].Clone());
            add.Add(CodeInstruction.LoadField(buffer,field,true));
        }
        add.Add(CodeInstruction.Call(typeof(LedgerSweep),nameof(Segment)));
        c.InsertRange(i,add);
        return c;
    }

    private static Delegate Bind(Type t,string name,params string[] fields)
    {
        var signature=AccessTools.Method(t,"Invoke");
        var f=new DynamicMethod("LedgerSweep_"+name,signature.ReturnType,signature.GetParameters().Select(p=>p.ParameterType).ToArray(),
            typeof(LedgerSweep),true);
        var il=f.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        foreach(string field in fields)
        {
            il.Emit(OpCodes.Ldarg_0);
            bool address=field[0]=='&';
            il.Emit(address?OpCodes.Ldflda:OpCodes.Ldfld,AccessTools.Field(typeof(Provider),address?field.Substring(1):field));
        }
        il.Emit(OpCodes.Call,AccessTools.Method(typeof(LedgerSweep),name));
        il.Emit(OpCodes.Ret);
        return f.CreateDelegate(t);
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Manager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        var daily=AccessTools.DeclaredMethod(typeof(Manager),"onNewDay");
        var patches=Harmony.GetPatchInfo(daily);
        if(patches==null || !patches.Transpilers.Any(p=>p.PatchMethod.DeclaringType==typeof(EndCompact)) ||
           patches.Transpilers.Any(p=>p.PatchMethod.DeclaringType!=typeof(DailyLedger) &&
               p.PatchMethod.DeclaringType!=typeof(EndCompact))) return;
        foreach(Type t in new[]{typeof(Provider),typeof(Entity),typeof(Machine),typeof(Transport),typeof(MaintenanceConfig)})
            foreach(var m in AccessTools.GetDeclaredMethods(t))
                if((m.Name.EndsWith("get_IsIdleForMaintenance",StringComparison.Ordinal) ||
                    new[]{"get_IsMoving","get_CurrentState","get_IsEnabled","get_IsDestroyed","get_ProtoToken",
                        "get_Status","get_Costs","get_UnpaidMaintenance","set_UnpaidMaintenance","get_BufferMaxCapacity",
                        "get_BaseReplenishPerMonth","get_MaxReplenishSpeed","get_ReliabilityIssuesStartAt"}.Contains(m.Name)) &&
                   Harmony.GetPatchInfo(m)?.Owners.Count>0) return;
        weight=((Fix32)AccessTools.Field(typeof(InfoOverlayAverage),"DAILY_WEIGHT").GetValue(null)!).RawValue;
        threshold=Percent.FromRatio(80,100,false).RawValue;
        rateLimit=(Percent.Hundred*8).RawValue;
        tickLimit=Duration.FromDays(3600).Ticks;
        inspect=(Read)Bind(typeof(Read),nameof(Check),"&<Status>k__BackingField","&<Costs>k__BackingField",
            "m_isBroken","&m_isBrokenNotif","m_chargedAvgPerMonth","m_chargedAvgDay");
        commit=(Write)Bind(typeof(Write),nameof(Store),"&m_chargedAvgPerMonth","&m_chargedAvgDay");
        h.Patch(daily,transpiler:new HarmonyMethod(typeof(LedgerSweep),nameof(Batch)){priority=Priority.Last});
        available=1;
    }
}
