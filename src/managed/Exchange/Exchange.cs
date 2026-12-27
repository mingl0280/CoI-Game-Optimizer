using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Simulation;
using Mafi.Core.Entities.Static;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Mafi.Core.Factory.Machines;
using Output=Mafi.Core.Factory.Machines.Machine.MachineOutputBuffer;

namespace CoISimProfiler;

internal sealed partial class FluxInline
{
    // One writer, the original roster cursor. The dense numerical table is
    // shared with native code for one call only. No retained pointers or
    // concurrent access. A changed observation is pushed once, even when
    // several upstream sources contend for the same inlet this step.
    internal static unsafe class Exchange
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct Gate
        {
            public int Kind,Space,Count,Limit,Match,Cap,Accept;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Load
        {
            public int Charge,Cost,Ready,Left;
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Version();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Schedule(Gate* gates,int n,int* list,int m,Load* power,int k,int* dirty,int d);
        private static Schedule solve=null!;
        internal static FluxInline? current;
        internal static int mode;
        internal const int MachinePort=1,LiftPort=2,StoragePort=4,PowerPlan=8;
        private static long calls,read,watts,changes,loads,denied,room,grants,paid,blocked,open,hits,solveTicks;
        private static long machines,lifts,storage,hubsServed;
        private static int cursor;
        internal static readonly AccessTools.FieldRef<Output,IoPortData> Outlet=Field<Output,IoPortData>("m_portFast");
        private static readonly Action<ProductBuffer> Rotate=(Action<ProductBuffer>)AccessTools.DeclaredMethod(typeof(ProductBuffer),"AdvanceMixedMemberRotation").CreateDelegate(typeof(Action<ProductBuffer>));
        private static readonly AccessTools.FieldRef<ElectricityConsumer,int> Without=Field<ElectricityConsumer,int>("m_ticksWithoutPower");
        private static readonly AccessTools.FieldRef<ElectricityConsumer,Electricity> Charge=Field<ElectricityConsumer,Electricity>("<PowerCharged>k__BackingField");
        private static readonly AccessTools.FieldRef<ElectricityConsumer,bool> Spent=Field<ElectricityConsumer,bool>("<DidConsumeLastTick>k__BackingField");
        private static readonly AccessTools.FieldRef<ElectricityConsumer,int> Bucket=Field<ElectricityConsumer,int>("m_consumedInBucket");
        internal static void Install()
        {
            if(typeof(Transport).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
               sizeof(Gate)!=28 || sizeof(Load)!=16 || ResidentLibrary.Bind<Version>("exchange_version")()!=0x43364001)
                throw new NotSupportedException("Unsupported exchange ABI");
            solve=ResidentLibrary.Bind<Schedule>("exchange_dispatch");
            foreach(int id in new[]{0x8941,0x894f,0x938c,0x938d,0x668e,0x6498,0x83b6,0x83b7,0x8acf,0x8ad0,0x8ad2})
            {
                var m=typeof(Transport).Module.ResolveMethod(0x06000000|id)!;
                if(Harmony.GetPatchInfo(m)?.Owners.Count>0) throw new NotSupportedException("Modified exchange dependency "+m);
            }
            Select(0);
        }
        internal static void Select(int flags)
        {
            if(current!=null || (uint)flags>15) throw new InvalidOperationException("Invalid exchange switch");
            mode=flags;
            machines=lifts=storage=hubsServed=0;
            calls=read=watts=changes=loads=denied=room=grants=paid=blocked=open=hits=solveTicks=0;
        }
        internal static string Report()=>FormattableString.Invariant($"ex_mode={mode} ex_calls={calls} ex_offers={read} ex_paid={paid} ex_power={watts} ex_changes={changes} ex_loads={loads} ex_deny={denied} ex_slots={room} ex_grants={grants} ex_blocked={blocked} ex_open={open} ex_hits={hits} ex_solve_ms={solveTicks*1000d/Stopwatch.Frequency:F5} ex_machine={machines} ex_lift={lifts} ex_store={storage} ex_hub={hubsServed}");
        internal static void Run(Gate[] g,int[] diff,int m,Load[] p,int[] dirty,int d)
        {
            fixed(Gate* a=g)
            fixed(int* b=diff)
            fixed(Load* c=p)
            fixed(int* e=dirty)
            {
                if(solve(a,g.Length,b,m,c,p.Length,e,d)!=0) throw new InvalidOperationException("Exchange refused schedule");
            }
        }
        internal static void Start(FluxInline net,int size)
        {
            DeviceGates.Begin(net);
            if(mode==0)
            {
                if(current!=null) throw new InvalidOperationException("Nested gate cursor");
                current=net;
                return;
            }
            if(current!=null) throw new InvalidOperationException("Nested exchange");
            if(net.plan==null) net.plan=new Program(net.nodes.Length,size);
            var t=net.plan;
            if(t.power.Length<size) t.Grow(size);
            if(t.gCount!=0 || t.pCount!=0)
            {
                long begin=Stopwatch.GetTimestamp();
                Run(t.gates,t.delta,t.gCount,t.power,t.dirty,t.pCount);
                solveTicks+=Stopwatch.GetTimestamp()-begin;
                changes+=t.gCount; loads+=t.pCount;
                t.gCount=t.pCount=0;
            }
            ++calls;
            cursor=-1;
            current=net;
        }
        internal static void Stop()=>current=null;
        internal static void Cursor(int at)=>cursor=at;

        internal static bool TryCharge(IElectricityConsumer? supply,bool silent,out bool result)
        {
            result=false;
            if((mode&PowerPlan)==0 || current==null || current.cancelled ||
               !(supply is ElectricityConsumer c) || c.GetType()!=typeof(ElectricityConsumer) ||
               (!silent && (c.NotEnoughPower || Without(c)!=0))) return false;
            var plan=current.plan!;
            int pos=cursor;
            if((uint)pos>=(uint)plan.power.Length) return false;
            ++watts;
            ref var p=ref plan.power[pos];
            ref var charge=ref Charge(c);
            int amount=charge.Value,cost=c.PowerRequired.Value;
            if(p.Ready<1 || p.Charge!=amount || p.Cost!=cost)
            {
                if(p.Ready!=-1) plan.dirty[plan.pCount++]=pos;
                p.Charge=amount;
                p.Cost=cost;
                p.Ready=-1;
                return false;
            }
            // Use the actual consumer *after* all previous callbacks.
            charge=Electricity.FromKw(p.Left);
            Spent(c)=true;
            Bucket(c)=unchecked(Bucket(c)+cost);
            ++paid;
            result=true;
            return true;
        }
        // The predicted answer may originate at another source or port.
        // Validate its whole numerical input against this exact queue state.
        // Only a non-changing gate may bypass the original receiver.
        internal static bool Port(int src,IoPortData port,ProductProto product,int offered,out int moved)
        {
            moved=0;
            var lane=current;
            if((mode&src)==0 || lane==null || !lane.direct || lane.cancelled || offered<=0 ||
               !port.IsConnected || !Plain(product)) return false;
            var target=port.ConnectedTo.ValueOrNull;
            if(target is null || target.IsDestroyed || !product.Type.Matches(port.AllowedProductType)) return false;
            int i=lane.Find(target.Id.Value);
            if(i<0) return false;
            var plan=lane.plan!;
            ref var a=ref plan.gates[i];
            ref var node=ref lane.nodes[i];
            int space=1,count=0,match=1,kind=1,limit=node.Limit;
            if(target is Transport b)
            {
                if(!ReferenceEquals(lane.belts[i],b) || !b.CanReceiveProducts ||
                   !b.Prototype.PortsShape.AllowedProductType.Matches(product.Type)) return false;
                var q=lane.queues[i]!;
                if(q.Count>0)
                {
                    ref var tail=ref q.GetRefAt(q.Count-1);
                    space=tail.TrajectoryIndexRelative+b.ProductsIndexBase>=node.Spacing ? 1 : -1;
                    if(space<0)
                    {
                        count=tail.Quantity.Value;
                        if(tail.SlimId==product.SlimId && !tail.HasMembers) match|=2;
                    }
                    if(!b.Prototype.AllowMixedProducts && q.GetRefFirst().SlimId!=product.SlimId) match=0;
                }
            }
            else if(target is MiniZipper z && ReferenceEquals(lane.hubs[i],z) && z.IsEnabled && z.IsConstructed &&
                    Clock(z)?.GetType()==typeof(SimLoopEvents) && Clock(z).CurrentStep.Value==lane.now.Value)
            {
                int k=port.ConnectedPortToken.PortIndex;
                if(k>=Slots(z).Length) return false;
                bool empty=Slots(z)[k].IsEmpty;
                match=(empty?1:Times(z)[k].Value==lane.now.Value?2:0) |
                    ((Spare(z)==k && ReserveTime(z).Value==lane.now.Value)?4:0) |
                    (Reserve(z).IsEmpty?8:0);
                kind=2;
                limit=Transfer;
            }
            else return false;
            ++read;
            int max=product.MaxQuantityPerTransportedProduct.Value;
            if(a.Kind!=kind || a.Count!=count || a.Space!=space || a.Match!=match || a.Cap!=max || a.Limit!=limit)
            {
                if(a.Accept!=-3) plan.delta[plan.gCount++]=i;
                a.Kind=kind; a.Space=space; a.Count=count; a.Limit=limit;
                a.Match=match; a.Cap=max; a.Accept=-3;
                return false;
            }
            int cap=a.Accept;
            if(cap< -1) return false;
            ++hits;
            if(src==1) ++machines;
            else if(src==2) ++lifts;
            else ++storage;
            if(kind==2) ++hubsServed;
            if(cap<=0)
            {
                if(cap<0) ++blocked;
                else ++denied;
                return true;
            }
            ++open;
            int amount=Math.Min(Transfer,Math.Min(offered,cap));
            moved=lane.ReceivePlain(i,port.ConnectedPortToken.PortIndex,product,amount);
            room+=amount;
            grants+=moved;
            return true;
        }

        private static readonly AccessTools.FieldRef<MiniZipper,ISimLoopEvents> Clock=Field<MiniZipper,ISimLoopEvents>("m_simLoopEvents");
        private static readonly AccessTools.FieldRef<Output,Machine> Owner=Field<Output,Machine>("m_entity");
        internal static readonly AccessTools.FieldRef<Output,LystStruct<IoPortData>> Multi=Field<Output,LystStruct<IoPortData>>("m_portsFast");
        internal static readonly AccessTools.FieldRef<Output,int> Previous=Field<Output,int>("m_prevUsedPort");
        internal static readonly Action<Output,IoPortData> Original=(Action<Output,IoPortData>)((System.Reflection.MethodInfo)typeof(Transport).Module.ResolveMethod(0x0600894f)!).CreateDelegate(typeof(Action<Output,IoPortData>));
        private static readonly Action<Output,bool> Unregister=(Action<Output,bool>)AccessTools.DeclaredMethod(typeof(Output),"UnregisterFromLogistics").CreateDelegate(typeof(Action<Output,bool>));
        internal static bool MachineSend(Output o,int quantity)
        {
            if((mode&MachinePort)==0 || current==null || current.cancelled) return false;
            ref var port=ref Outlet(o);
            if(port.IsValid)
            {
                if(!Send(o,port,quantity)) return false;
            }
            else
            {
                ref var all=ref Multi(o);
                ref int prev=ref Previous(o);
                for(int j=0;j<all.Count && o.Quantity.IsPositive;++j)
                {
                    prev=unchecked(prev+1)%all.Count;
                    var output=all[prev];
                    if(!Send(o,output,o.Quantity.Value)) Original(o,output);
                }
            }
            Rotate(o);
            return true;
        }
        private static bool Send(Output o,IoPortData port,int quantity)
        {
            if(!Port(MachinePort,port,o.Product,quantity,out int take)) return false;
            if(take>0)
            {
                o.RemoveExactly(new Quantity(take));
                if((int)Owner(o).LogisticsOutputMode==0 && o.IsRegisteredToLogistics) Unregister(o,true);
            }
            return true;
        }
    }
    private Program? plan;
    private sealed class Program
    {
        internal readonly Exchange.Gate[] gates;
        internal readonly int[] delta;
        internal Exchange.Load[] power;
        internal int[] dirty;
        internal int gCount,pCount;
        internal Program(int n,int size)
        {
            gates=new Exchange.Gate[n];
            delta=new int[n];
            power=new Exchange.Load[size];
            dirty=new int[size];
        }
        internal void Grow(int size)
        {
            Array.Resize(ref dirty,size);
            Array.Resize(ref power,size);
        }
    }
}
