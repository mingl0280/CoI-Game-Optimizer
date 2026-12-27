using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Entities;
using Mafi.Core.Factory;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports;
using Mafi.Core.Ports.Io;
using Mafi.Core.Simulation;
using Ports=Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.Core.Ports.Io.IoPortData>;
using Ring=Mafi.Collections.Queueue<Mafi.Core.Factory.Transports.TransportedProductMutable>;

namespace CoISimProfiler;

internal static partial class Flux
{
    // A worker never follows a mutable queue cursor via its API. It loads
    // individual primitive words, bounds checks against the *same* array
    // reference and publishes instructions only. Inputs and live updates
    // invalidate their row for the entire epoch, independent of publication.
    // Game code and every visible write, including sequence allocation,
    // remain on the roster thread. No lock or rendezvous on an entity.
    internal static partial class Islands
    {
        internal const int Travel=1,Transfers=2,Electric=4,One=8,Synchronous=16;
        internal static int Mode;
        internal static long steps,builds,hits,early,late,revoked,empty,free,held,hub,part,offers,opened,packed,gaps,paid,low,read;
        private static long duration,compute,wait,prepare,faults;
        private static Agent[] agents=Array.Empty<Agent>();
        private static readonly AutoResetEvent done=new AutoResetEvent(false);
        private static bool joined;
        private static int left;
        private static Board? active;
        private static Exception? fault;
        internal static string Report()
        {
            double scale=1000d/Stopwatch.Frequency;
            return FormattableString.Invariant($"isl_mode={Mode} isl_steps={steps} isl_build={builds} isl_ready={hits} isl_miss={late} isl_changed={revoked} isl_idle={empty} isl_move={free} isl_stop={held} isl_z={hub} isl_skip={early} isl_z_part={part} isl_offer={offers} isl_sent={opened} isl_pack={packed} isl_gap={gaps} isl_charge={paid} isl_low={low} isl_read={read} isl_build_ms={prepare*scale:F5} isl_wait_ms={wait*scale:F5} isl_total_ms={duration*scale:F5} isl_busy_ms={compute*scale:F5} isl_fault={faults}")+" "+DoorReport();
        }
        internal static void Select(int flags)
        {
            if(active!=null) throw new InvalidOperationException("Island switch during walk");
            if(flags!=0 && agents.Length==0) throw new InvalidOperationException("Missing island workers");
            Mode=flags;
            ResetDoors();
            steps=builds=hits=early=late=revoked=empty=free=held=hub=part=offers=opened=packed=gaps=paid=low=read=0;
            duration=compute=wait=prepare=faults=0;
        }
        internal static void Install(Harmony h)
        {
            if(agents.Length!=0) throw new InvalidOperationException("Island installation already active");
            Require(typeof(Transport).Module.ModuleVersionId==new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") &&
                typeof(Ring).Module.ModuleVersionId==new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"),"island metadata");
            foreach(string m in new[]{"CanConsume","TryConsume","updateNotification","get_NotEnoughPower",
                "get_PowerCharged","set_PowerCharged","get_PowerRequired","set_DidConsumeLastTick"})
                Clean(AccessTools.DeclaredMethod(typeof(ElectricityConsumer),m));
            foreach(string name in new[]{nameof(Board.ReadGate),nameof(Board.Plan),nameof(Board.Commit),
                nameof(Board.Zip),nameof(Board.Close),nameof(Board.Contact),nameof(Board.Drain)})
                h.Patch(Clean(AccessTools.DeclaredMethod(typeof(Board),name)),
                    transpiler:new HarmonyMethod(typeof(Board),nameof(Board.Fields)));
            InstallDoors(h);
            var workers=new Agent[Math.Max(1,Math.Min(3,Environment.ProcessorCount-1))];
            try { for(int i=0;i<workers.Length;++i) workers[i]=new Agent(i); }
            catch { foreach(var w in workers) w?.Stop(); throw; }
            agents=workers;
            Select(0);
        }
        internal static void Stop()
        {
            End();
            foreach(var a in agents) a.Stop();
            agents=Array.Empty<Agent>();
            Select(0);
        }
        internal static void Begin(object state,long start,bool created)
        {
            var job=(Board)state;
            if(created) { ++builds; prepare+=Stopwatch.GetTimestamp()-start; }
            ++steps;
            if(active!=null) throw new InvalidOperationException("Recursive island run");
            active=job;
            job.Start=start;
            job.Flags=Mode;
            job.Lanes=(Mode&One)!=0?1:agents.Length;
            job.Epoch++;
            if(job.Epoch==0)
            {
                Array.Clear(job.Published,0,job.Published.Length);
                Array.Clear(job.Dirty,0,job.Dirty.Length);
                job.Epoch=1;
            }
            joined=false;
            left=job.Lanes;
            for(int i=0;i<job.Lanes;++i) agents[i].Signal.Set();
            if((Mode&Synchronous)!=0) Join();
        }
        private static void Join()
        {
            if(joined) return;
            long start=Stopwatch.GetTimestamp();
            done.WaitOne();
            joined=true;
            wait+=Stopwatch.GetTimestamp()-start;
        }
        internal static void End()
        {
            var job=active;
            if(job==null) return;
            Join();
            duration+=Stopwatch.GetTimestamp()-job.Start;
            active=null;
            if(fault!=null)
            {
                Mode=0;
                ++faults;
                var error=fault;
                fault=null;
                Log.Info("[CSL] Island planning stopped "+error);
            }
        }
        private sealed class Agent
        {
            internal readonly AutoResetEvent Signal=new AutoResetEvent(false);
            private readonly Thread thread;
            private readonly int lane;
            private volatile bool exit;
            internal Agent(int lane)
            {
                this.lane=lane;
                thread=new Thread(Run){IsBackground=true,Name="CSL transport plan "+lane};
                thread.Start();
            }
            internal void Stop()
            {
                exit=true;
                Signal.Set();
                thread.Join();
                Signal.Dispose();
            }
            private void Run()
            {
                for(;;)
                {
                    Signal.WaitOne();
                    if(exit) return;
                    long t=Stopwatch.GetTimestamp();
                    try { Interlocked.Add(ref read,active!.Work(lane)); }
                    catch(Exception ex) { Interlocked.CompareExchange(ref fault,ex,null); }
                    finally
                    {
                        Interlocked.Add(ref compute,Stopwatch.GetTimestamp()-t);
                        if(Interlocked.Decrement(ref left)==0) done.Set();
                    }
                }
            }
        }
    }

