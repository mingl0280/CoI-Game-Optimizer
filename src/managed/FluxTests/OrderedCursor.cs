using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities;
using Mafi.Core.Factory;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports;
using Mafi.Core.Ports.Io;
using Mafi.Core.Simulation;

namespace CoISimProfiler;

// Optional net48 dispatch. Compiles beside Flux; select this installer OR
// the normal installer. No lazy accounting and no hooks on getters, save
// methods or mod internals. The stock iterator remains live during callbacks.
internal static partial class Flux
{
    internal static partial class Ordered
    {
        private static readonly AccessTools.FieldRef<Map,int[]> Ids=Field<Map,int[]>("ids");
        private static readonly AccessTools.FieldRef<Map,int[]> First=Field<Map,int[]>("first");
        private static readonly AccessTools.FieldRef<Map,Link[]> Incoming=Field<Map,Link[]>("incoming");
        private static readonly AccessTools.FieldRef<Transport,Option<IElectricityConsumer>> Power=
            Field<Transport,Option<IElectricityConsumer>>("m_electricityConsumer");
        private static readonly AccessTools.FieldRef<Transport,bool> Tolerate=Field<Transport,bool>("m_canWorkOnLowPower");
        private static readonly AccessTools.FieldRef<Transport,bool> Moving=Field<Transport,bool>("<IsMoving>k__BackingField");
        private static readonly AccessTools.FieldRef<Transport,int> Moved=Field<Transport,int>("<MovedStepsTotal>k__BackingField");

