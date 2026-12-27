using System;
using System.Diagnostics;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Maintenance;
using Ring=Mafi.Collections.Queueue<Mafi.Core.Factory.Transports.TransportedProductMutable>;

internal sealed partial class FleetBridge
{
    internal static Func<T,int> Prefetch<T>(params string[] names) where T:class => CompileReads<T>(names);
}

namespace CoISimProfiler
{
internal sealed partial class FluxInline
{
    // Typed projections in real order. A loader can be overtaken or miss a
    // reindex without changing a single gameplay decision. Workers read raw
    // scalars only. The cursor never waits for an individual projection.
    internal static class Columns
    {
        private static readonly Func<Transport,int> line=FleetBridge.Prefetch<Transport>(
            "m_productivityCounter/m_lastMonthCounter","m_powerLow","<ProductsIndexBase>k__BackingField",
            "m_endStopIndex","m_products/m_count");
        private static readonly Func<MiniZipper,int> slot=FleetBridge.Prefetch<MiniZipper>(
            "m_reservePile/m_packed","m_quantityInInputBuffer/Value","m_lastUsedInputPortIndex");
        private static readonly Func<Machine,int> machine=FleetBridge.Prefetch<Machine>(
            "m_recipeResult/DurationDone/Ticks","m_productivityCounter/m_lastMonthCounter","m_lastWorkUtilization/RawValue",
            "m_hasNoNeedToSearchForRecipe","m_recipesFast/<Count>k__BackingField",
            "m_inputBuffers/m_items/@0/<Quantity>k__BackingField/Value","m_inputBuffers/m_items/@1/<Quantity>k__BackingField/Value",
            "m_outputBuffers/m_items/@0/<Quantity>k__BackingField/Value","m_outputBuffers/m_items/@0/m_prevUsedPort",
            "m_outputBuffers/m_items/@1/<Quantity>k__BackingField/Value","m_outputBuffers/m_items/@1/m_prevUsedPort");
        private static readonly Func<Storage,int> warehouse=FleetBridge.Prefetch<Storage>("m_lastUsedPortIndex",
            "<Buffer>k__BackingField/Value/<Quantity>k__BackingField/Value","m_transferLimitUsed/Value",
            "m_receivedFromPortsLastUpdate/Value","m_consumePowerFor/Ticks");
        private static readonly Func<Lift,int> elevator=FleetBridge.Prefetch<Lift>(
            "m_consumePowerFor/Ticks","m_delay/Ticks","m_outputBuffer/m_count","m_pendingInput/m_packed",
            "<QuantityInOutputBuffer>k__BackingField/Value");
        private static readonly Func<ElectricityConsumer,int> meter=FleetBridge.Prefetch<ElectricityConsumer>(
            "<PowerCharged>k__BackingField/Value","<PowerRequired>k__BackingField/Value","m_consumedInBucket");
        private static readonly AccessTools.FieldRef<Machine,Option<IElectricityConsumer>> Load=Field<Machine,Option<IElectricityConsumer>>("m_electricityConsumer");
        private static readonly AccessTools.FieldRef<Storage,Option<IElectricityConsumer>> StoreLoad=Field<Storage,Option<IElectricityConsumer>>("m_electricityConsumer");
        private static readonly AccessTools.FieldRef<Lift,IElectricityConsumer> LiftLoad=Field<Lift,IElectricityConsumer>("m_electricityConsumer");
        // The extra columns are best-effort raw scalar reads. A moved or
        // unlinked target is harmless: no worker decision reaches the sim.
        private static readonly Func<Machine,int> supply=FleetBridge.Prefetch<Machine>(
            "<IsEnabled>k__BackingField","m_inputBuffers/<Count>k__BackingField",
            "m_inputBuffers/m_items/@0/<Quantity>k__BackingField/Value","m_inputBuffers/m_items/@0/MinCapacity/Value",
            "m_inputBuffers/m_items/@1/<Quantity>k__BackingField/Value","m_inputBuffers/m_items/@1/MinCapacity/Value",
            "m_inputBuffers/m_items/@2/<Quantity>k__BackingField/Value");
        private static readonly Func<Machine,int> engine=FleetBridge.Prefetch<Machine>(
            "<IsEnabled>k__BackingField","<CurrentState>k__BackingField","<IsBoosted>k__BackingField",
            "m_speedFactorSecondary/RawValue","m_assignedRecipesCount",
            "m_needsTransportNotif/<NotificationId>k__BackingField/Value",
            "m_noRecipeSelectedNotif/<NotificationId>k__BackingField/Value",
            "m_outputBuffers/m_items/@0/m_memberRotation","m_outputBuffers/m_items/@1/m_memberRotation");
        private static readonly Func<EntityMaintenanceProvider,int> repair=
            FleetBridge.Prefetch<EntityMaintenanceProvider>("<Status>k__BackingField/IsBroken");
        private static readonly AccessTools.FieldRef<Machine,IEntityMaintenanceProvider> Maint=
            Field<Machine,IEntityMaintenanceProvider>("<Maintenance>k__BackingField");
        private static readonly Func<Lift,int> liftGate=FleetBridge.Prefetch<Lift>(
            "<IsEnabled>k__BackingField","m_isMissingPower","m_outputBuffer/m_head","m_animationSpeed/RawValue");
        private static readonly Func<Storage,int> stockGate=FleetBridge.Prefetch<Storage>(
            "<IsEnabled>k__BackingField","m_failedToConsumePower",
            "m_supplyToHighNotif/<NotificationId>k__BackingField/Value",
            "m_supplyToLowNotif/<NotificationId>k__BackingField/Value");
        private static int[] physical=Array.Empty<int>();
        private static bool stride;
        internal static void Position(int index)
        {
            if(stride && (index&31)==0 && (uint)index<(uint)physical.Length)
                Cursor(physical[index]);
        }

