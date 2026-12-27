using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Entities;
using Mafi.Core.Maintenance;
using Mafi.Core.Notifications;
using Mafi.Core.Utils;
using Areas=Mafi.Core.Terrain.Designation.TerrainDesignationsManager;
using Manager=Mafi.Core.Maintenance.MaintenanceManager;
using Provider=Mafi.Core.Maintenance.EntityMaintenanceProvider;
using Stats=Mafi.Core.Maintenance.MaintenanceManager.ConsumptionLastTick;
using Tile=Mafi.Tile2iAndIndex;
using Tiles=Mafi.Collections.ReadonlyCollections.ReadOnlyArraySlice<Mafi.Tile2iAndIndex>;

namespace CoISimProfiler;

// Only b640. Layer onto DailyLedger and MaterialWave so their guards,
// counters, fallbacks and any already-authorized prefix remain installed.
internal static class EndCompact
{
    internal const int Charges=1, AreasAndQueue=2;
    private static int available,flags,attempts,accepted,tiles,passed,queued;
    private static int weight,threshold,rateBound,tickBound;
    private static readonly Type recovery=typeof(Areas).Assembly.GetType(
        "Mafi.Core.Terrain.Physics.TerrainDisruptionSimulator",true)!;
    private static readonly AccessTools.StructFieldRef<BitMap,ulong[]> words=
        AccessTools.StructFieldRefAccess<BitMap,ulong[]>("m_data");
    private static Action<Areas,Tile,bool> changed=null!;
    internal static void BeginWindow()=>attempts=accepted=tiles=passed=queued=0;
    internal static void Select(int mask)
    {
        if((uint)mask>3) throw new ArgumentOutOfRangeException(nameof(mask));
        flags=available&mask;
        BeginWindow();
    }
    internal static void Reset()
    {
        available=0;
        Select(0);
    }
    internal static string Report()=>FormattableString.Invariant(
        $"ec_cap={available} ec_mode={flags} ec_calls={attempts} ec_paid={accepted} ec_tiles={tiles} ec_pass={passed} ec_queue={queued}");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Set(ulong[] data,int size,int index)=>
        (uint)index<(uint)size && (data[index>>6]&(1UL<<index))!=0;

    // Work on the original order. On an active origin the game still
    // resolves the four corners and invokes all user callbacks. Re-read
    // the index after each call in case an earlier callback changed it.
    private static bool AreasBatch(Areas owner,Tiles input,ref BitMap map,ref int columns)
    {
        if((flags&AreasAndQueue)==0 || input.Length<8) return false;
        var data=words(ref map);
        int width=columns,size=map.Size;
        tiles+=input.Length;
        for(int pos=0;pos<input.Length;pos++)
        {
            var v=input[pos];
            int i=(v.X>>2)+(v.Y>>2)*width;
            if(!Set(data,size,i) &&
               ((v.X&3)!=0 || !Set(data,size,i-1) && ((v.Y&3)!=0 || !Set(data,size,i-width-1))) &&
               ((v.Y&3)!=0 || !Set(data,size,i-width))) continue;
            ++passed;
            changed(owner,v,true);
            data=words(ref map);
            width=columns;
            size=map.Size;
        }
        return true;
    }

    // The original 64 queues consume only first occurrences. No callback
    // or reordering occurs between the bitmap write and the Add.
    private static bool QueueBatch(Tiles input,ref BitMap seen,ref int total,int current,LystStruct<Tile>[] queues)
    {
        if((flags&AreasAndQueue)==0 || input.Length<8 || (uint)current>=64 || queues.Length!=64) return false;
        int initial=total;
        if(LayerCycle.Enqueue(input,ref seen,ref total,current,queues))
        {
            queued+=total-initial;
            return true;
        }
        var data=words(ref seen);
        for(int pos=0;pos<input.Length;pos++)
        {
            var tile=input[pos];
            int i=tile.IndexRaw;
            if((uint)(i>>6)>=(uint)data.Length)
            {
                seen.SetBitReportChanged(i); // retain native invalid-index log
                continue;
            }
            ref ulong word=ref data[i>>6];
            ulong mask=1UL<<i;
            if((word&mask)!=0) continue;
            word|=mask;
            queues[(current-1-((++total)&7))&63].Add(tile);
        }
        queued+=total-initial;
        return true;
    }

