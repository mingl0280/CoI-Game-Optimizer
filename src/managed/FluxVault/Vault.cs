using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Reflection;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities.Static;
using Mafi.Core;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Simulation;
using Hoist=Mafi.Collections.Queueue<Mafi.Core.Factory.Zippers.ZipBuffProduct>;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Mafi.Core.Prototypes;
using Input=Mafi.Core.Factory.Machines.Machine.MachineInputBuffer;
using Output=Mafi.Core.Factory.Machines.Machine.MachineOutputBuffer;

namespace CoISimProfiler;
internal sealed partial class FluxInline
{
    internal static unsafe partial class Turn
    {
        // Every CLR reference is an equality token, never a native base.
        // A non-empty path validates its list, slot, product, destination
        // and owner again at that physical cursor before reserving power.
        private static class Cargo
        {
            internal static bool Connection(IoPortData port,ProductProto product)
            {
                var peer=port.ConnectedTo.ValueOrNull;
                return peer is MiniZipper || peer is Transport target && target.Prototype?.PortsShape!=null &&
                    target.Prototype.PortsShape.AllowedProductType.Matches(product.Type);
            }
            internal const int OutletSize=20,HeaderSize=8,InputSize=11;
            internal static readonly AccessTools.FieldRef<Machine,LystStruct<Output>> Out=Field<Machine,LystStruct<Output>>("m_outputBuffers");
            internal static readonly AccessTools.FieldRef<Machine,LystStruct<Input>> In=Field<Machine,LystStruct<Input>>("m_inputBuffers");
            internal static readonly AccessTools.FieldRef<Output,Machine> Seller=Field<Output,Machine>("m_entity");
            internal static readonly AccessTools.FieldRef<Input,Machine> Buyer=Field<Input,Machine>("m_entity");
            internal static readonly AccessTools.FieldRef<Output,IoPortData> Port=Field<Output,IoPortData>("m_portFast");
            internal static readonly AccessTools.FieldRef<Output,ProductStats> Balance=Field<Output,ProductStats>("m_productStats");
            internal static readonly Read<Output> Product=Compile<Output>("0:i:<Quantity>k__BackingField/Value",
                "1:r:<Product>k__BackingField","2:b:<IsDestroyed>k__BackingField","3:r:m_productStats",
                "7:b:m_autoUpdateCapacity","8:r:m_entity","10:b:<IsRegisteredToLogistics>k__BackingField",
                "11:r:m_portFast/AllowedProductType/m_protoType","13:c:m_portFast/Name");
            internal static readonly Read<ProductStats> Ledger=Compile<ProductStats>(
                "5:q:<StoredAvailableQuantity>k__BackingField/Value","6:q:<StorageCapacity>k__BackingField/Value");
            internal static readonly Read<Machine> Result=Compile<Machine>("15:b:m_allConnectedOutputsBuffersEmpty","16:b:m_hasNoNeedToSearchForRecipe");
            internal static readonly Read<Output> Inactive=Compile<Output>("5:i:MinCapacity/Value","6:b:<IsAnyPortConnected>k__BackingField");
            internal static readonly Read<Machine> List=Compile<Machine>("0:b:<IsEnabled>k__BackingField","1:b:<IsDestroyed>k__BackingField",
                "2:b:m_hasNoNeedToSearchForRecipe","3:i:m_inputBuffers/<Count>k__BackingField","4:r:m_inputBuffers/m_items");
            internal static readonly Read<Input> Item=Compile<Input>("0:i:<Quantity>k__BackingField/Value","1:i:<Capacity>k__BackingField/Value",
                "2:i:MinCapacity/Value","3:b:<IsDestroyed>k__BackingField","4:r:<Product>k__BackingField",
                "5:b:m_isRegisteredToLogistics","6:r:m_entity");
            internal static readonly FieldInfo Accounts=AccessTools.Field(Payment.StockType!,"m_productStats");
            internal static readonly Read<LogisticsBuffer> Stock=CompileAs<LogisticsBuffer>(Payment.StockType!,0,
                "0:i:<Quantity>k__BackingField/Value","1:r:<Product>k__BackingField","2:b:<IsDestroyed>k__BackingField","3:r:m_productStats");
            internal static bool Allowed(params int[] tokens)
            {
                var module=typeof(Machine).Module;
                if(module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b")) return false;
                foreach(int token in tokens)
                {
                    var patch=Harmony.GetPatchInfo(module.ResolveMethod(0x06000000|token)!);
                    if(patch==null || patch.Owners.Count==0) continue;
                    // The b640 harness patches Machine.sendOutputs itself.
                    // Its own replacement dispatches the same ordered
                    // single-port attempts after checking stock. No foreign
                    // prefix, postfix, transpiler or finalizer is admitted.
                    if(token==0x88ed && patch.Transpilers.Count==1 &&
                       patch.Postfixes.Count+patch.Prefixes.Count+patch.Finalizers.Count==0)
                    {
                        var t=patch.Transpilers[0].PatchMethod;
                        if(t.DeclaringType==typeof(Cargo).Assembly.GetType("CoISimProfiler.FactoryDrive") &&
                           t.Name=="BindOutputs") continue;
                    }
                    if((token==0x80ed || token==0x8663 || token==0x80f9 || token==0x8667) &&
                       patch.Transpilers.Count==1 && patch.Postfixes.Count+patch.Prefixes.Count+patch.Finalizers.Count==0)
                    {
                        var t=patch.Transpilers[0].PatchMethod;
                        if(t.DeclaringType==typeof(Cargo).Assembly.GetType("CoISimProfiler.DeviceSchedule") &&
                           t.Name==(token==0x80ed || token==0x8663?"BindPower":"Rewrite")) continue;
                    }
                    if(patch.Transpilers.Count+patch.Postfixes.Count+patch.Finalizers.Count!=0) return false;
                    foreach(var prefix in patch.Prefixes)
                    {
                        var m=prefix.PatchMethod;
                        if(token==0x88eb && m.DeclaringType==typeof(UnifiedMachineInput) && m.Name=="Receive") continue;
                        if(m.DeclaringType==typeof(MachineRefusals) && m.Name=="Change" && token>=0x936e && token<=0x939a) continue;
                        return false;
                    }
                }
                return true;
            }
        }
        private static class Elevators
        {
            private static readonly string Value=Array.Find(typeof(IoPortData?).GetFields(BindingFlags.NonPublic|BindingFlags.Instance),
                f=>f.FieldType==typeof(IoPortData))!.Name;
            internal static readonly int Duration=((Duration)AccessTools.Field(typeof(Lift),"CONSUME_POWER_FOR").GetValue(null)!).Ticks;
            internal static readonly Read<Lift> Info=Compile<Lift>("0:i:m_delay/Ticks","1:r:m_pendingInput/Product",
                "3:c:m_outputPort/"+Value+"/Name","5:r:m_outputPort/"+Value+"/AllowedProductType/m_protoType");
            internal static readonly Read<Hoist> Queue=Compile<Hoist>("7:r:m_array","9:i:m_head","10:i:m_tail");
            internal static readonly Read<SimLoopEvents> Clock=Compile<SimLoopEvents>("14:i:<CurrentStep>k__BackingField/Value");
            internal static readonly Read<ZipBuffProduct[]> First=Compile<ZipBuffProduct[]>("0:r:Pile/Product","1:u:Pile/m_packed",
                "2:i:EnqueuedAtStep/Value");
            internal static readonly AccessTools.FieldRef<Hoist,ZipBuffProduct[]> Items=Field<Hoist,ZipBuffProduct[]>("m_array");
            internal static readonly AccessTools.FieldRef<Lift,MixedPile> Pending=Field<Lift,MixedPile>("m_pendingInput");
        }
        private sealed partial class Table
        {
            private bool BindElevator(Lift lift,int i,IntPtr* plan)
            {
                var dock=(IntPtr*)State->Rows[i].Data;
                if(State->Rows[i].End!=Valve.Marker || dock[15]==IntPtr.Zero ||
                   !(A.Clock(lift) is SimLoopEvents clock) ||
                   !(A.Port(lift) is IoPortData port) || !port.IsValid || !port.IsConnected ||
                   !(port.ConnectedTo.ValueOrNull is Transport || port.ConnectedTo.ValueOrNull is MiniZipper)) return false;
                var queue=A.Buffer(lift);
                var array=Elevators.Items(queue);
                if(array==null || array.Length==0 || array.Length>256 || Elevators.Duration<=0) return false;
                Pin(array);
                Elevators.Info(lift,plan); Elevators.Clock(clock,plan); Elevators.Queue(queue,plan);
                plan[2]=(IntPtr)Elevators.Duration;
                plan[4]=(IntPtr)(int)port.Name;
                plan[6]=*(IntPtr*)plan[5];
                plan[8]=*(IntPtr*)plan[7];
                var cells=Block<IntPtr>(3*array.Length);
                plan[11]=(IntPtr)cells;
                plan[12]=(IntPtr)array.Length;
                Elevators.First(array,cells);
                if(array.Length>1)
                {
                    int stride=checked((int)((long)ArrayAt<ZipBuffProduct>.At(array,1)-(long)ArrayAt<ZipBuffProduct>.At(array,0)));
                    if(stride<16 || stride>96) return false;
                    for(int j=1;j<array.Length;++j)
                        for(int k=0;k<3;++k) cells[3*j+k]=cells[k]+stride*j;
                }
                var accepted=Block<byte>(Lane.db.Length);
                for(int j=0;j<Lane.db.Length;++j)
                {
                    var proto=Lane.db[j];
                    if(Board->Proto[j].Ok!=0 && ProductOK(proto) && proto.MaxQuantityPerTransportedProduct.Value>0 &&
                       proto.Type.Matches(port.AllowedProductType) && Cargo.Connection(port,proto))
                        accepted[j]=1;
                }
                plan[13]=(IntPtr)accepted;
                return true;
            }
            internal void ApplyLifts()
            {
                var table=(IntPtr*)Plan->Outlets;
                int next=Plan->First;
                while(next!=0)
                {
                    int row=next-1;
                    var lift=(Lift)Owner[row];
                    var queue=A.Buffer(lift);
                    var cmd=(IntPtr*)table[row];
                    for(int i=(int)cmd[19];i>0;--i) queue.Dequeue();
                    if(cmd[21]!=IntPtr.Zero)
                    {
                        SimStep stamp=default;
                        StepValue(ref stamp)=unchecked((int)(long)cmd[22]);
                        queue.GetRefFirst()=new ZipBuffProduct(MixedPile.FromPlain(Lane.db[(int)cmd[20]],new Quantity((int)cmd[21])),stamp);
                    }
                    if(cmd[24]!=IntPtr.Zero)
                    {
                        var item=MixedPile.FromPlain(Lane.db[(int)cmd[23]],new Quantity((int)cmd[24]));
                        queue.Enqueue(new ZipBuffProduct(item,Lane.now));
                        Elevators.Pending(lift)=MixedPile.None;
                    }
                    next=(int)cmd[18];
                    if(cmd[25]!=IntPtr.Zero)
                        Elevators.Pending(lift)=MixedPile.FromPlain(Lane.db[(int)cmd[25]-1],new Quantity((int)cmd[26]));
                    for(int i=18;i<28;++i) cmd[i]=IntPtr.Zero;
                }
                Plan->First=Plan->Last=0;
            }
        }
        private sealed partial class Table
        {
            private bool ProductOK(ProductProto? product)
            {
                if(product==null || !Plain(product) || product.MixedMember.HasValue ||
                   !ReferenceEquals(product.PlaceholderOrSelf,product)) return false;
                int key=product.SlimId.Value;
                return key<Board->Types && Board->Proto[key].Ok!=0 && ReferenceEquals(product,Lane.db[key]);
            }
            private void BindOutput(IntPtr* p,ProductStats stats,ProductProto product)
            {
                Pin(stats);
                Cargo.Ledger(stats,p);
                p[4]=*(IntPtr*)p[3];
                p[17]=(IntPtr)(int)product.SlimId.Value;
            }
            private bool BindMachine(Machine m,IntPtr* p,int n,Output[] entries,bool disconnected)
            {
                Pin(entries);
                var first=(IntPtr*)ArrayAt<Output>.At(entries,0);
                for(int j=0;j<n;++j,p+=Cargo.OutletSize)
                {
                    var o=entries[j];
                    if(o==null || o.GetType()!=typeof(Output) || !ReferenceEquals(Cargo.Seller(o),m)) return false;
                    var product=o.Product;
                    var stats=Cargo.Balance(o);
                    var port=Cargo.Port(o);
                    if(stats==null || !ProductOK(product) || !port.IsValid || !port.IsConnected ||
                       !product.Type.Matches(port.AllowedProductType) || !Cargo.Connection(port,product))
                    {
                        // Retain a negative slot descriptor. It can only be
                        // used for zero stock, or an unused/disconnected
                        // buffer that does not have to notify logistics.
                        if(!disconnected) return false;
                        Pin(o);
                        Cargo.Product(o,p); Cargo.Result(m,p); Cargo.Inactive(o,p);
                        p[9]=*(IntPtr*)p[8];
                        p[17]=(IntPtr)(-1);
                        p[18]=(IntPtr)(first+j); p[19]=first[j];
                        continue;
                    }
                    Pin(o);
                    Cargo.Product(o,p);
                    Cargo.Result(m,p);
                    p[9]=*(IntPtr*)p[8];
                    p[12]=*(IntPtr*)p[11];
                    p[14]=(IntPtr)(int)port.Name;
                    p[18]=(IntPtr)(first+j); p[19]=first[j];
                    BindOutput(p,stats,product);
                }
                return true;
            }
            private bool BindInput(IntPtr* p,Machine m,Input[] entries,int n,IoPortData port)
            {
                Pin(m); Pin(entries);
                Cargo.List(m,p);
                p[5]=*(IntPtr*)p[4]; p[6]=ArrayAt<Input>.At(entries,0); p[7]=(IntPtr)n;
                var slots=(IntPtr*)p[6];
                p+=Cargo.HeaderSize;
                for(int j=0;j<n;++j,p+=Cargo.InputSize)
                {
                    var b=entries[j];
                    if(b==null || b.GetType()!=typeof(Input) || !ReferenceEquals(Cargo.Buyer(b),m) || !ProductOK(b.Product)) return false;
                    var product=b.Product;
                    for(int k=0;k<j;++k)
                        if(!ReferenceEquals(entries[k].Product,product) &&
                           ((Proto)entries[k].Product).Id.Equals(((Proto)product).Id)) return false;
                    Pin(b);
                    Cargo.Item(b,p);
                    p[7]=*(IntPtr*)p[6]; p[8]=slots[j]; p[9]=(IntPtr)(int)product.SlimId.Value;
                    p[10]=product.Type.Matches(port.AllowedProductType)?(IntPtr)1:IntPtr.Zero;
                }
                return true;
            }
            internal long BindCargo(VaultHeader* h,int flags)
            {
                long consumed=0;
                IntPtr* Reserve(int n)
                {
                    consumed+=n*8L;
                    return Block<IntPtr>(n);
                }
                if((flags&32)!=0)
                {
                    bool buffers=Cargo.Allowed(0x938c,0x938d,0x6498,0x9379,0x92cd,0x9374,0x65c5,
                        0x65b3,0x65b4,0x65b5,0x65b6,0x934c,0x934d,0x9351);
                    bool work=buffers && Cargo.Allowed(0x88ed,0x8941,0x8946,0x894f,0x9258);
                    bool storage=buffers && Cargo.Allowed(0x9edb,0x92c7);
                    var outlets=Reserve(Owner.Length);
                    h->Outlets=(IntPtr)outlets;
                    bool disconnected=false;
                    disconnected=Clean(typeof(Output),"get_IsRegisteredToLogistics") && Clean(typeof(Output),"get_IsNotUsedByCurrentRecipes");
                    bool hoist=Cargo.Allowed(0x8a5b,0x8221,0x8215,0x6498) &&
                        Clean(typeof(Hoist),"Dequeue") && Clean(typeof(Hoist),"Enqueue") &&
                        Clean(typeof(Hoist),"EnqueueFirst") && Clean(typeof(Hoist),"Peek") &&
                        Clean(typeof(Hoist),"GetRefFirst") && Clean(typeof(Hoist),"incVersion");
                    for(int i=0;i<Owner.Length;++i)
                    {
                        int kind=State->Rows[i].Type&7;
                        if(kind==2 && !work || kind==4 && !storage) continue;
                        if(kind==2 && Owner[i] is Machine m &&
                           m.GetType()==typeof(Machine))
                        {
                            ref var list=ref Cargo.Out(m);
                            var entries=list.GetBackingArray();
                            int n=list.Count;
                            if(entries==null || n<1 || n>8 || n>entries.Length) continue;
                            var ptr=Reserve(1+Cargo.OutletSize*n);
                            ptr[0]=(IntPtr)n;
                            if(BindMachine(m,ptr+1,n,entries,disconnected)) outlets[i]=(IntPtr)ptr;
                        }
                        if(kind==3 && hoist && Owner[i] is Lift lift)
                        {
                            var ptr=Reserve(28);
                            if(BindElevator(lift,i,ptr))
                            {
                                outlets[i]=(IntPtr)ptr;
                                consumed+=3*8*(int)ptr[12]+Lane.db.Length;
                            }
                        }
                        if(kind==4 && Owner[i] is Storage store && store.Buffer.ValueOrNull is LogisticsBuffer stock &&
                           stock.GetType()==Payment.StockType && ProductOK(stock.Product) &&
                           Cargo.Accounts.GetValue(stock) is ProductStats balance)
                        {
                            var p=(IntPtr*)State->Rows[i].Data;
                            if(State->Rows[i].End!=Valve.Marker || p[Slots+18]==IntPtr.Zero || p[Slots+12]==IntPtr.Zero) continue;
                            var ptr=Reserve(Cargo.OutletSize);
                            Cargo.Stock(stock,ptr);
                            BindOutput(ptr,balance,stock.Product);
                            outlets[i]=(IntPtr)ptr;
                        }
                        if(outlets[i]!=IntPtr.Zero) {
                            if(kind==2) ++OutputMachines;
                            else if(kind==3) ++OutputLifts;
                            else if(kind==4) ++OutputStores;
                        }
                    }
                }
                if((flags&64)!=0 && Lane.exits.Length>0 && Cargo.Allowed(0x88eb,0x88ea,0x6498,0x8927,0x892b,
                    0x6191,0x6192,0x618f,0x61a5,0x9365,0x1b94,0x1d5e,0x9367,0x9364,0x9353,0x8929,0x93a0,
                    0x934c,0x934d,0x934f,0x9351))
                {
                    if(h->Inlets==IntPtr.Zero) h->Inlets=(IntPtr)Reserve(Lane.exits.Length);
                    var inlets=(IntPtr*)h->Inlets;
                    for(int j=0;j<Lane.exits.Length;++j)
                    {
                        ref var e=ref Lane.exits[j];
                        if(e.To>=0 || e.Gate!=null || !e.Data.IsConnected || !e.Data.IsValid ||
                           !(e.Data.ConnectedTo.ValueOrNull is Machine m) || m.GetType()!=typeof(Machine)) continue;
                        ref var list=ref Cargo.In(m);
                        int n=list.Count;
                        var entries=list.GetBackingArray();
                        if(entries==null || n<1 || n>8 || n>entries.Length) continue;
                        var p=Reserve(Cargo.HeaderSize+Cargo.InputSize*n);
                        if(BindInput(p,m,entries,n,e.Data)) inlets[j]=(IntPtr)p;
                    }
                }
                if((flags&256)!=0) consumed+=BindIntakes(h);
                if((flags&32768)!=0 && Lane.exits.Length>0) {
                    if(h->Inlets==IntPtr.Zero) h->Inlets=(IntPtr)Reserve(Lane.exits.Length);
                    consumed+=BindNetwork(h);
                }
                if((flags&8)!=0) consumed+=BindQueues(h);
                return consumed;
            }
        }
        private sealed partial class Table
        {
            internal VaultHeader* Plan;
            internal bool Bypass;
            internal int BoundCargo;
            internal int OutputMachines,OutputLifts,OutputStores;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct VaultHeader
        {
            internal long Calls,Rows,Belts,Hubs,Moving,Changed,Asked,Shut;
            internal long Machines,Lifts,Stores,Declined,Callbacks,Recovered,Transfers,Invalid;
            internal long OutSteps,InSteps,Shipped,Stocked,Deposited,NoRoom,Deferred,Discard;
            internal long Hoists,Elevated,Admitted,Pairs,Dirty,Offered,Retried,Reserved;
            internal long Received,Taken;
            internal long Posted,Remote,Cached,Fenced,Faults,Scanned,Staged,Sweeps;
            internal long NetClosed,NetZipped,NetSorted,NetCommands;
            internal IntPtr Board,Lease,Cells,Mill,Outlets,Inlets;
            internal int Flags,Resume,Size,Count;
            internal int First,Last;
            internal int NetHead,NetTail;
        }
        internal static partial class Vault
        {
            private const int Stats=46,MaxFlags=131071;
            private const int RecordWidth=52;
            private static Drive? planes;
            private static volatile bool recording;
            private static volatile bool receipts;
            private static bool receiptFrame;
            private static volatile int generation,visible;
            private static FluxInline? receiptOwner;
            internal static void Retire(FluxInline? owner=null)
            {
                if(!receipts || (owner!=null && owner!=receiptOwner) || receiptFrame) return;
                if(planes!(null,7,0)!=1) ++errors;
                receipts=false;
                receiptOwner=null;
            }
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            internal static void BeforeManaged(FluxInline owner)
            {
                if(receipts && !receiptFrame) Retire(owner);
            }
            internal static void Publish()
            {
                if(!receipts) return;
                int epoch=generation;
                if((epoch&1)==0 && visible==epoch) return;
                if(planes!(null,6,0)!=1) System.Threading.Interlocked.Increment(ref errors);
                if((epoch&1)==0) visible=epoch;
            }
            private static bool observers;
            // b640 reads the live monthly data from two public getters
            // and the save writer. The history getter reads the separate
            // completed-month ring. Rollover is always a host action.
            private static void ObserveCounter()
            {
                Publish();
                if(recording) planes?.Invoke(null,3,0);
            }
            internal static bool Observe(Harmony h)
            {
                if(!supported) return false;
                int[] readers={0x838d,0x838e,0x83df};
                if(!Cargo.Allowed(readers)) return false;
                var before=new HarmonyMethod(typeof(Vault),nameof(ObserveCounter)){priority=Priority.First};
                foreach(int token in readers)
                {
                    var method=typeof(Transport).Module.ResolveMethod(0x06000000|token);
                    if(method?.DeclaringType!=typeof(Transport)) return false;
                    h.Patch(method,prefix:before);
                }
                return observers=true;
            }
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate int Size(int length,int window,int header,int stats);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate int Bind(Window* state,VaultHeader* plan,int capacity);
            private static Size size=null!;
            private static Bind attach=null!;
            private static Drive execute=null!;
            private static Drive? original;
            private static VaultHeader total;
            private static bool supported;
            private static long frames,errors,maps,elapsed,skipped,bytes;
            private static int flags;
            internal static bool Install()
            {
                Reset();
                if(IntPtr.Size!=8 || !Pinned.Supported || run==null) return false;
                size=ResidentLibrary.Bind<Size>("va_layout");
                attach=ResidentLibrary.Bind<Bind>("va_compile");
                execute=ResidentLibrary.Bind<Drive>("va_run");
                planes=ResidentLibrary.Bind<Drive>("va_planes");
                return supported=size(1,sizeof(Window),sizeof(VaultHeader),8*Stats)==sizeof(VaultHeader)+RecordWidth;
            }
            internal static void Select(int value)
            {
                if(walking!=null || original!=null) throw new InvalidOperationException("Vault is busy");
                Retire();
                if(value!=0 && ((value&1)==0 || (value&~MaxFlags)!=0 || ((value&256)!=0 && (value&96)!=96) ||
                    ((value&65536)==0 && (value&7680)!=0 && (value&514)!=514) || ((value&8192)!=0 && (value&32)==0) ||
                    ((value&65536)!=0 && (value&6148)!=0)))
                    throw new ArgumentOutOfRangeException(nameof(value));
                flags=supported?value:0;
                // The previous window may have marked a failed device as
                // unsuitable for starting a new burst. Those hints must not
                // contaminate the next arm, including transitions back to 0.
                if(live!=null && live.State!=null)
                {
                    var rows=live.State->Rows;
                    for(int i=0;i<live.State->Size;++i) rows[i].Type&=7;
                    if(live.Delay!=null) Array.Clear(live.Delay,0,live.Delay.Length);
                }
                frames=maps=errors=skipped=elapsed=bytes=0;
                total=default;
            }
            internal static void Reset()
            {
                Select(0);
                if(planes!=null) planes(null,2,0);
                planes=null;
                observers=recording=false;
                supported=false;
                size=null!; attach=null!; execute=null!;
            }
            internal static string Report()
            {
                Publish();
                var s=total;
                string extra="";
                extra+=$" va_net_closed={s.NetClosed} va_net_zip={s.NetZipped} va_net_sort={s.NetSorted} va_net_cmd={s.NetCommands} va_bind_z={live?.ZipBindings??0} va_bind_sort={live?.SortBindings??0} va_bind_field={live?.FieldBindings??0}";
                extra+=$" va_bind_queue={live?.BoundQueues??0}";
                extra+=$" va_in_store={s.Received} va_in_lift={s.Taken} va_bind_m={live?.OutputMachines??0} va_bind_l={live?.OutputLifts??0} va_bind_s={live?.OutputStores??0}";
                extra+=$" va_posted={s.Posted} va_remote={s.Remote} va_cached={s.Cached} va_fence={s.Fenced} va_fault={s.Faults} va_scanned={s.Scanned} va_staged={s.Staged} va_sweep={s.Sweeps} va_to_hub={s.Reserved} va_observe={(observers?1:0)}";
                return FormattableString.Invariant($"va_cap={(supported?MaxFlags:0)} va_mode={flags} va_steps={frames} va_maps={maps} va_bytes={bytes} va_build_ms={elapsed*1000d/Stopwatch.Frequency:F4} va_calls={s.Calls} va_rows={s.Rows} va_settled={s.Belts} va_sleep={s.Hubs} va_move={s.Moving} va_changed={s.Changed} va_probe={s.Asked} va_seal={s.Shut} va_mills={s.Machines} va_lifts={s.Lifts} va_stores={s.Stores} va_stop={s.Declined} va_tail={s.Callbacks} va_saved={s.Recovered} va_action={s.Transfers} va_skip={skipped} va_error={errors+s.Invalid} va_outsteps={s.OutSteps} va_insteps={s.InSteps} va_ship={s.Shipped} va_store={s.Stocked} va_accept={s.Deposited} va_limit={s.NoRoom} va_defer={s.Deferred} va_drop={s.Discard} va_hoists={s.Hoists} va_elevated={s.Elevated} va_admitted={s.Admitted} va_pairs={s.Pairs} va_dirty={s.Dirty} va_offered={s.Offered} va_retry={s.Retried}{extra}");
            }
            internal static void Enter()
            {
                if(flags==0 || !supported) return;
                var t=walking!;
                var state=t.State;
                if(t.Bypass || *(IntPtr*)(state+1)==IntPtr.Zero || (state->Flags&33)!=33 ||
                   !ReferenceEquals(t.Anchor,Pinned.AtlasLease) || t.MillId!=Generation)
                { ++skipped; return; }
                int missing=(flags&(352|32768))&~t.BoundCargo;
                if((flags&65576)==65576 && (t.BoundCargo&8)==0) missing|=8;
                if(t.Plan==null || missing!=0)
                {
                    long start=Stopwatch.GetTimestamp();
                    try
                    {
                        if(t.Plan==null)
                        {
                            int count=size(state->Size,sizeof(Window),sizeof(VaultHeader),8*Stats);
                            if(count<sizeof(VaultHeader) || count>(1<<26)) throw new NotSupportedException("Vault capacity");
                            var p=(VaultHeader*)t.AllocateVault(count);
                            if(attach(state,p,count)!=1) throw new NotSupportedException("Vault layout");
                            t.Plan=p;
                            ++maps;
                            bytes+=count;
                        }
                        if(missing!=0)
                        {
                            bytes+=t.BindCargo(t.Plan,missing);
                            t.BoundCargo|=missing;
                        }
                    }
                    catch(Exception error)
                    {
                        t.Bypass=true;
                        ++errors;
                        Mafi.Log.Info("[CSL] Vault host fallback "+error);
                        return;
                    }
                    finally { elapsed+=Stopwatch.GetTimestamp()-start; }
                }
                var plan=t.Plan;
                if(plan->Board!=*(IntPtr*)(state+1) || plan->Lease!=(IntPtr)state) { ++skipped; return; }
                for(int k=0;k<Stats;k++) ((long*)plan)[k]=0;
                plan->Flags=flags;
                if((flags&65536)!=0)
                    plan->Flags=(flags&~1536)|((flags&1536)<<9);
                plan->Resume=-1;
                ((IntPtr*)(state+1))[1]=(IntPtr)plan;
                if(!observers) plan->Flags&=~4096;
                if((plan->Flags&512)!=0 && planes!(state,0,t.Board->Stamp)!=1)
                {
                    ((IntPtr*)(state+1))[1]=IntPtr.Zero;
                    t.Bypass=true;
                    ++errors;
                    return;
                }
                recording=(plan->Flags&4096)!=0;
                original=run;
                if((flags&65536)!=0) {
                    state->Flags|=131072;
                    if((flags&32)!=0 && (flags&(8|128|16384))!=0) plan->Flags|=8192;
                    if((flags&528)!=0 && observers)
                    {
                        receiptOwner=t.Lane;
                        generation=unchecked(generation+1);
                        receipts=true;
                        if(planes!(state,4,t.Board->Stamp)==1) {
                            receiptFrame=true;
                            if((flags&512)!=0) {
                                var link=(int*)((byte*)(plan+1)+32*plan->Size+12*plan->Count);
                                t.Lane.checkpoint=link;
                                t.Lane.transferLog=link+plan->Count;
                                t.Lane.transferCount=0;
                            }
                        }
                        else { ++plan->Invalid; generation=unchecked(generation+1); Retire(); }
                    }
                    return;
                }
                run=execute;
            }
            internal static void Leave()
            {
                if(original==null) return;
                run=original;
                original=null;
                var t=walking!;
                var p=t.Plan;
                if((flags&65536)!=0) {
                    if(receiptFrame) {
                        t.Lane.transferLog=null;
                        t.Lane.checkpoint=null;
                        bool release=t!=live || t.Lane.cancelled || !Pinned.Valid || t.State->Mismatch!=0;
                        if(planes!(t.State,5,release?1:0)!=1) { ++p->Invalid; release=true; }
                        receiptFrame=false;
                        generation=unchecked(generation+1);
                        if(release) Retire();
                    }
                    if(p->Belts+p->Hubs!=0) account(0,0,p->Belts+p->Hubs,0,0,0);
                    t.State->Flags&=~131072;
                    p->Rows=t.State->Lanes;
                }
                if((p->Flags&512)!=0 && planes!(t.State,1,0)!=1) ++p->Invalid;
                recording=false;
                ((IntPtr*)(t.State+1))[1]=IntPtr.Zero;
                // In StockInput mode the original incoming counter counts
                // only managed notifications. Native offers have their own
                // log. OutAccepted tracks total physical outgoing quantity.
                ResidentPorts.OutAccepted+=p->Deposited;
                ResidentPorts.OutAccepted+=p->Received+p->Taken;
                ResidentPorts.OutAccepted+=p->NetZipped+p->NetSorted;
                ResidentPorts.OutOffers+=p->InSteps-p->Deferred;
                fixed(VaultHeader* a=&total)
                    for(int i=0;i<Stats;i++) ((long*)a)[i]+=((long*)p)[i];
                if(p->Invalid!=0) t.Bypass=true;
                ++frames;
            }
            internal static bool Split=>original!=null && (flags&4)!=0;
            internal static int Next(int index,int end)
            {
                var t=walking!;
                if(!t.CompleteCuts) return end;
                int next=t.Plan->Resume;
                t.Plan->Resume=-1;
                return next>index && next<end?next:end;
            }
        }
        private sealed partial class Table
        {
            internal byte* AllocateVault(int count)=>Block<byte>(count);
        }
    }
}
