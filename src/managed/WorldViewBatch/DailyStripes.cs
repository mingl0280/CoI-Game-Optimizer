using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Maintenance;
using Mafi.Core.Notifications;
using Mafi.Core.Utils;
using Mafi.Core.Vehicles.Jobs;
using Manager=Mafi.Core.Maintenance.MaintenanceManager;
using Provider=Mafi.Core.Maintenance.EntityMaintenanceProvider;
using Stats=Mafi.Core.Maintenance.MaintenanceManager.ConsumptionLastTick;

namespace CoISimProfiler;

// Maintain a run-length predictor, never a balance or a cached input.
// Parallel reads are confined to this single ordered call. If one row
// needs the game, the rest of the plan dies before that call can start.
internal static class DailyStripes
{
    private const int Pay=1,Skip=2,Foreign=3,Job=4,Cost=5,Status=6,Buffer=7,Charge=8,Date=9,
        Limit=10,Stock=11,Duplicate=12;
    private static readonly int[] results=new int[13];
    private static readonly HashSet<Type> idleTypes=new HashSet<Type>();
    private static readonly HashSet<Type> vehicles=new HashSet<Type>();
    private static readonly HashSet<Type> simpleJobs=new HashSet<Type>();
    private static readonly AccessTools.FieldRef<PathFindingEntity,VehicleJobsSequence> jobList=
        AccessTools.FieldRefAccess<PathFindingEntity,VehicleJobsSequence>("<Jobs>k__BackingField");
    private static readonly ParallelOptions options=new ParallelOptions{MaxDegreeOfParallelism=4};
    private static int mode,available,weight,threshold,rateLimit,tickLimit;
    private static int plans,accepted,discarded,segments,largest,extra,peak,windows;
    private static long ticks;
    private static readonly Dictionary<Provider[],int[]> runs=new Dictionary<Provider[],int[]>();
    private static Row[] temp=Array.Empty<Row>();
    private delegate void Original(Manager manager,Fix32 idle,GameDate date,IIndexable<Provider> list,ref int cursor,
        ref LystStruct<Stats> current,ref PartialQuantity maximum,ref PartialQuantity monthly,
        ref PartialQuantity stock,ref PartialQuantity used,ref PartialQuantity unreported);
    private delegate void Inspect(Provider p,ref Policy policy,ref Row row);
    private delegate bool Commit(Provider p,ref Row row,GameDate date);
    private static Original original=null!;
    private static Inspect inspect=null!;
    private static Commit commit=null!;
    internal static void BeginWindow()
    {
        plans=accepted=discarded=segments=largest=extra=peak=windows=0;
        ticks=0;
        Array.Clear(results,0,results.Length);
    }
    internal static void Select(int requested)
    {
        if((uint)requested>2) throw new ArgumentOutOfRangeException(nameof(requested));
        mode=available!=0?requested:0;
        BeginWindow();
    }
    internal static void Reset()
    {
        available=0;
        Select(0);
        runs.Clear();
        idleTypes.Clear();
        vehicles.Clear();
        simpleJobs.Clear();
        temp=Array.Empty<Row>();
    }
    internal static string Report()=>FormattableString.Invariant(
        $"ds_cap={available} ds_mode={mode} ds_tables={windows} ds_segments={segments} ds_max={largest} ds_pay={results[Pay]} ds_skip={results[Skip]} ds_extra={extra} ds_class={results[Foreign]} ds_job={results[Job]} ds_cost={results[Cost]} ds_state={results[Status]} ds_buffer={results[Buffer]} ds_charge={results[Charge]} ds_date={results[Date]} ds_limit={results[Limit]} ds_stock={results[Stock]} ds_dup={results[Duplicate]} ds_parallel={plans} ds_accept={accepted} ds_drop={discarded} ds_peak={peak} ds_plan_ms={ticks*1000.0/Stopwatch.Frequency:F4}");