    private static IEnumerable<CodeInstruction> Batch(IEnumerable<CodeInstruction> instructions,
        ILGenerator generator,MethodBase __originalMethod)
    {
        var c=instructions.ToList();
        var original=generator.DefineLabel();
        c[0].labels.Add(original);
        var add=new List<CodeInstruction>();
        bool areas=__originalMethod.DeclaringType==typeof(Areas);
        if(areas) add.Add(new CodeInstruction(OpCodes.Ldarg_0));
        add.Add(new CodeInstruction(OpCodes.Ldarg_1));
        void Field(Type t,string name,bool address=true)
        {
            add.Add(new CodeInstruction(OpCodes.Ldarg_0));
            add.Add(CodeInstruction.LoadField(t,name,address));
        }
        if(areas)
        {
            Field(typeof(Areas),"m_nonTerraformingDesignationsBitmap");
            Field(typeof(Areas),"m_designationBitmapWidth");
        }
        else
        {
            Field(recovery,"m_isTileInQueue");
            Field(recovery,"m_tilesInQueueCount");
            Field(recovery,"m_currentQueueIndex",false);
            Field(recovery,"m_updatesQueue",false);
        }
        add.Add(CodeInstruction.Call(typeof(EndCompact),areas?nameof(AreasBatch):nameof(QueueBatch)));
        add.Add(new CodeInstruction(OpCodes.Brfalse,original));
        add.Add(new CodeInstruction(OpCodes.Ret));
        c.InsertRange(0,add);
        return c;
    }

    // Healthy, fully replenished providers. This proof is independent of
    // prototype, machine and idle state. The original loop has already
    // read IsDestroyed, IsEnabled, Costs, IsIdleForMaintenance and ProtoToken
    // in priority order. No speculative calls to any of those interfaces.
    private static bool Debit(Manager manager,Provider p,ref MaintenanceCosts costs,Fix64 charge,
        ref Stats totals,ref PartialQuantity monthlyMax,ref PartialQuantity monthly,ref PartialQuantity stock,
        ref PartialQuantity used,ref PartialQuantity unreported,ref MaintenanceStatus status,
        ref Fix64 unpaid,ref Fix32 average,ref GameDate priorDay,GameDate date,
        bool wasBroken,ref EntityNotificator notification)
    {
        ++attempts;
        if(wasBroken || status.IsBroken || status.CurrentBreakdownChance!=Percent.Zero ||
           notification.NotificationId.IsValid || date.Value-priorDay.Value>1 ||
           manager.Config is not MaintenanceConfig c || !(p.Entity is Entity entity) || entity.IsDestroyed) return false;
        int full=status.MaintenancePointsMax.Value.RawValue,month=costs.MaintenancePerMonth.Value.RawValue;
        int max=costs.MaxMaintenancePerMonth.Value.RawValue;
        long scaled=charge.RawValue;
        if(full<=0 || full!=status.MaintenancePointsCurrent.Value.RawValue ||
           month<=0 || month>max || max>1<<23 || scaled<=0 || scaled>((long)month<<10) ||
           (ulong)unpaid.RawValue>=1024) return false;
        int extra=costs.ExtraBufferDuration.Ticks,capacity=c.BufferMaxCapacity.Ticks;
        int minimum=c.BaseReplenishPerMonth.Value.RawValue;
        if(extra<0 || capacity<0 || (long)capacity+extra>tickBound ||
           (uint)(minimum-30)>(1<<23)-30 || (uint)c.MaxReplenishSpeed.RawValue>(uint)rateBound ||
           (uint)c.ReliabilityIssuesStartAt.RawValue>(uint)threshold) return false;
        // b640 uses 20 ticks/day, 30 days/month. A single tick is
        // 1.7066 raw Fix32 months. Nested rounding by 20 and 30 cannot
        // change the integer ceiling at any permitted tick.
        int months=(capacity+extra+599)/600;
        long accrued=unpaid.RawValue+scaled/30;
        int due=(int)(accrued>>10);
        // due <= ceil(month/30). The native healthy refill is at least
        // floor((month+30)/30), the charge leaves >= 87.5% (threshold <=
        // 80%), and RemoveAsMuchAs has enough integer stock for all of it.
        if(months*max!=full || due>full/8 || (stock.Value.RawValue&~1023)<due) return false;
        int demand=(int)((scaled+512)>>10);
        var value=new PartialQuantity(Fix32.FromRaw(demand));
        totals.MaxPossibleConsumption+=costs.MaintenancePerMonth;
        totals.Demand+=value;
        monthlyMax+=costs.MaintenancePerMonth;
        monthly+=value;
        unpaid=Fix64.FromRaw(accrued&1023);
        if(due!=0)
        {
            var paid=new PartialQuantity(Fix32.FromRaw(due));
            stock-=paid;
            used+=paid;
            unreported+=paid;
        }
        // The same-day / consecutive-day overlay takes one signed,
        // rounded-away-from-zero step. Gaps use the original decay table.
        int old=average.RawValue;
        long diff=(long)demand-old;
        if(diff!=0)
        {
            int step=(int)((Math.Abs(diff)*weight+1023)>>10);
            average=Fix32.FromRaw(unchecked(old+(diff>0?step:-step)));
        }
        priorDay=date;
        ++accepted;
        return true;
    }