    private sealed partial class Map
    {
        private Board? islands;
        internal int Destination(IEntity? owner)=>Find(owner);
        internal void BeginIslands()
        {
            if((Islands.Mode&Islands.Travel)==0 || Events.GetType()!=typeof(SimLoopEvents)) return;
            long mark=Stopwatch.GetTimestamp();
            bool created=islands==null;
            islands??=new Board(this);
            Islands.Begin(islands,mark,created);
            islands.Active=true;
        }
        internal void EndIslands()
        {
            if(islands==null || !islands.Active) return;
            islands.Active=false;
            Islands.End();
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void DirtyIsland(int i)
        {
            var p=islands;
            if(p!=null && p.Active) p.Dirty[i]=p.Epoch;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool ApplyIsland(int i,IEntityWithSimUpdate item)
        {
            var p=islands;
            if(p==null || !p.Active || !(item is Transport || item is MiniZipper)) return false;
            if(!p.Try(i))
            {
                // Fallback calls may mutate before the next row. A receiver
                // dispatched prior to a sender can never remain speculative.
                p.Dirty[i]=p.Epoch;
                return false;
            }
            if(!Invalid && Listening(i)) After(i);
            return true;
        }
    }

    private sealed class Board
    {
        private static readonly AccessTools.FieldRef<Ring,int> Size=Field<Ring,int>("m_count");
        private static readonly AccessTools.FieldRef<Ring,int> Head=Field<Ring,int>("m_head");
        private static readonly AccessTools.FieldRef<Ring,TransportedProductMutable[]> Cells=Field<Ring,TransportedProductMutable[]>("m_array");
        private static readonly AccessTools.FieldRef<Transport,int> Origin=Field<Transport,int>("<ProductsIndexBase>k__BackingField");
        private static readonly AccessTools.FieldRef<Transport,int> Moved=Field<Transport,int>("<MovedStepsTotal>k__BackingField");
        private static readonly AccessTools.FieldRef<Transport,int> Version=Field<Transport,int>("<ProductsStateVersion>k__BackingField");
        private static readonly AccessTools.FieldRef<Transport,int> Gap=Field<Transport,int>("m_firstMovableProduct");
        private static readonly AccessTools.FieldRef<Transport,bool> Moving=Field<Transport,bool>("<IsMoving>k__BackingField");
        private static readonly AccessTools.FieldRef<Transport,bool> Tolerate=Field<Transport,bool>("m_canWorkOnLowPower");
        private static readonly AccessTools.FieldRef<Transport,Option<IElectricityConsumer>> Client=Field<Transport,Option<IElectricityConsumer>>("m_electricityConsumer");
        private static readonly AccessTools.FieldRef<ElectricityConsumer,int> Prior=Field<ElectricityConsumer,int>("m_ticksWithoutPower");
        private static readonly AccessTools.FieldRef<ElectricityConsumer,int> Bucket=Field<ElectricityConsumer,int>("m_consumedInBucket");
        private static readonly AccessTools.FieldRef<ElectricityConsumer,Electricity> Charged=Field<ElectricityConsumer,Electricity>("<PowerCharged>k__BackingField");
        private static readonly AccessTools.FieldRef<ElectricityConsumer,Electricity> Need=Field<ElectricityConsumer,Electricity>("<PowerRequired>k__BackingField");
        private static readonly AccessTools.FieldRef<ElectricityConsumer,bool> Used=Field<ElectricityConsumer,bool>("<DidConsumeLastTick>k__BackingField");
        private static readonly AccessTools.FieldRef<MiniZipper,int> Previous=Field<MiniZipper,int>("m_lastUsedInputPortIndex");
        private static readonly AccessTools.FieldRef<MiniZipper,int> Spare=Field<MiniZipper,int>("m_reservePortIndex");
        private static readonly AccessTools.FieldRef<MiniZipper,Ports> Inlets=Field<MiniZipper,Ports>("m_connectedInputPortsCache");
        private static readonly AccessTools.StructFieldRef<Electricity,int> Watts=AccessTools.StructFieldRefAccess<Electricity,int>("Value");
        private static readonly AccessTools.StructFieldRef<MixedPile,uint> Bits=AccessTools.StructFieldRefAccess<MixedPile,uint>("m_packed");
        private static readonly Send TrySend=(Send)AccessTools.DeclaredMethod(typeof(Transport),"trySendToOutput").CreateDelegate(typeof(Send));
        private delegate bool Send(Transport belt,ref TransportedProductMutable cargo);
        private static readonly Action<Transport> Move=(Action<Transport>)AccessTools.DeclaredMethod(typeof(Transport),"moveAllProducts")
            .CreateDelegate(typeof(Action<Transport>));
        private static readonly Dictionary<string,string> names=new Dictionary<string,string>
        {
            [nameof(Size)]="m_count",[nameof(Head)]="m_head",[nameof(Cells)]="m_array",
            [nameof(Origin)]="<ProductsIndexBase>k__BackingField",[nameof(Moved)]="<MovedStepsTotal>k__BackingField",
            [nameof(Version)]="<ProductsStateVersion>k__BackingField",[nameof(Gap)]="m_firstMovableProduct",
            [nameof(Moving)]="<IsMoving>k__BackingField",[nameof(Packed)]="m_allProductsAreImmediatelyBehindFirstProduct",
            [nameof(Pending)]="m_pendingEndsRefresh",[nameof(Tolerate)]="m_canWorkOnLowPower",[nameof(Client)]="m_electricityConsumer",
            [nameof(Low)]="m_powerLow",[nameof(Count)]="m_productivityCounter",[nameof(Prior)]="m_ticksWithoutPower",
            [nameof(Charged)]="<PowerCharged>k__BackingField",[nameof(Need)]="<PowerRequired>k__BackingField",
            [nameof(Used)]="<DidConsumeLastTick>k__BackingField",[nameof(Bucket)]="m_consumedInBucket",
            [nameof(Previous)]="m_lastUsedInputPortIndex",[nameof(Spare)]="m_reservePortIndex",[nameof(Inlets)]="m_connectedInputPortsCache",
            [nameof(HubPiles)]="m_inputBuffer",[nameof(Times)]="m_inputBufferSteps",[nameof(Total)]="m_quantityInInputBuffer",[nameof(Reserve)]="m_reservePile",[nameof(Stamp)]="m_reserveStep",
            [nameof(Cursor)]="m_lastUsedOutputPortIndex",[nameof(Output)]="m_connectedOutputPortsCache",
            [nameof(Watts)]="Value",[nameof(Bits)]="m_packed",[nameof(Stop)]="m_endStopIndex"
        };
        internal static IEnumerable<CodeInstruction> Fields(IEnumerable<CodeInstruction> instructions)
        {
            var stack=new Stack<FieldInfo>();
            int count=0;
            foreach(var op in instructions)
            {
                if(op.opcode==OpCodes.Ldsfld && op.operand is FieldInfo f &&
                   (f.DeclaringType==typeof(Board) || f.DeclaringType==typeof(Flux)) && names.ContainsKey(f.Name))
                {
                    stack.Push(f); op.opcode=OpCodes.Nop; op.operand=null;
                }
                else if(op.opcode==OpCodes.Callvirt && op.operand is MethodInfo m && m.Name=="Invoke" && m.ReturnType.IsByRef)
                {
                    var source=stack.Pop();
                    var type=m.GetParameters()[0].ParameterType;
                    var field=AccessTools.Field(type.IsByRef?type.GetElementType():type,names[source.Name]);
                    if(m.DeclaringType!=source.FieldType || field==null || field.IsStatic || field.FieldType.MakeByRefType()!=m.ReturnType)
                        throw new NotSupportedException("Island field "+source.Name);
                    op.opcode=OpCodes.Ldflda; op.operand=field;
                    ++count;
                }
                yield return op;
            }
            Require(count!=0 && stack.Count==0,"island bindings");
        }

        private const int Block=7;
        internal enum Kind:byte { None,Idle,Move,Closed,Slide,Seal,Contact,Hub }
        internal struct ActionPlan
        {
            internal Kind Kind;
            internal byte Mask;
            internal int Cursor;
            internal Electricity Charge,Required,After;
        }
        internal struct Line
        {
            internal Transport? Belt;
            internal Ring? Ring;
            internal ElectricityConsumer? Power;
            internal MiniZipper? Hub;
            internal MixedPile[]? Slots;
            internal SimStep[]? Times;
            internal int First,Outputs,Spacing,Limit;
        }
        private struct Edge
        {
            internal int Target;
            internal byte Slot;
        }
        internal int Epoch,Flags,Lanes;
        internal long Start;
        internal bool Active;
        internal readonly int[] Dirty,Published;
        private readonly Map graph;
        private readonly Line[] lines;
        private readonly Edge[] edges;
        private readonly ActionPlan[] plans;
        internal Board(Map g)
        {
            graph=g;
            int n=g.Owners.Length;
            Dirty=new int[n];
            Published=new int[(n+((1<<Block)-1))>>Block];
            lines=new Line[n];
            plans=new ActionPlan[n];
            var links=new List<Edge>(n);
            void Link(IoPortData port)=>links.Add(new Edge{Target=g.Destination(port.ConnectedTo.ValueOrNull),Slot=port.ConnectedPortToken.PortIndex});
            for(int i=0;i<n;++i)
            {
                var e=g.Owners[i];
                ref var line=ref lines[i];
                line.First=links.Count;
                if(e is Transport belt && e.GetType()==typeof(Transport))
                {
                    line.Belt=belt;
                    line.Ring=(Ring)belt.TransportedProducts;
                    line.Spacing=belt.Prototype.ProductSpacingWaypoints;
                    line.Limit=belt.Prototype.MaxQuantityPerTransportedProduct.Value;
                    var p=Client(belt).ValueOrNull;
                    if(p!=null && p.GetType()==typeof(ElectricityConsumer)) line.Power=(ElectricityConsumer)p;
                    var port=Exit(belt);
                    if(port.IsConnected) Link(port);
                }
                else if(e is MiniZipper hub && ReferenceEquals(g.Events,HubClock(hub)))
                {
                    line.Hub=hub;
                    line.Slots=HubPiles(hub);
                    line.Times=Times(hub);
                    var outputs=Output(hub);
                    for(int k=0;k<outputs.Length;++k) Link(outputs[k]);
                }
                line.Outputs=links.Count-line.First;
            }
            edges=links.ToArray();
        }

        internal int Work(int lane)
        {
            int count=0;
            var codes=graph.Program;
            int now=graph.Last;
            for(int block=lane;block<Published.Length;block+=Lanes)
            {
                int end=Math.Min((block+1)<<Block,lines.Length);
                for(int i=block<<Block;i<end;++i)
                {
                    ref var plan=ref plans[i];
                    plan.Kind=Kind.None;
                    if(codes[i]!=Op.Live || (lines[i].Belt==null && lines[i].Hub==null)) continue;
                    ++count;
                    Plan(i,ref lines[i],ref plan,now);
                }
                Volatile.Write(ref Published[block],Epoch);
            }
            return count;
        }

        // True proves rejection. For same-tick slots, unclear timestamps,
        // custom clocks or an invalidated shape, decline the proof.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal bool ReadGate(int j,int now)
        {
            ref var edge=ref edges[j];
            if(edge.Target<0) return false;
            ref var dst=ref lines[edge.Target];
            var b=dst.Belt;
            if(b!=null)
            {
                var q=dst.Ring!;
                int n=Size(q), h=Head(q);
                var cells=Cells(q);
                if(n<=0 || n>cells.Length || (uint)h>=(uint)cells.Length) return false;
                int k=h+(n-1);
                if(k>=cells.Length) k-=cells.Length;
                ref var tail=ref cells[k];
                return tail.TrajectoryIndexRelative+Origin(b)<dst.Spacing && (tail.QuantityAndData&3)>=dst.Limit;
            }
            var z=dst.Hub;
            var slots=dst.Slots;
            var times=dst.Times;
            int p=edge.Slot;
            return z!=null && slots!=null && times!=null && p<slots.Length && p<times.Length &&
                Bits(ref slots[p])!=0 && times[p].Value!=now && Bits(ref Reserve(z))!=0 && Stamp(z).Value!=now;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void Plan(int i,ref Line line,ref ActionPlan p,int now)
        {
            var b=line.Belt;
            if(b==null)
            {
                if((Flags&Islands.Transfers)==0 || line.Outputs==0 || line.Outputs>8 ||
                    Total(line.Hub!).Value<=0) return;
                int mask=0;
                for(int k=0;k<line.Outputs;++k)
                    if(ReadGate(line.First+k,now)) mask|=1<<k;
                if(mask!=0)
                {
                    p.Mask=(byte)mask;
                    p.Kind=Kind.Hub;
                }
                return;
            }
            var q=line.Ring!;
            int n=Size(q);
            if(n==0) { p.Kind=Kind.Idle; return; }
            int first=Head(q);
            var a=Cells(q);
            if(n<0 || n>a.Length || (uint)first>=(uint)a.Length) return;
            var consumer=line.Power;
            if(consumer!=null && (Flags&Islands.Electric)!=0)
            {
                p.Charge=Charged(consumer);
                p.Required=Need(consumer);
                Watts(ref p.After)=unchecked(p.Charge.Value-p.Required.Value);
            }
            int origin=Origin(b),stop=Stop(b);
            if(a[first].TrajectoryIndexRelative+origin<stop)
            {
                p.Kind=Kind.Move;
                return;
            }
            if((Flags&Islands.Transfers)==0) return;
            bool closed=line.Outputs==0 || ReadGate(line.First,now);
            if(!closed)
            {
                // Decide the continuation for a complete transfer. Real
                // receipt and all sequence numbers stay at the cursor.
                int next=first+1;
                if(next==a.Length) next=0;
                p.Mask=(byte)(n>1 && a[next].TrajectoryIndexRelative+origin<stop?1:0);
                p.Kind=Kind.Contact;
                return;
            }
            if(Packed(b)) { p.Kind=Kind.Closed; return; }
            int pos=Gap(b);
            if(pos<1 || pos>=n) pos=1;
            for(;pos<n;++pos)
            {
                int j=first+pos;
                if(j>=a.Length) j-=a.Length;
                if((a[j].QuantityAndData&128)!=0) continue;
                int delta=a[j==0?a.Length-1:j-1].TrajectoryIndexRelative-a[j].TrajectoryIndexRelative-line.Spacing;
                if(delta<=0) return;
                p.Cursor=pos;
                p.Mask=(byte)(delta==1?1:0);
                p.Kind=Kind.Slide;
                return;
            }
            p.Kind=Kind.Seal;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool Try(int i)
        {
            if(Volatile.Read(ref Published[i>>Block])!=Epoch) { ++Islands.late; return false; }
            if(Dirty[i]==Epoch) { ++Islands.revoked; return false; }
            ref var plan=ref plans[i];
            if(plan.Kind==Kind.None) return false;
            ++Islands.hits;
            ref var line=ref lines[i];
            if(plan.Kind==Kind.Hub) return Zip(i,ref line,plan.Mask);
            return Commit(i,ref line,ref plan);
        }

        // Commit starts only when every potentially observable precondition
        // has been validated. A failed check still has a clean stock suffix.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal bool Commit(int i,ref Line line,ref ActionPlan p)
        {
            var b=line.Belt!;
            if(!b.IsEnabled || Pending(b) || b.IsProductsRemovalInProgress || b.RecentlyExitedProduct.HasValue ||
               b.IsTooLongTransportNotificationOn) return false;
            if(p.Kind==Kind.Idle)
            {
                ++Islands.empty;
                Moving(b)=false;
                Count(b).ReportCategoryB();
                return true;
            }
            if((p.Kind==Kind.Closed || p.Kind==Kind.Slide || p.Kind==Kind.Seal) && line.Outputs!=0)
            {
                int dst=edges[line.First].Target;
                if(Dirty[dst]==Epoch && !ReadGate(line.First,graph.Last))
                {
                    ++Islands.revoked;
                    return false;
                }
            }
            var raw=Client(b).ValueOrNull;
            var meter=line.Power;
            bool fast=raw!=null && meter!=null && (Flags&Islands.Electric)!=0 && ReferenceEquals(raw,meter) &&
                p.Charge.Value==Charged(meter).Value && p.Required.Value==Need(meter).Value;
            bool shortage=false;
            if(raw!=null)
            {
                if(!ReferenceEquals(raw,meter)) return false;
                shortage=fast?p.Charge.Value<p.Required.Value:meter!.PowerCharged.Value<meter.PowerRequired.Value;
                if(!Tolerate(b) && (shortage || Prior(meter!)!=0 || meter!.NotEnoughPower)) return false;
                Low(b)=shortage;
                if(shortage) ++Islands.low;
            }
            Moving(b)=false;
            bool moved=false;
            switch(p.Kind)
            {
                case Kind.Move:
                    Dirty[i]=Epoch;
                    if(Origin(b)<32766) ++Origin(b); else Move(b);
                    ++Islands.free;
                    moved=true;
                    break;
                case Kind.Contact:
                    ++Islands.offers;
                    moved=Contact(i,b,line.Ring!,p.Mask!=0);
                    Dirty[i]=Epoch;
                    break;
                case Kind.Slide:
                    Dirty[i]=Epoch;
                    Close(b,line.Ring!,p.Cursor,p.Mask!=0);
                    moved=true;
                    break;
                case Kind.Seal:
                    ++Islands.packed;
                    Packed(b)=true;
                    break;
                default:
                    ++Islands.held;
                    break;
            }
            if(!moved)
            {
                Count(b).ReportCategoryB();
                return true;
            }
            ++Moved(b);
            Moving(b)=true;
            if(!Low(b))
            {
                var current=Client(b).ValueOrNull;
                if(fast && ReferenceEquals(current,meter) && Prior(meter!)==0 && !meter!.NotEnoughPower &&
                   Charged(meter).Value==p.Charge.Value && Need(meter).Value==p.Required.Value &&
                   p.Charge.Value>=p.Required.Value)
                {
                    Charged(meter)=p.After;
                    Used(meter)=true;
                    Bucket(meter)=unchecked(Bucket(meter)+p.Required.Value);
                    ++Islands.paid;
                }
                else current?.TryConsume(false);
            }
            Count(b).ReportCategoryA();
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal bool Contact(int i,Transport b,Ring q,bool advanceAfter)
        {
            ref var front=ref q.GetRefFirst();
            if(TrySend(b,ref front))
            {
                ++Islands.opened;
                q.Dequeue();
                ++Version(b);
                if(graph.Invalid || Dirty[i]==Epoch)
                    advanceAfter=q.Count>0 && q.GetRefFirst().TrajectoryIndexRelative+Origin(b)<Stop(b);
                if(advanceAfter)
                {
                    if(Origin(b)<32766) ++Origin(b); else Move(b);
                }
                --Gap(b);
                return true;
            }
            if(Packed(b)) return false;
            // A refusal after a live callback may still allow the suffix
            // to close a gap. Never replay the already attempted delivery.
            int n=q.Count,pos=Gap(b);
            if(pos<1 || pos>=n) pos=1;
            bool tight=true;
            for(;pos<n;++pos)
            {
                ref var cell=ref q.GetRefAt(pos);
                if(cell.IsImmediatelyBehindNextProduct) continue;
                int diff=q.GetRefAt(pos-1).TrajectoryIndexRelative-cell.TrajectoryIndexRelative-b.Trajectory.TransportProto.ProductSpacingWaypoints;
                if(diff>0) { Close(b,q,pos,diff==1); return true; }
                tight=false;
                if(diff==0) cell.IsImmediatelyBehindNextProduct=true;
            }
            Packed(b)=tight;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void Close(Transport b,Ring q,int cursor,bool touching)
        {
            if(touching)
            {
                ref var cell=ref q.GetRefAt(cursor++);
                ++cell.TrajectoryIndexRelative;
                cell.IsImmediatelyBehindNextProduct=true;
            }
            Gap(b)=cursor;
            if(cursor<q.Count/2)
            {
                for(int j=cursor-1;j>=0;--j) --q.GetRefAt(j).TrajectoryIndexRelative;
                if(Origin(b)<32766) ++Origin(b); else Move(b);
            }
            else for(int j=cursor;j<q.Count;++j) ++q.GetRefAt(j).TrajectoryIndexRelative;
            ++Islands.gaps;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal bool Zip(int i,ref Line line,int mask)
        {
            var z=line.Hub!;
            if(!z.IsEnabled) return false;
            var ports=Output(z);
            int n=ports.Length;
            if(n!=line.Outputs || (uint)Cursor(z)>=(uint)n) return false;
            for(int k=0;k<n;++k)
            {
                if((mask&(1<<k))==0) continue;
                int row=edges[line.First+k].Target;
                if(Dirty[row]==Epoch && !ReadGate(line.First+k,graph.Last)) mask&=~(1<<k);
            }
            if(mask==0) return false;
            ++Islands.hub;
            if(mask==(1<<n)-1)
            {
                ++Islands.early;
                return true;
            }
            ++Islands.part;
            Dirty[i]=Epoch;
            int start=Previous(z),length=Inlets(z).Length,extra=-1;
            for(int k=1;k<=length;++k)
            {
                int idx=(start+k)%length;
                int slot=Inlets(z)[idx].PortIndex;
                if(HubPiles(z)[slot].Quantity.IsZero) continue;
                if(!Drain(z,slot,ref mask)) return true;
                if(Spare(z)==slot)
                {
                    HubPiles(z)[slot]=Reserve(z);
                    Times(z)[slot]=Stamp(z);
                    Reserve(z)=MixedPile.None;
                    Spare(z)=-1;
                    extra=slot;
                }
                Previous(z)=idx;
            }
            if(extra>=0) Drain(z,extra,ref mask);
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal bool Drain(MiniZipper z,int slot,ref int mask)
        {
            ref var cell=ref HubPiles(z)[slot];
            var count=cell.Quantity;
            var pile=cell;
            var outputs=Output(z);
            int n=outputs.Length;
            for(int k=0;k<n;++k)
            {
                int idx=(Cursor(z)+1)%n;
                Cursor(z)=idx;
                if((mask&(1<<idx))!=0) continue;
                var port=outputs[idx];
                if(port.ConnectedTo.ValueOrNull is IEntityWithPortsEarlyExit gate)
                {
                    if(!KnownPure(port.ConnectedTo.ValueOrNull)) mask=0;
                    if(!gate.CouldReceiveFromPortEarlyExit(port.ConnectedPortToken)) continue;
                }
                // A real receipt may immediately change another receiver.
                mask=0;
                MixedPile.SendAsMuchAs(port,ref pile,z.Context.ProductsManager);
                if(pile.IsEmpty) break;
            }
            var sent=count-pile.Quantity;
            if(sent.IsZero) return false;
            Total(z)-=sent;
            cell=pile.IsEmpty?MixedPile.None:pile;
            return pile.IsEmpty;
        }
        private static bool KnownPure(IEntityWithPorts? peer)=>peer?.GetType()==typeof(Transport);
    }
}