    private struct Policy
    {
        internal int Idle,Capacity,Slots;
        internal GameDate Date;
    }
    private struct Row
    {
        internal int Kind,Slot,Month,Demand,Before,Due,After,Average,OldAverage,OldDay;
        internal bool More;
    }
    private static void Check(Provider p,ref Policy cfg,ref Row row,ref MaintenanceStatus status,
        ref MaintenanceCosts costs,bool broken,ref EntityNotificator notification,Fix32 average,GameDate prior)
    {
        row.Kind=Foreign;
        if(p.GetType()!=typeof(Provider) || !(p.Entity is Entity e)) return;
        var t=e.GetType();
        bool known=t==typeof(Machine) || t==typeof(Transport);
        bool vehicle=!known && vehicles.Contains(t);
        if(!known && !vehicle && !idleTypes.Contains(t)) return;
        row.More=!known;
        if(e.IsDestroyed || !e.IsEnabled && !status.IsBroken) { row.Kind=Skip; return; }
        int max=costs.MaxMaintenancePerMonth.Value.RawValue;
        int month=costs.MaintenancePerMonth.Value.RawValue;
        if(max<=0 || max>1<<23 || month>1<<23) { row.Kind=Cost; return; }
        if(month<=0) { row.Kind=Skip; return; }
        bool idle;
        if(t==typeof(Machine)) idle=(int)((Machine)e).CurrentState!=10;
        else if(t==typeof(Transport)) idle=!((Transport)e).IsMoving;
        else if(vehicle)
        {
            var jobs=jobList((PathFindingEntity)e);
            if(jobs==null) { row.Kind=Job; return; }
            var job=jobs.CurrentJob.ValueOrNull;
            if(job==null) idle=true;
            else if(simpleJobs.Contains(job.GetType())) idle=(int)job.CurrentFuelConsumption!=2;
            else { row.Kind=Job; return; }
        }
        else idle=p.Entity.IsIdleForMaintenance;
        if(idle && cfg.Idle==0) { row.Kind=Skip; return; }
        if(broken || status.IsBroken || status.CurrentBreakdownChance.RawValue!=0 ||
           notification.NotificationId.IsValid) { row.Kind=Status; return; }
        int full=status.MaintenancePointsMax.Value.RawValue;
        int extra=costs.ExtraBufferDuration.Ticks;
        if(full<=0 || full!=status.MaintenancePointsCurrent.Value.RawValue ||
           extra<0 || extra>tickLimit-cfg.Capacity || ((cfg.Capacity+extra+599)/600)*max!=full)
        { row.Kind=Buffer; return; }
        long unpaid=p.UnpaidMaintenance.RawValue;
        long scaled=(long)month*(idle?cfg.Idle:1024);
        long due=unpaid+scaled/30;
        // Refill limit is >= floor((month+30)/30) regardless of any
        // difference between the billed and rated monthly cost. Admit
        // only if this leaves >= 7/8 capacity before the refill.
        if((ulong)unpaid>=1024 || (due>>10)>full/8 || p.ProtoToken<0) { row.Kind=Charge; return; }
        if(cfg.Date.Value-prior.Value>1) { row.Kind=Date; return; }
        int demand=(int)((scaled+512)>>10);
        long diff=(long)demand-average.RawValue;
        int change=(int)((Math.Abs(diff)*weight+1023)>>10);
        row.Kind=Pay;
        row.More|=month>max;
        row.Slot=p.ProtoToken>=cfg.Slots?0:p.ProtoToken;
        row.Month=month;
        row.Demand=demand;
        row.Before=(int)unpaid;
        row.Due=(int)(due>>10);
        row.After=(int)(due&1023);
        row.Average=unchecked(average.RawValue+(diff>0?change:-change));
        row.OldAverage=average.RawValue;
        row.OldDay=prior.Value;
    }
    private static bool Write(Provider p,ref Row row,GameDate date,ref Fix32 average,ref GameDate day)
    {
        if(p.UnpaidMaintenance.RawValue!=row.Before || average.RawValue!=row.OldAverage || day.Value!=row.OldDay)
            return false;
        p.UnpaidMaintenance=Fix64.FromRaw(row.After);
        average=Fix32.FromRaw(row.Average);
        day=date;
        return true;
    }
    private static void Prepare(Provider[] input,int first,int length,Policy cfg)
    {
        if(temp.Length<length) temp=new Row[length];
        var scratch=temp;
        long t=Stopwatch.GetTimestamp();
        ServiceLanes.Invoke(ServiceLanes.Daily,options,k=>{
            var policy=cfg;
            int end=(k+1)*length/4;
            for(int i=k*length/4;i<end;i++)
            {
                var p=input[first+i];
                if(p==null) scratch[i].Kind=Foreign;
                else inspect(p,ref policy,ref scratch[i]);
            }
        });
        ticks+=Stopwatch.GetTimestamp()-t;
        ++plans;
    }

