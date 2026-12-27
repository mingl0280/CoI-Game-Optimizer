using System;
using System.Diagnostics;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Products;
using Network=CoISimProfiler.FluxInline;

namespace CoISimProfiler;

internal static partial class Flux
{
    // Keep the world roster as the serialization order. A step is partitioned
    // by non-owned updates. The C++ solver may not cross a single such update
    // until that device has had all its calls answered by ResidentPorts.
    internal static class Resident
    {
        private static readonly AccessTools.FieldRef<EntitiesManager,LystMutableDuringIter<IEntityWithSimUpdate>> Entries=
            Field<EntitiesManager,LystMutableDuringIter<IEntityWithSimUpdate>>("m_entitiesWithSimUpdate");
        private static readonly AccessTools.FieldRef<Transport,IProductsManager> Database=Field<Transport,IProductsManager>("m_productsManager");
        private static Network? lane;
        private static IEntityWithSimUpdate[] owner=Array.Empty<IEntityWithSimUpdate>();
        private static byte[] flags=Array.Empty<byte>();
        private static int[] afterRun=Array.Empty<int>();
        private static int[] nativeCut=Array.Empty<int>();
        private static int options;
        internal const int Runs=1,Journal=2,Lifts=4,LiftGates=8,Compact=16;
        internal const int Prefix=32,Intervals=64,StorageChecks=128,Glide=256;
        internal const int StockGates=512,StockInput=1024,LocalProof=2048;
        private static long audits,spans,realign;
        private static ProductProto[] products=Array.Empty<ProductProto>();
        private static EntitiesManager? world;
        private static bool invalid;
        private static bool usePower;
        private static int previous;
        private static long skips,devices,machine,store,lift,barriers,failed,buildTicks,scanTicks,rangeTicks;
        internal static bool Enabled;
        internal static bool Immediate;
        private static long direct;
        internal static void Reset()
        {
            direct=0;
            Enabled=false;
            Drop();
            usePower=false;
            options=0;
            audits=spans=realign=0;
            FluxCommit.Reset();
            MachineRefusals.Reset();
            skips=devices=machine=store=lift=barriers=failed=buildTicks=scanTicks=rangeTicks=0;
            ResidentPorts.Reset();
        }
        private static void Drop()
        {
            ResidentPorts.End();
            MachineRefusals.Detach();
            lane?.Dispose();
            lane=null;
            owner=Array.Empty<IEntityWithSimUpdate>();
            products=Array.Empty<ProductProto>();
            flags=Array.Empty<byte>();
            afterRun=Array.Empty<int>();
            nativeCut=Array.Empty<int>();
            world=null;
            previous=0;
            invalid=false;
        }