        private struct Entry
        {
            internal int At;
            internal Transport? Belt;
            internal MiniZipper? Hub;
            internal Machine? Work;
            internal Storage? Depot;
            internal Lift? Hoist;
            internal ElectricityConsumer? Power;
            internal EntityMaintenanceProvider? Health;
        }
        private sealed class Loader
        {
            internal Entry[] Rows=Array.Empty<Entry>();
            internal int Size;
            internal readonly AutoResetEvent Work=new AutoResetEvent(false),Done=new AutoResetEvent(false);
            private readonly Thread thread;
            private readonly int id;
            internal volatile bool Terminate;
            internal volatile int Ignore;
            internal long Loaded,Missed,Timeouts,Errors;
            internal Loader(int lane)
            {
                id=lane;
                thread=new Thread(Run){Name="CSL live column "+lane,IsBackground=true};
                thread.Start();
            }
            internal void Stop()
            {
                Terminate=true;
                Work.Set();
                thread.Join();
                Work.Dispose();
                Done.Dispose();
            }
            internal void Add(Entry e)
            {
                if(Size==Rows.Length) Array.Resize(ref Rows,Math.Max(512,Size*2));
                Rows[Size++]=e;
            }
            private void Run()
            {
                while(true)
                {
                    Work.WaitOne();
                    if(Terminate) return;
                    try { Project(); }
                    catch { ++Errors; }
                    finally { Done.Set(); }
                }
            }
            private void Project()
            {
                long start=Stopwatch.GetTimestamp();
                int total=Size,i=0,reads=0,busy=0,value=0;
                var rows=Rows;
                while(i<total && !end)
                {
                    int next=position;
                    int through=next+span;
                    if(rows[i].At>=through)
                    {
                        Thread.SpinWait(48);
                        if((++busy&255)==0)
                        {
                            if(Stopwatch.GetTimestamp()-start>Stopwatch.Frequency/8){ ++Timeouts; break; }
                            Thread.Yield();
                        }
                        continue;
                    }
                    while(i<total && rows[i].At<next) ++i;
                    while(i<total && rows[i].At<through)
                    {
                        ref var r=ref rows[i++];
                        if(id==3)
                        {
                            if(r.Work!=null) value^=supply(r.Work);
                            else if(r.Hoist!=null) value^=elevator(r.Hoist);
                            else if(r.Depot!=null) value^=warehouse(r.Depot);
                            ++reads;
                            continue;
                        }
                        if(id==4)
                        {
                            if(r.Work!=null) value^=engine(r.Work);
                            else if(r.Hoist!=null) value^=liftGate(r.Hoist);
                            else if(r.Depot!=null) value^=stockGate(r.Depot);
                            if(r.Health!=null) value^=repair(r.Health);
                            if(r.Power!=null) value^=meter(r.Power);
                            ++reads;
                            continue;
                        }
                        if(r.Belt is Transport b)
                        {
                            value^=line(b);
                            var q=queuesForRead(b);
                            if(q!=null)
                            {
                                var a=Volatile.Read(ref Cells(q));
                                int h=Volatile.Read(ref Head(q));
                                if(a!=null && (uint)h<(uint)a.Length) value^=a[h].TrajectoryIndexRelative;
                            }
                        }
                        else if(r.Hub is MiniZipper z)
                        {
                            value^=slot(z);
                            var a=Volatile.Read(ref Slots(z));
                            if(a!=null && a.Length>0) value^=(int)pile(ref a[0]);
                        }
                        else if(r.Work is Machine m) value^=machine(m);
                        else if(r.Hoist is Lift l) value^=elevator(l);
                        else if(r.Depot is Storage s) value^=warehouse(s);
                        if(r.Power is ElectricityConsumer c) value^=meter(c);
                        ++reads;
                    }
                }
                Ignore=value;
                Loaded+=reads;
                Missed+=total-reads;
            }
        }
        private static readonly AccessTools.FieldRef<Transport,Ring> queuesForRead=Field<Transport,Ring>("m_products");
        private static readonly AccessTools.StructFieldRef<MixedPile,uint> pile=AccessTools.StructFieldRefAccess<MixedPile,uint>("m_packed");
        private static Loader[] lanes=Array.Empty<Loader>();
        private static volatile int position;
        private static volatile bool end;
        private static int mode,span,steps,rebuilds;
        private static long built,joined;
        private static bool active;
        private static FluxInline? source;
        private static IEntityWithSimUpdate[]? snapshot;
        private static int channel;
        internal static void Start()
        {
            if(lanes.Length!=0 || queuesForRead==null || machine==null || line==null || slot==null ||
                warehouse==null || elevator==null || meter==null) throw new InvalidOperationException("Column layout");
            var pool=new Loader[5];
            try { for(int i=0;i<pool.Length;i++) pool[i]=new Loader(i); }
            catch { foreach(var x in pool) x?.Stop(); throw; }
            lanes=pool;
            Select(0);
        }
        internal static void Stop()
        {
            Finish();
            foreach(var l in lanes) l.Stop();
            lanes=Array.Empty<Loader>();
            Select(0);
        }
        internal static void Select(int flags)
        {
            if(active || (uint)flags>31) throw new InvalidOperationException("Active column");
            stride=(flags&8)!=0;
            physical=Array.Empty<int>();
            mode=flags;
            span=(flags&4)!=0?448:96;
            source=null; snapshot=null;
            built=joined=steps=rebuilds=channel=0;
            foreach(var l in lanes)
            {
                Array.Clear(l.Rows,0,l.Size); l.Size=0;
                l.Loaded=l.Missed=l.Timeouts=l.Errors=0;
            }
        }
        private static void Map(FluxInline net,IEntityWithSimUpdate[] ordered)
        {
            long begin=Stopwatch.GetTimestamp();
            foreach(var l in lanes) { Array.Clear(l.Rows,0,l.Size); l.Size=0; }
            if(stride && net.nodes!=null && physical.Length!=net.nodes.Length) physical=new int[net.nodes.Length];
            for(int i=0;i<ordered.Length;++i)
            {
                var item=ordered[i];
                var row=new Entry{At=i};
                IElectricityConsumer? p=null;
                int lane=2;
                if(item is Transport b) { lane=0; row.Belt=b; p=Power(b).ValueOrNull; }
                else if(item is MiniZipper z) { lane=1; row.Hub=z; }
                else if(item is Lift h) { row.Hoist=h; p=LiftLoad(h); }
                else if(item is Storage s) { row.Depot=s; p=StoreLoad(s).ValueOrNull; }
                else if(item is Machine m) { row.Work=m; p=Load(m).ValueOrNull; }
                else continue;
                row.Power=p as ElectricityConsumer;
                if(lane==2 && (channel&16)!=0)
                {
                    if(row.Work!=null) row.Health=Maint(row.Work) as EntityMaintenanceProvider;
                    lanes[4].Add(row);
                    row.Power=null;
                }
                if(lane!=2 && stride && physical.Length>0)
                {
                    int index=net.Find(item.Id.Value);
                    if((uint)index<(uint)physical.Length)
                    {
                        physical[index]=i;
                        ref var n=ref net.nodes![index];
                        for(int j=n.Start;j<n.Past;j++)
                        {
                            ref var edge=ref net.exits[j];
                            if(edge.To>=0) continue;
                            var t=edge.Data.ConnectedTo.ValueOrNull;
                            if(t is Machine target) lanes[3].Add(new Entry{At=i,Work=target});
                            else if(t is Storage s2) lanes[3].Add(new Entry{At=i,Depot=s2});
                            else if(t is Lift l2) lanes[3].Add(new Entry{At=i,Hoist=l2});
                        }
                    }
                }
                if((channel&(1<<lane))!=0) lanes[lane].Add(row);
            }
            source=net; snapshot=ordered;
            ++rebuilds;
            built+=Stopwatch.GetTimestamp()-begin;
        }
        internal static void Begin(FluxInline net,IEntityWithSimUpdate[] ordered)
        {
            if((mode&3)==0) return;
            if(active) throw new InvalidOperationException("Nested column");
            channel=((mode&1)!=0?3:0)|((mode&2)!=0?4:0);
            channel|=mode&24;
            if(!ReferenceEquals(source,net) || !ReferenceEquals(snapshot,ordered) || (steps&255)==0) Map(net,ordered);
            ++steps;
            end=false; active=true; position=0;
            for(int k=0;k<lanes.Length;k++) if((channel&(1<<k))!=0) lanes[k].Work.Set();
        }
        internal static void Cursor(int i)
        {
            if(active && i-position>=16) position=i;
        }
        internal static void Finish()
        {
            if(!active) return;
            long start=Stopwatch.GetTimestamp();
            end=true;
            for(int k=0;k<lanes.Length;k++) if((channel&(1<<k))!=0) lanes[k].Done.WaitOne();
            active=false;
            joined+=Stopwatch.GetTimestamp()-start;
        }
        internal static string Report()
        {
            long Get(int k)=>k<lanes.Length?lanes[k].Loaded:0;
            long missed=0,late=0,errors=0;
            foreach(var l in lanes) { missed+=l.Missed; late+=l.Timeouts; errors+=l.Errors; }
            return FormattableString.Invariant($"col_mode={mode} col_steps={steps} col_t={Get(0)} col_z={Get(1)} col_d={Get(2)} col_miss={missed} col_timeout={late} col_fault={errors} col_maps={rebuilds} col_build_ms={built*1000d/Stopwatch.Frequency:F4} col_join_ms={joined*1000d/Stopwatch.Frequency:F4} col_dest={Get(3)} col_engine={Get(4)}");
        }
    }
}
}