    private static IEnumerable<CodeInstruction> Daily(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        int pos=c.FindIndex(x=>x.operand is MethodInfo m && m.DeclaringType==typeof(DailyLedger) && m.Name=="Full");
        // Harmony may detach the earlier transpiler first during unload.
        // Its absence must leave the unmodified daily loop executable.
        if(pos<0) return c;
        if(pos!=136 || c[120].opcode!=OpCodes.Ldarg_0 || c[146].opcode!=OpCodes.Br ||
           c[135].opcode!=OpCodes.Ldloca || (c[118].operand as MethodInfo)?.Name!="GetRefAt")
            throw new NotSupportedException("Daily ledger path changed");
        var original=generator.DefineLabel();
        c[120].labels.Add(original);
        var add=new List<CodeInstruction>{
            CodeInstruction.LoadField(typeof(EndCompact),nameof(flags)),new CodeInstruction(OpCodes.Ldc_I4_1),
            new CodeInstruction(OpCodes.And),new CodeInstruction(OpCodes.Brfalse,original)
        };
        for(int i=120;i<135;i++) add.Add(c[i].Clone());
        void Field(string name,bool address=true)
        {
            add.Add(c[112].Clone());
            add.Add(CodeInstruction.LoadField(typeof(Provider),name,address));
        }
        Field("<Status>k__BackingField");
        Field("<UnpaidMaintenance>k__BackingField");
        Field("m_chargedAvgPerMonth");
        Field("m_chargedAvgDay");
        add.Add(new CodeInstruction(OpCodes.Ldloc_1));
        Field("m_isBroken",false);
        Field("m_isBrokenNotif");
        add.Add(CodeInstruction.Call(typeof(EndCompact),nameof(Debit)));
        add.Add(new CodeInstruction(OpCodes.Brtrue,c[146].operand));
        c.InsertRange(120,add);
        return c;
    }
    private static bool Layer(MethodInfo m,Type type)
    {
        var p=Harmony.GetPatchInfo(m);
        return p!=null && p.Transpilers.Count==1 && p.Transpilers[0].PatchMethod.DeclaringType==type;
    }
    private static bool Clean(MethodInfo m)=>m!=null && !(Harmony.GetPatchInfo(m)?.Owners.Count>0);
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Manager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        var daily=AccessTools.DeclaredMethod(typeof(Manager),"onNewDay");
        var areas=AccessTools.DeclaredMethod(typeof(Areas),"onMaterialChangedBatch");
        var queue=AccessTools.DeclaredMethod(recovery,"tryQueueNewTileBatch");
        HarmonyMethod Last(string name)=>new HarmonyMethod(typeof(EndCompact),name){priority=Priority.Last};
        if(Layer(daily,typeof(DailyLedger)) && Clean(AccessTools.DeclaredMethod(typeof(Entity),"get_IsDestroyed")) &&
           Clean(AccessTools.DeclaredMethod(typeof(Provider),"SetMaintenanceStatus")) &&
           Clean(AccessTools.DeclaredMethod(typeof(Provider),"RecordChargedTodayForOverlays")) &&
           Clean(AccessTools.DeclaredMethod(typeof(EntityNotificator),"NotifyIff",new[]{typeof(bool),typeof(IEntity)})) &&
           Clean(AccessTools.DeclaredMethod(typeof(InfoOverlayAverage),"StepDailyRate")) &&
           Clean(AccessTools.DeclaredMethod(typeof(InfoOverlayAverage),"stepTowards")))
        {
            weight=((Fix32)AccessTools.Field(typeof(InfoOverlayAverage),"DAILY_WEIGHT").GetValue(null)!).RawValue;
            threshold=Percent.FromRatio(80,100,false).RawValue;
            rateBound=(Percent.Hundred*8).RawValue;
            tickBound=Duration.FromDays(3600).Ticks;
            h.Patch(daily,transpiler:Last(nameof(Daily)));
            available|=Charges;
        }
        if(Layer(areas,typeof(MaterialWave)) && Layer(queue,typeof(MaterialWave)) &&
           Clean(AccessTools.DeclaredMethod(typeof(BitMap),"IsSet")) &&
           Clean(AccessTools.DeclaredMethod(typeof(BitMap),"SetBitReportChanged")))
        {
            changed=(Action<Areas,Tile,bool>)AccessTools.DeclaredMethod(typeof(Areas),"tileChangedInternal")
                .CreateDelegate(typeof(Action<Areas,Tile,bool>));
            h.Patch(areas,transpiler:Last(nameof(Batch)));
            h.Patch(queue,transpiler:Last(nameof(Batch)));
            available|=AreasAndQueue;
        }
    }
}