        private static Track? state;
        private static Func<IEntityWithSimUpdate,IoPortData,bool>? proof;
        private static long visited,skipped,settled,provedT,provedZ;
        private static int wired;
        private static readonly byte[] offsets=BitTable();
        private static byte[] BitTable()
        {
            var tab=new byte[32];
            for(byte i=0;i<32;++i) tab[unchecked((1u<<i)*0x077cb531u)>>27]=i;
            return tab;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int FirstBit(uint bits) => offsets[unchecked((bits&(0u-bits))*0x077cb531u)>>27];

        private sealed partial class Track
        {
            internal readonly Map Graph;
            private readonly int[] ids,first;
            private readonly Link[] edges;
            // One bit per roster slot. 10 = dispatch, 01 = report B,
            // 00 = inert hub. Padding is live so the end sentinel is n.
            private readonly uint[] live,idle;
            private readonly Op[] lane;
            internal readonly byte[]? Devices;
            private readonly int[] parked=new int[5];
            internal int Cursor;

            internal Track(Map g)
            {
                Graph=g;
                ids=Ids(g); first=First(g); edges=Incoming(g);
                int n=g.Program.Length;
                live=new uint[(n+31)>>5];
                idle=new uint[live.Length];
                lane=new Op[n];
                for(int k=0;k<live.Length;++k) live[k]=uint.MaxValue;
                for(int i=0;i<n;++i) Park(i);
                if(flights) SeedMoves();
                if(proof!=null)
                {
                    // Only the topology is stable. Never memoize the reply.
                    Devices=new byte[n];
                    for(int i=0;i<n;++i)
                    {
                        var item=g.Owners[i];
                        if(item is Transport b && b.GetType()==typeof(Transport))
                        {
                            if(Device(Exit(b))) Devices[i]=1;
                        }
                        else if(item is MiniZipper z)
                        {
                            var ports=Output(z);
                            if(!ports.IsEmpty)
                                for(int j=0;j<ports.Length;++j)
                                    if(Device(ports[j])) { Devices[i]=2; break; }
                        }
                    }
                }
                Cursor=n;
            }
            private void Park(int i)
            {
                var op=Graph.Program[i];
                if(op==Op.Live) return;
                int k=i>>5;
                uint bit=1u<<(i&31);
                if(op==Op.FreeBelt || op==Op.FullBelt)
                {
                    // A blocked nonempty powered row must still call
                    // CanConsume and publish m_powerLow in its own turn.
                    if(op==Op.FullBelt && Power((Transport)Graph.Owners[i]).HasValue) return;
                    idle[k]|=bit;
                }
                ++parked[(int)op];
                lane[i]=op;
                live[k]&=~bit;
            }
            internal void Rearm(int now)
            {
                for(int i=now&31;i<lane.Length;i+=32)
                {
                    if(Graph.Program[i]!=Op.Live) continue;
                    if(distance!=null && distance[i]>0) continue;
                    Graph.Arm(i,now);
                    Park(i);
                }
            }
            private static void Credit(Op op)
            {
                switch(op)
                {
                    case Op.FreeBelt: ++freeT; break;
                    case Op.FullBelt: ++fullT; break;
                    case Op.FreeHub: ++freeZ; break;
                    case Op.FullHub: ++fullZ; break;
                }
            }
            internal void Finish()
            {
                // Credit resident rows in O(1). A wake after the cursor was
                // credited immediately. A destroyed plan has a shorter prefix.
                if(Cursor==lane.Length)
                {
                    freeT+=parked[(int)Op.FreeBelt];
                    fullT+=parked[(int)Op.FullBelt];
                    freeZ+=parked[(int)Op.FreeHub];
                    fullZ+=parked[(int)Op.FullHub];
                }
                else for(int i=0;i<Cursor;++i) Credit(lane[i]);
                Cursor=lane.Length;
            }
            private void Activate(int i)
            {
                if(distance!=null && distance[i]>0) { EndMove(i); return; }
                var op=lane[i];
                if(op==Op.Live) return;
                if(i<Cursor && Cursor<lane.Length) Credit(op);
                --parked[(int)op];
                lane[i]=Op.Live;
                uint bit=1u<<(i&31);
                idle[i>>5]&=~bit;
                live[i>>5]|=bit;
            }
            internal void Released(int i)
            {
                for(int a=first[i];a>0;a=edges[a].Next)
                {
                    int source=edges[a].Upstream;
                    if(Graph.Program[source]==Op.Live) Activate(source);
                }
            }
            internal void Write(Entity target)
            {
                int id=target.Id.Value;
                if((uint)id>=(uint)ids.Length) return;
                int i=ids[id]-1;
                if(i<0 || !ReferenceEquals(target,Graph.Owners[i])) return;
                bool watched=Graph.Listening(i);
                Graph.Write(target);
                Activate(i);
                if(watched) Released(i);
            }

            // No callback, offer, editable consumer or mutable reader inside
            // these runs. Commit B (including rollover) before each possible
            // callback. Any exception leaves the iterator on the exact row.
            internal int Next(int start,ref int index,IEntityWithSimUpdate[] items)
            {
                int n=lane.Length;
            restart:
                if(start>=n) return n;
                int k=start>>5;
                uint mask=uint.MaxValue<<(start&31);
                for(;;)
                {
                    uint active=live[k]&mask;
                    uint writes=idle[k]&mask&unchecked((active&(0u-active))-1u);
                    while(writes!=0)
                    {
                        int i=(k<<5)+FirstBit(writes);
                        index=i;
                        var b=(Transport)Graph.Owners[i];
                        if(!ReferenceEquals(items[i],b) || b.IsDestroyed || !b.IsEnabled)
                        {
                            Invalidate();
                            return i;
                        }
                        if(distance!=null && distance[i]!=0)
                        {
                            if(b.IsProductsRemovalInProgress) { EndMove(i); return i; }
                            advance(b);
                            ++advances;
                            if(distance[i]==1) EndMove(i);
                            else --distance[i];
                            if(Graph.Listening(i))
                            {
                                Graph.After(i);
                                if(!Graph.Listening(i))
                                {
                                    // A waiting sender, possibly in this
                                    // very word, can now make a real offer.
                                    Cursor=i;
                                    Released(i);
                                    start=i+1;
                                    goto restart;
                                }
                            }
                        }
                        else
                        {
                            Count(b).ReportCategoryB();
                            ++settled;
                        }
                        writes&=writes-1;
                    }
                    if(active!=0) return (k<<5)+FirstBit(active);
                    if(++k==live.Length) return n;
                    mask=uint.MaxValue;
                }
            }
        }

        // A true result must prove rejection for the present source and
        // destination with no observable checks, diagnostics or mutations.
        // Returning false is always allowed and continues on the game path.
        internal static void ExternalBlocked(Func<IEntityWithSimUpdate,IoPortData,bool>? closed)
        {
            if(!ReferenceEquals(proof,closed)) Invalidate();
            proof=closed;
        }
        private static bool Device(IoPortData port)
        {
            var target=port.ConnectedTo.ValueOrNull;
            return target!=null && !(target is Transport || target is MiniZipper);
        }
        private static bool Refused(IEntityWithSimUpdate source,IoPortData port)
        {
            try { return proof!(source,port); }
            catch(Exception e)
            {
                ++errors;
                ExternalBlocked(null);
                Log.Info("[CSL] Ordered external proof disabled "+e);
                return false;
            }
        }
        private static bool Stopped(Transport b)
        {
            if(!b.IsEnabled || b.IsMoving || Pending(b) || b.RecentlyExitedProduct.HasValue ||
               !Packed(b) || b.IsProductsRemovalInProgress || b.IsTooLongTransportNotificationOn) return false;
            var q=b.TransportedProducts;
            return q.Count>0 && b.ProductsIndexBase+q[0].TrajectoryIndexRelative>=Stop(b);
        }
        private static bool ExternalBelt(Map g,Transport b)
        {
            if(!Stopped(b)) return false;
            var power=Power(b);
            if(!power.HasValue)
            {
                if(!Refused(b,Exit(b))) return false;
                Count(b).ReportCategoryB();
                ++provedT;
                return true;
            }
            // Commit the real power decision first. A provider may free a
            // buffer (or even change the route) during CanConsume. Never call
            // SimUpdate again once this point has been reached.
            bool low=Low(b)=!power.Value.CanConsume(Tolerate(b));
            if(low && !Tolerate(b))
            {
                Count(b).ReportCategoryD();
                return true;
            }
            if(!g.Invalid && Stopped(b) && Refused(b,Exit(b)))
            {
                Count(b).ReportCategoryB();
                ++provedT;
                return true;
            }
            if(move(b))
            {
                ++Moved(b);
                Moving(b)=true;
                if(!Low(b)) Power(b).ValueOrNull?.TryConsume(false);
                Count(b).ReportCategoryA();
            }
            else Count(b).ReportCategoryB();
            return true;
        }
        private static bool ExternalHub(Map g,MiniZipper z)
        {
            if(!z.IsEnabled || Total(z).Value<=0) return false;
            var ports=Output(z);
            if(ports.IsEmpty || (uint)Cursor(z)>=(uint)ports.Length) return false;
            for(int k=0;k<ports.Length;++k)
            {
                var port=ports[k];
                var target=port.ConnectedTo.ValueOrNull;
                if(target==null) return false;
                if(target is MiniZipper h)
                {
                    if(g.Events.GetType()!=typeof(SimLoopEvents) || !ReferenceEquals(g.Events,HubClock(h))) return false;
                    int slot=port.ConnectedPortToken.PortIndex;
                    if((uint)slot>=(uint)Times(h).Length) return false;
                }
                else if(target.GetType()!=typeof(Transport))
                {
                    if(target is Transport || !Refused(z,port)) return false;
                    continue;
                }
                if(((IEntityWithPortsEarlyExit)target).CouldReceiveFromPortEarlyExit(port.ConnectedPortToken)) return false;
            }
            ++provedZ;
            return true;
        }

        private static void Changed(Entity target)
        {
            var s=state;
            if(s==null || s.Graph.Invalid) return;
            s.Write(target);
        }
        private static void PowerChange(Transport __instance) => Changed(__instance);
        private static void Reorder(IEntity __0)
        {
            if(__0 is IEntityWithSimUpdate) Invalidate();
        }
        private static void BeforeManager(int ___m_measurePerfTicksRemaining)
        {
            if(___m_measurePerfTicksRemaining>0) Invalidate();
        }
        // Bind to the concrete insertion points generated by Flux, not a
        // Harmony patch on Map.Write or Map.Release that a JIT could inline.
        private static IEnumerable<CodeInstruction> BindCursor(IEnumerable<CodeInstruction> instructions,MethodBase original)
        {
            bool manager=original.DeclaringType==typeof(EntitiesManager);
            bool belt=original.DeclaringType==typeof(Transport);
            var from=AccessTools.DeclaredMethod(typeof(Flux),manager?nameof(Walk):nameof(Write));
            var to=AccessTools.DeclaredMethod(typeof(Ordered),manager?nameof(Dispatch):nameof(Changed));
            var code=instructions.ToList();
            int count=0;
            foreach(var op in code) if(op.Calls(from)) { op.operand=to; ++count; }
            // On UnpatchAll the original transpiler can disappear first.
            if(count!=0)
            {
                Require(count==(belt?2:1),"ordered cursor sites");
                wired|=manager?1:belt?2:4;
            }
            return code;
        }
        internal static void Install(Harmony h)
        {
            Reset();
            BindAdvance();
            foreach(var m in new[]{
                AccessTools.DeclaredMethod(typeof(ProductivityCounter),"ReportCategoryB"),
                AccessTools.DeclaredMethod(typeof(ProductivityCounter),"saveMonthlyData"),
                AccessTools.DeclaredMethod(typeof(ProductivityCounterHistory),"ReportFullMonth"),
                AccessTools.DeclaredMethod(typeof(ProductivityCounterHistory),"reportYearly")
            }) Clean(m);
            var resize=new[]{"addEntityInternal","removeEntityInternal"}.Select(n=>
                Clean(AccessTools.DeclaredMethod(typeof(EntitiesManager),n))).ToArray();
            var power=Clean(AccessTools.DeclaredMethod(typeof(Transport),"updatePowerConsumption"));
            var roster=AccessTools.DeclaredMethod(typeof(EntitiesManager),"simUpdate");
            var enter=AccessTools.DeclaredMethod(typeof(Transport),"receiveFromPort");
            var accept=AccessTools.DeclaredMethod(typeof(MiniZipper),"Mafi.Core.Ports.IEntityWithPorts.ReceiveAsMuchAsFromPort");
            Flux.Install(h);
            try
            {
                foreach(var call in resize) h.Patch(call,prefix:new HarmonyMethod(typeof(Ordered),nameof(Reorder)));
                h.Patch(power,prefix:new HarmonyMethod(typeof(Ordered),nameof(PowerChange)));
                h.Patch(roster,prefix:new HarmonyMethod(typeof(Ordered),nameof(BeforeManager)));
                wired=0;
                foreach(var call in new[]{enter,accept,roster})
                    h.Patch(call,transpiler:new HarmonyMethod(typeof(Ordered),nameof(BindCursor)){priority=Priority.Last});
                Require(wired==7,"ordered cursor wiring");
            }
            catch
            {
                foreach(var method in h.GetPatchedMethods().ToArray())
                {
                    var info=Harmony.GetPatchInfo(method);
                    if(info==null) continue;
                    foreach(var p in info.Transpilers.Concat(info.Prefixes).Where(p=>p.owner==h.Id &&
                        (p.PatchMethod.DeclaringType==typeof(Ordered) || p.PatchMethod.DeclaringType==typeof(Flux))).ToArray())
                        h.Unpatch(method,p.PatchMethod);
                }
                Reset();
                throw;
            }
        }
        internal static void Select(bool on)
        {
            if(on) Require(wired==7,"ordered cursor installation");
            state=null;
            visited=skipped=settled=provedT=provedZ=0;
            advances=0;
            Flux.Select(on);
        }
        internal static void Reset()
        {
            Select(false);
            proof=null;
            flights=false;
            wired=0;
        }
        internal static string Report() =>
            $"cursor_flight={advances} "+
            $"cursor_live={visited} cursor_skipped={skipped} cursor_idle={settled} cursor_ext_t={provedT} cursor_ext_z={provedZ} "+Flux.Report();

        private static bool Dispatch(EntitiesManager manager,ref int index,ref int limit,ref IEntityWithSimUpdate[] items)
        {
            if(!enabled) return false;
            if(busy || index!=-1 || (uint)limit>(uint)items.Length)
            {
                if(busy) ++nested;
                Invalidate();
                return false;
            }
            Track s;
            Map g;
            try
            {
                var clock=Clock(manager);
                int now=clock.CurrentStep.Value;
                if(map==null || state==null || map.Invalid || !ReferenceEquals(map,state.Graph) ||
                   !ReferenceEquals(map.Manager,manager) || !ReferenceEquals(map.Events,clock) ||
                   map.Owners.Length!=limit || (long)now-map.Last!=1L)
                {
                    ++builds;
                    map=g=new Map(manager,items,limit,now);
                    state=s=new Track(g);
                }
                else
                {
                    g=map;
                    g.Last=now;
                    s=state;
                    s.Rearm(now);
                }
            }
            catch(Exception ex)
            {
                ++errors;
                enabled=false; map=null; state=null;
                Log.Info("[CSL] Ordered cursor disabled before dispatch "+ex);
                return false;
            }
            int n=g.Program.Length;
            var devices=s.Devices;
            bool done=false;
            busy=true;
            try
            {
                ++steps;
                s.Cursor=-1;
                while(true)
                {
                    if(!g.Invalid && limit!=n) Invalidate();
                    int start=index+1;
                    if(g.Invalid) index=start;
                    else
                    {
                        try
                        {
                            index=s.Next(start,ref index,items);
                            s.Cursor=index;
                            skipped+=index-start;
                        }
                        catch(Exception ex)
                        {
                            // This slot has already entered ReportCategoryB.
                            // Report once and continue with the following row.
                            ++errors;
                            s.Cursor=index;
                            skipped+=index-start;
                            Invalidate();
                            ReportFailure(items[index],ex);
                            continue;
                        }
                    }
                    if(index>=limit) break;
                    ++visited;
                    int i=index;
                    var item=items[i];
                    if(item.IsDestroyed)
                    {
                        Invalidate();
                        Log.Error(string.Format("SimStep on destroyed entity '{0}'",item));
                        manager.RemoveAndDestroyEntityNoChecks(item,default);
                        continue;
                    }
                    try
                    {
                        if(!g.Invalid && !ReferenceEquals(item,g.Owners[i])) Invalidate();
                        if(!g.Invalid && g.Program[i]==Op.FullBelt)
                        {
                            var b=(Transport)item;
                            if(b.IsEnabled)
                            {
                                bool watched=g.Listening(i);
                                packedTick(b,g,i);
                                if(watched && !g.Invalid && !g.Listening(i)) s.Released(i);
                                ++fullT;
                                continue;
                            }
                            s.Write(b);
                        }
                        if(g.Invalid || devices==null || devices[i]==0 ||
                            !(devices[i]==1?ExternalBelt(g,(Transport)item):ExternalHub(g,(MiniZipper)item)))
                        {
                            if(PulseSurvey.Active) PulseSurvey.Track(item); else
                            item.SimUpdate();
                        }
                        if(!g.Invalid && g.Listening(i))
                        {
                            g.After(i);
                            if(!g.Listening(i)) s.Released(i);
                        }
                        if(flights && !g.Invalid && item is Transport t && t.IsMoving) s.BeginMove(i,t);
                    }
                    catch(Exception ex)
                    {
                        ++errors;
                        Invalidate();
                        ReportFailure(item,ex);
                    }
                }
                s.Finish();
                done=true;
                return true;
            }
            finally
            {
                if(!done) Invalidate();
                busy=false;
            }
        }
    }
}