    private static void Segment(Manager manager,Fix32 idle,GameDate date,IIndexable<Provider> list,ref int cursor,
        ref LystStruct<Stats> current,ref PartialQuantity maximum,ref PartialQuantity monthly,
        ref PartialQuantity stock,ref PartialQuantity used,ref PartialQuantity unreported)
    {
        if(mode==0 || list is not Lyst<Provider> source || source.GetType()!=typeof(Lyst<Provider>) ||
           current.Count<=0 || manager.Config is not MaintenanceConfig cfg || cfg.GetType()!=typeof(MaintenanceConfig))
        {
            original(manager,idle,date,list,ref cursor,ref current,ref maximum,ref monthly,ref stock,ref used,ref unreported);
            return;
        }
        int count=source.Count,first=cursor+1;
        if((uint)first>=(uint)count) return;
        if(first==0) { ++windows; peak=Math.Max(peak,count); }
        int capacity=cfg.BufferMaxCapacity.Ticks,minimum=cfg.BaseReplenishPerMonth.Value.RawValue;
        if((uint)idle.RawValue>1024 || (uint)capacity>(uint)tickLimit ||
           (uint)(minimum-30)>(1<<23)-30 || (uint)cfg.MaxReplenishSpeed.RawValue>(uint)rateLimit ||
           (uint)cfg.ReliabilityIssuesStartAt.RawValue>(uint)threshold) return;
        var providers=source.GetBackingArray();
        var stats=current.GetBackingArray();
        var policy=new Policy{Idle=idle.RawValue,Capacity=capacity,Date=date,Slots=current.Count};
        int[]? hints=null;
        int planned=0;
        if(count>=768 && count<=1000000 && providers.Length<=2000000)
        {
            if(!runs.TryGetValue(providers,out hints))
            {
                if(runs.Count>=8) runs.Clear();
                runs.Add(providers,hints=new int[providers.Length]);
            }
            if(mode==2 && hints[first]>=768)
            {
                planned=Math.Min(count-first,hints[first]);
                if(planned>=768) Prepare(providers,first,planned,policy);
                else planned=0;
            }
        }
        int max=maximum.Value.RawValue,need=monthly.Value.RawValue,remaining=stock.Value.RawValue;
        int spent=used.Value.RawValue,pending=unreported.Value.RawValue;
        Row row=default;
        int i=first;
        for(;i<count;i++)
        {
            var p=providers[i];
            if(p==null) break;
            if(i-first<planned) row=temp[i-first];
            else inspect(p,ref policy,ref row);
            if(row.Kind!=Pay)
            {
                ++results[row.Kind];
                if(row.Kind==Skip) continue;
                break;
            }
            ref var t=ref stats[row.Slot];
            int m=t.MaxPossibleConsumption.Value.RawValue,n=t.Demand.Value.RawValue;
            if((remaining&~1023)<row.Due) { ++results[Stock]; break; }
            if(max>int.MaxValue-row.Month || need>int.MaxValue-row.Demand ||
               m>int.MaxValue-row.Month || n>int.MaxValue-row.Demand ||
               spent>int.MaxValue-row.Due || pending>int.MaxValue-row.Due) { ++results[Limit]; break; }
            if(!commit(p,ref row,date)) { ++results[Duplicate]; break; }
            t.MaxPossibleConsumption=new PartialQuantity(Fix32.FromRaw(m+row.Month));
            t.Demand=new PartialQuantity(Fix32.FromRaw(n+row.Demand));
            max+=row.Month;
            need+=row.Demand;
            spent+=row.Due;
            pending+=row.Due;
            remaining-=row.Due;
            ++results[Pay];
            if(row.More) ++extra;
        }
        int length=i-first;
        if(hints!=null) hints[first]=length;
        if(planned!=0)
        {
            accepted+=Math.Min(length,planned);
            discarded+=Math.Max(0,planned-length);
        }
        if(length==0) return;
        largest=Math.Max(largest,length);
        ++segments;
        cursor=i-1;
        maximum=new PartialQuantity(Fix32.FromRaw(max));
        monthly=new PartialQuantity(Fix32.FromRaw(need));
        stock=new PartialQuantity(Fix32.FromRaw(remaining));
        used=new PartialQuantity(Fix32.FromRaw(spent));
        unreported=new PartialQuantity(Fix32.FromRaw(pending));
    }
    private static IEnumerable<CodeInstruction> Route(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        int i=c.FindIndex(x=>x.operand is MethodInfo m && m.DeclaringType==typeof(LedgerSweep) && m.Name=="Segment");
        if(i<0) return c;
        c[i]=CodeInstruction.Call(typeof(DailyStripes),nameof(Segment)).MoveLabelsFrom(c[i]);
        return c;
    }
    private static Delegate Bind(Type signature,string name,params string[] fields)
    {
        var shape=AccessTools.Method(signature,"Invoke");
        var f=new DynamicMethod("DailyStripes_"+name,shape.ReturnType,
            shape.GetParameters().Select(p=>p.ParameterType).ToArray(),typeof(DailyStripes),true);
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
        il.Emit(OpCodes.Call,AccessTools.Method(typeof(DailyStripes),name));
        il.Emit(OpCodes.Ret);
        return f.CreateDelegate(signature);
    }
    private static bool Clean(MethodInfo? m)=>m!=null && !(Harmony.GetPatchInfo(m)?.Owners.Count>0);
    private static bool Plain(Type t,string method)=>Clean(AccessTools.Method(t,method));
    private static void Builtins()
    {
        var core=typeof(Manager).Assembly;
        // b640 field-only state getters and constant predicates. No visit
        // to an unrecognized class or external job on a worker.
        foreach(var (name,state) in new[]{
            ("Factory.Transports.StackerTower","get_Status"),
            ("Factory.NuclearReactors.NuclearReactor",""),
            ("Buildings.Waste.WasteSortingPlant","get_CurrentState"),
            ("Buildings.Settlements.Hospital","get_CurrentState"),
            ("Buildings.Settlements.SettlementIspModule",""),
            ("Buildings.Settlements.SettlementServiceModule","get_CurrentState"),
            ("Buildings.ResearchLab.ResearchLab","get_CurrentState"),
            ("Buildings.RainwaterHarvesters.RainwaterHarvester",""),
            ("Buildings.OreSorting.OreSortingPlant","get_CurrentState"),
            ("Buildings.Offices.OfficeBuilding","get_CurrentState"),
            ("Buildings.Farms.Farm","get_CurrentState"),
            ("Bridges.BridgeSegment","")})
        {
            var t=core.GetType("Mafi.Core."+name);
            if(t==null || !typeof(Entity).IsAssignableFrom(t) ||
               !typeof(IMaintainedEntity).IsAssignableFrom(t) || !Plain(t,"get_IsDestroyed") || !Plain(t,"get_IsEnabled") ||
               !Clean(AccessTools.GetDeclaredMethods(t).SingleOrDefault(m=>m.Name.EndsWith("get_IsIdleForMaintenance",StringComparison.Ordinal))) ||
               state.Length!=0 && (!Plain(t,state) || AccessTools.Method(t,state).GetMethodBody()?.GetILAsByteArray()?.Length!=7) ||
               name.EndsWith("StackerTower",StringComparison.Ordinal) && !Plain(t,"isActiveStatus")) continue;
            idleTypes.Add(t);
        }
        var sequence=typeof(VehicleJobsSequence);
        var queue=AccessTools.Field(sequence,"m_jobs").FieldType;
        var vehicle=typeof(Mafi.Core.Entities.Dynamic.Vehicle);
        if(!Clean(AccessTools.GetDeclaredMethods(vehicle).SingleOrDefault(m=>m.Name.EndsWith("get_IsIdleForMaintenance",StringComparison.Ordinal))) ||
           !Plain(vehicle,"get_Jobs") || !Plain(vehicle,"get_IsDriving") || !Plain(vehicle,"get_PfState") ||
           !Plain(sequence,"get_CurrentJob") || !Plain(queue,"get_First") || !Plain(queue,"get_IsEmpty") ||
           !Plain(typeof(Mafi.Core.Vehicles.Excavators.Excavator),"get_State")) return;
        foreach(string name in new[]{"Trucks.Truck","Excavators.Excavator","TreeHarvesters.TreeHarvester","TreePlanters.TreePlanter"})
        {
            var t=core.GetType("Mafi.Core.Vehicles."+name);
            if(t!=null && vehicle.IsAssignableFrom(t) && Plain(t,"get_IsEnabled") && Plain(t,"get_IsDestroyed")) vehicles.Add(t);
        }
        foreach(string name in new[]{"CargoDelivery","CargoPickUp","ChainedNavigation","CleanExcavator","DriveTo",
            "Dumping","Empty","GetUnstuck","Mining","MixedCargoDelivery","NavigateTo","RecoverVehicle",
            "RefuelOtherVehicle","RefuelSelf","Spawn","TreeHarvesterLoadTruck","TreeHarvesting","TreePlanting","Waiting"})
        {
            var t=core.GetType("Mafi.Core.Vehicles.Jobs."+name+"Job");
            if(t!=null && Clean(AccessTools.DeclaredMethod(t,"get_CurrentFuelConsumption"))) simpleJobs.Add(t);
        }
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Manager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        var daily=AccessTools.DeclaredMethod(typeof(Manager),"onNewDay");
        var p=Harmony.GetPatchInfo(daily);
        if(p==null || !p.Transpilers.Any(x=>x.PatchMethod.DeclaringType==typeof(LedgerSweep)) ||
           p.Transpilers.Any(x=>x.PatchMethod.DeclaringType!=typeof(LedgerSweep) &&
              x.PatchMethod.DeclaringType!=typeof(DailyLedger) && x.PatchMethod.DeclaringType!=typeof(EndCompact)) ||
           !Plain(typeof(Provider),"set_Status") || !Plain(typeof(Manager),"setMaintenanceCost") ||
           !Plain(typeof(Manager),"computeBreakdownChance") ||
           !Plain(AccessTools.Inner(typeof(Manager),"Buffer"),"RemoveAsMuchAs")) return;
        Builtins();
        weight=((Fix32)AccessTools.Field(typeof(InfoOverlayAverage),"DAILY_WEIGHT").GetValue(null)!).RawValue;
        threshold=Percent.FromRatio(80,100,false).RawValue;
        rateLimit=(Percent.Hundred*8).RawValue;
        tickLimit=Duration.FromDays(3600).Ticks;
        inspect=(Inspect)Bind(typeof(Inspect),nameof(Check),"&<Status>k__BackingField","&<Costs>k__BackingField",
            "m_isBroken","&m_isBrokenNotif","m_chargedAvgPerMonth","m_chargedAvgDay");
        commit=(Commit)Bind(typeof(Commit),nameof(Write),"&m_chargedAvgPerMonth","&m_chargedAvgDay");
        original=(Original)AccessTools.DeclaredMethod(typeof(LedgerSweep),"Segment").CreateDelegate(typeof(Original));
        h.Patch(daily,transpiler:new HarmonyMethod(typeof(DailyStripes),nameof(Route)){priority=Priority.Last});
        available=1;
    }
}