        internal static void Barrier()
        {
            if(!invalid && lane!=null)
            {
                ++barriers;
                invalid=true;
                lane.Invalidate();
                // Every completed range has already been written through.
                // Future port calls must immediately use the managed state.
                ResidentPorts.End();
            }
        }
        internal static void Install(Harmony h,bool power=false,bool refusals=false,int features=0)
        {
            InstallRoster(h,true,features);
            usePower=power;
            options=features;
            FluxInline.Install(h);
            if(refusals) MachineRefusals.Install(h);
            foreach(var token in new[]{0x8395,0x83bc,0x83bd,0x8f48})
            {
                var m=typeof(Transport).Module.ResolveMethod(0x06000000|token)!;
                if(Harmony.GetPatchInfo(m)?.Owners.Count>0)
                    throw new NotSupportedException("Unexpected network edit hook "+m);
                h.Patch(m,prefix:new HarmonyMethod(typeof(Resident),nameof(Edit)));
            }
            Select(true);
            Enabled=true;
        }
        private static void Edit(Entity __instance)
        {
            if(__instance is Transport || __instance is MiniZipper) Barrier();
        }
        internal static string Report()
        {
            if(lane!=null && !invalid && MachineRefusals.Enabled) MachineRefusals.Verify(products);
            double scale=1000d/Stopwatch.Frequency;
            return FormattableString.Invariant($"resident={(Enabled?1:0)} res_power={(usePower?1:0)} res_rows={skips} res_devices={devices} res_machine={machine} res_store={store} res_lift={lift} res_barriers={barriers} res_failed={failed} res_build_ms={buildTicks*scale:F4} res_scan_ms={scanTicks*scale:F4} res_ranges_ms={rangeTicks*scale:F4} ")+
                $"fast_roster={(Immediate?1:0)} fast_count={direct} "+
                MachineRefusals.Report()+" "+
                $"res_features={options} res_audits={audits} res_spans={spans} res_realign={realign} "+
                FluxCommit.Report()+" "+
                ResidentPorts.Report()+" "+(lane?.Report()??"fr_steps=0");
        }
        private static byte Flag(IEntityWithSimUpdate e)
        {
            if(e is Transport || e is MiniZipper) return (byte)(e.IsEnabled?1:2);
            // A lift proof also uses the original row order. A reindex must
            // preserve the relative positions of lifts and owned senders.
            if((options&LiftGates)!=0 && e is Lift) return (byte)(e.IsEnabled?3:4);
            return 0;
        }
        private static bool Current(EntitiesManager manager,IEntityWithSimUpdate[] items,int limit,int now)
        {
            if(lane==null || invalid || !ReferenceEquals(world,manager) || (long)now-previous!=1L) return false;
            if(owner.Length!=limit) return Reindex(items,limit);
            var cache=owner;
            var stamp=flags;
            // Enabled and destruction transitions have synchronous barriers.
            // Always compare actual identities, including shifts at equal count.
            // Periodically audit the much colder object properties as well.
            if((options&Runs)!=0 && (now&31)!=0)
            {
                for(int i=0;i<limit;++i)
                    if(!ReferenceEquals(items[i],cache[i])) return Reindex(items,limit);
                return true;
            }
            ++audits;
            for(int i=0;i<limit;++i)
            {
                var item=items[i];
                if(!ReferenceEquals(item,cache[i]) || item.IsDestroyed ||
                   (stamp[i]!=0 && ((stamp[i]&1)!=0)!=item.IsEnabled)) return false;
            }
            return true;
        }
        // The native graph has no rows for mobile units or other devices.
        // Re-indexing those must not allocate a new copy of every packet.
        // nativeCut[i] is the original exclusive order just past owned row
        // i-1. Use the same order space across any number of such edits.
        private static bool Reindex(IEntityWithSimUpdate[] items,int limit)
        {
            if((options&Runs)==0 || limit<=0) return false;
            var next=new int[limit+1];
            var cut=new int[limit+1];
            var stamp=new byte[limit];
            next[limit]=limit;
            int old=owner.Length-1;
            for(int i=limit-1;i>=0;--i)
            {
                var item=items[i];
                if(item.IsDestroyed) return false;
                next[i]=i;
                if((stamp[i]=Flag(item))==0) continue;
                while(old>=0 && flags[old]==0) --old;
                if(old<0 || !ReferenceEquals(item,owner[old]) || stamp[i]!=flags[old]) return false;
                if(afterRun[old]!=old)
                {
                    next[i]=next[i+1];
                    cut[i+1]=nativeCut[old+1];
                }
                --old;
            }
            while(old>=0 && flags[old]==0) --old;
            if(old>=0) return false;
            if(owner.Length!=limit) owner=new IEntityWithSimUpdate[limit];
            Array.Copy(items,owner,limit);
            afterRun=next; nativeCut=cut; flags=stamp;
            ++realign;
            return true;
        }
        private static void Create(EntitiesManager manager,IEntityWithSimUpdate[] items,int limit)
        {
            Drop();
            var list=Entries(manager);
            if(limit!=list.Count || limit<=0) throw new NotSupportedException("Unstable roster");
            owner=new IEntityWithSimUpdate[limit];
            flags=new byte[limit];
            for(int i=0;i<limit;++i)
            {
                var item=items[i];
                if(item.IsDestroyed || !ReferenceEquals(item,list[i])) throw new NotSupportedException("Changing roster");
                owner[i]=item;
                flags[i]=Flag(item);
                if(products.Length==0 && item is Transport t && Database(t) is ProductsManager managerProducts)
                {
                    var p=managerProducts.SlimIdManager.ManagedProtos;
                    products=new ProductProto[p.Length];
                    for(int j=0;j<p.Length;++j) products[j]=p[j];
                }
            }
            if(products.Length==0) throw new NotSupportedException("No transport product table");
            world=manager;
            lane=new Network(list,products,ResidentPorts.Send,usePower,true,(options&Journal)!=0,
                (options&Lifts)!=0,(options&LiftGates)!=0,(options&Prefix)!=0,(options&Intervals)!=0,
                (options&StorageChecks)!=0,(options&Glide)!=0);
            if((options&LocalProof)!=0) lane.UseLocalProof();
            if((options&Runs)!=0)
            {
                afterRun=new int[limit+1];
                nativeCut=new int[limit+1];
                afterRun[limit]=limit;
                for(int i=limit-1;i>=0;--i)
                {
                    nativeCut[i+1]=i+1;
                    afterRun[i]=flags[i]!=0 && lane.Owns(items[i].Id.Value)?afterRun[i+1]:i;
                }
            }
            if(MachineRefusals.Enabled) lane.Refusals(MachineRefusals.Link);
            ++builds;
        }
        internal static bool Walk(EntitiesManager manager,ref int index,ref int limit,ref IEntityWithSimUpdate[] items)
        {
            if(failed!=0) return false;
            var start=Stopwatch.GetTimestamp();
            int now=Clock(manager).CurrentStep.Value;
            try
            {
                if(!Current(manager,items,limit,now))
                {
                    var before=Stopwatch.GetTimestamp();
                    Create(manager,items,limit);
                    buildTicks+=Stopwatch.GetTimestamp()-before;
                }
                previous=now;
                if(MachineRefusals.Enabled) MachineRefusals.Refresh();
                lane!.Begin(now);
                FluxInline.Exchange.Start(lane,limit);
                FluxInline.Mill.Begin(lane,owner);
                ResidentPorts.Begin(lane,products);
                FluxInline.Columns.Begin(lane,owner);
            }
            catch(Exception e)
            {
                ++failed;
                Drop();
                Log.Info("[CSL] resident declined before dispatch "+e);
                FluxInline.Exchange.Stop();
                return false;
            }
            scanTicks+=Stopwatch.GetTimestamp()-start;
            var net=lane!;
            var saved=owner;
            var skipTo=afterRun;
            bool runs=skipTo.Length>0;
            bool sample=PulseSurvey.Active;
            bool quick=Immediate && !sample && runs && Plant.mode==0;
            bool turn=false;
            busy=true;
            try
            {
                ++steps;
                turn=runs && !invalid &&
                    FluxInline.Turn.Begin(net,index,limit,items,saved,skipTo,nativeCut);
                if(turn && quick && !invalid && FluxInline.Turn.Runway.Enabled)
                    direct+=FluxInline.Turn.Runway.Pump(net,ref index,ref limit,ref items);
                while(++index<limit)
                {
                    if(turn && !invalid)
                    {
                        FluxInline.Turn.Pump(net,ref index,ref limit,ref items);
                        if(index>=limit) break;
                    }
                    int i=index;
                    if(i>=Stream.next) Stream.Advance(i);
                    if(runs && !invalid)
                    {
                        // Deletion adjusts the active iterator's limit. The
                        // next live cursor must then run stock, once only.
                        if(limit!=saved.Length || !ReferenceEquals(items[i],saved[i])) Barrier();
                        else
                        {
                            int next=skipTo[i];
                            if(next!=i)
                            {
                                ++spans;
                                skips+=next-i;
                                // Leave the iterator on the last covered
                                // entry, never on the following device.
                                // A nested deletion may decrement both
                                // fields (including a removal of 'next').
                                index=next-1;
                                long at=sample?Stopwatch.GetTimestamp():0;
                                net.Advance(nativeCut[next]);
                                if(sample) rangeTicks+=Stopwatch.GetTimestamp()-at;
                                if(limit!=saved.Length) Barrier();
                                i=++index;
                                if(i>=limit) break;
                            }
                        }
                    }
                    var item=items[i];
                    if(!runs && !invalid && ((uint)i>=(uint)saved.Length || !ReferenceEquals(item,saved[i]) || item.IsDestroyed))
                    {
                        net.Advance(i);
                        Barrier();
                    }
                    if(!runs && !invalid && flags[i]!=0 && net.Owns(item.Id.Value))
                    {
                        ++skips;
                        continue;
                    }
                    if(!runs && !invalid)
                    {
                        long at=sample?Stopwatch.GetTimestamp():0;
                        net.Advance(i);
                        if(sample) rangeTicks+=Stopwatch.GetTimestamp()-at;
                    }
                    if(item.IsDestroyed)
                    {
                        Log.Error(string.Format("SimStep on destroyed entity '{0}'",item));
                        manager.RemoveAndDestroyEntityNoChecks(item,default);
                        continue;
                    }
                    try
                    {
                        ++devices;
                        // This arm has no speculative plant timeline and
                        // TryLift on FluxInline is the constant false. Share
                        // the checked cursor between dispatch and charging.
                        if(quick && !invalid)
                        {
                            ++direct;
                            FluxInline.Columns.Cursor(i);
                            FluxInline.Exchange.Cursor(i);
                            FluxInline.Mill.Cursor(i);
                            if(item is Machine) ++machine;
                            else if(item is Lift vertical)
                            {
                                ++lift;
                                if(FluxDocks.TryLift(vertical)) continue;
                            }
                            else if(item is Storage depot)
                            {
                                ++store;
                                if(FluxDocks.TryStorage(depot)) continue;
                            }
                            item.SimUpdate();
                            continue;
                        }
                        FluxInline.Exchange.Cursor(i);
                        FluxInline.Mill.Cursor(i);
                        FluxInline.Columns.Cursor(i);
                        if(item is Machine)
                        {
                            ++machine;
                            Plant.Cursor(i);
                        }
                        else if(item is Storage) ++store;
                        else if(item is Lift elevator)
                        {
                            ++lift;
                            if(!invalid && (options&(Lifts|LiftGates))!=0 && net.TryLift(elevator)) continue;
                        }
                        if(PulseSurvey.Dock(item)) continue;
                        if(sample) PulseSurvey.Track(item);
                        else item.SimUpdate();
                    }
                    catch(Exception ex)
                    {
                        ++errors;
                        Barrier();
                        ReportFailure(item,ex);
                    }
                }
                if(!invalid) net.Finish();
            }
            catch(Exception e)
            {
                // A suffix is never rerun after a partial commit.
                ++errors;
                ++failed;
                invalid=true;
                Log.Info("[CSL] resident stopped during dispatch "+e);
                throw;
            }
            finally
            {
                busy=false;
                if(turn) FluxInline.Turn.End(net);
                FluxInline.Columns.Finish();
                FluxInline.Exchange.Stop();
                ResidentPorts.End();
                if(invalid) Drop();
            }
            return true;
        }
    }
}
