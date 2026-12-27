using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi.Collections;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities.Static;
using Mafi.Core.Factory;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Products;
using Mafi.Core.Simulation;
using Input=Mafi.Core.Factory.Machines.Machine.MachineInputBuffer;
using Meter=Mafi.Core.Factory.ElectricPower.ElectricityConsumer;
using BufferQueue=Mafi.Collections.Queueue<Mafi.Core.Factory.Transports.TransportedProductMutable>;

namespace CoISimProfiler;

internal sealed partial class FluxInline
{
    internal static unsafe partial class Pinned
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Slot { internal IntPtr Identity,Quantity; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Check
        {
            internal IntPtr Count,Backing,List,Match,First,Second;
            internal int* Proof;
            internal Slot A,B,C;
            internal int Length,Reserved;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct Flow
        {
            internal IntPtr Count,Head,Array,Expected,Positions,Amounts,Recent;
            internal int Stride,Capacity,Stop,Spacing,Limit,Kind,Upstream,Outputs;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct FieldRow
        {
            internal IntPtr Left,Stored;
            internal Check* Gate;
            internal Flow* Travel;
            internal IntPtr MeterRef,MeterKey;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct Stats
        {
            internal long Quiet,Idle,Flight,Power,Spent,Proof,Calls;
            internal long Front,Empty,Hubs,Checks;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct Image
        {
            internal FieldRow* Data;
            internal int* Modes;
            internal IntPtr Products;
            internal int Size,ProductCount;
            internal fixed int Delta[24];
            internal ushort* Latched;
            internal int Rest,Reserved;
            internal Stats Counters;
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Abi(int n,int row,int gate,int input,int offset,int flow);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Jump(Image* graph,int start,int end,int flags);
        private static Jump run=null!;
        private static bool supported;
        private static bool liftGate,storeGate;
        private static int mode,active;
        private static long elapsed,errors,pinned,total,bindings,builds,turns,shortcuts;
        private static Stats counters;
        private static Lease? live;
        private static readonly AccessTools.FieldRef<Machine,LystStruct<Input>> inputList=
            Field<Machine,LystStruct<Input>>("m_inputBuffers");
        private delegate void ReadFields<T>(T item,IntPtr* target);
        private delegate IntPtr Element<T>(T[] table,int index);

        // Every projected address starts with the pinned object or array.
        // All intermediate fields must be value types. Layout deltas are
        // measured again for every owner; an ABI mismatch aborts the bind.
        private static void Traverse(ILGenerator il,Type current,string path,Type target)
        {
            var names=path.Split('.');
            for(int i=0;i<names.Length;++i)
            {
                var field=AccessTools.Field(current,names[i]);
                if(field==null || field.IsStatic || i+1<names.Length && !field.FieldType.IsValueType)
                    throw new NotSupportedException("Unsafe pinned path "+path);
                il.Emit(OpCodes.Ldflda,field);
                current=field.FieldType;
            }
            if(current!=target) throw new NotSupportedException("Unexpected pinned field "+path+" "+current);
        }
        private static Element<T> ArrayRef<T>(string? path=null,Type? target=null)
        {
            var m=new DynamicMethod("FpAddress",typeof(IntPtr),new[]{typeof(T[]),typeof(int)},typeof(Pinned),true);
            var il=m.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldelema,typeof(T));
            if(path!=null)
            {
                if(!typeof(T).IsValueType) throw new NotSupportedException("No reference traversal");
                Traverse(il,typeof(T),path,target!);
            }
            il.Emit(OpCodes.Conv_I);
            il.Emit(OpCodes.Ret);
            return (Element<T>)m.CreateDelegate(typeof(Element<T>));
        }
        private static ReadFields<T> Project<T>(params (string field,Type type)[] fields) where T:class
        {
            if(fields.Length>8) throw new NotSupportedException("Pinned scratch size");
            var dm=new DynamicMethod("FpFields"+typeof(T).Name,typeof(void),new[]{typeof(T),typeof(IntPtr*)},typeof(Pinned),true);
            var il=dm.GetILGenerator();
            for(int i=0;i<fields.Length;++i)
            {
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldc_I4,i*IntPtr.Size);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldarg_0);
                Traverse(il,typeof(T),fields[i].field,fields[i].type);
                il.Emit(OpCodes.Conv_I);
                il.Emit(OpCodes.Stind_I);
            }
            il.Emit(OpCodes.Ret);
            return (ReadFields<T>)dm.CreateDelegate(typeof(ReadFields<T>));
        }
        private static class Sources
        {
            internal static readonly Element<Door> Match=ArrayRef<Door>("Match",typeof(ProductProto));
            internal static readonly Element<Door> First=ArrayRef<Door>("Seen.First",typeof(ProductProto));
            internal static readonly Element<Door> Second=ArrayRef<Door>("Seen.Second",typeof(ProductProto));
            internal static readonly Element<ProductProto> Product=ArrayRef<ProductProto>();
            internal static readonly Element<Input> Slot=ArrayRef<Input>();
            internal static readonly Element<TransportedProductMutable> Position=ArrayRef<TransportedProductMutable>("TrajectoryIndexRelative",typeof(short));
            internal static readonly Element<TransportedProductMutable> Amount=ArrayRef<TransportedProductMutable>("QuantityAndData",typeof(byte));
            internal static readonly ReadFields<Transport> Recent=Project<Transport>(
                ("m_recentlyExitedProduct."+typeof(ExitedTransportProduct?).GetFields(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance)
                    .Single(f=>f.FieldType==typeof(bool)).Name,typeof(bool)));
            internal static readonly ReadFields<Transport> Client=Project<Transport>(
                ("m_electricityConsumer.Value",typeof(Mafi.Core.Factory.ElectricPower.IElectricityConsumer)));
            internal static readonly ReadFields<BufferQueue> Queue=Project<BufferQueue>(
                ("m_count",typeof(int)),("m_head",typeof(int)),("m_array",typeof(TransportedProductMutable[])));
            internal static readonly ReadFields<MiniZipper> Hub=Project<MiniZipper>(("m_quantityInInputBuffer.Value",typeof(int)));
            internal static readonly ReadFields<Lift> Elevator=Project<Lift>(("m_pendingInput.m_packed",typeof(uint)),
                ("m_simLoopEvents",typeof(ISimLoopEvents)));
            internal static readonly ReadFields<Storage> Store=Project<Storage>(("<Buffer>k__BackingField.Value",typeof(LogisticsBuffer)));
            internal static readonly ReadFields<ProductBuffer> Stock=Project<ProductBuffer>(
                ("<Quantity>k__BackingField.Value",typeof(int)),("<Capacity>k__BackingField.Value",typeof(int)));
            internal static readonly AccessTools.FieldRef<Lift,ISimLoopEvents> Clock=Field<Lift,ISimLoopEvents>("m_simLoopEvents");
            internal static readonly ReadFields<Transport> Belt=Project<Transport>(
                ("m_productivityCounter.m_lastMonthCounter",typeof(int)),
                ("m_productivityCounter.m_monthly.CategoryA",typeof(ushort)),
                ("m_productivityCounter.m_monthly.CategoryB",typeof(ushort)),("m_powerLow",typeof(bool)),
                ("<ProductsIndexBase>k__BackingField",typeof(int)),("<MovedStepsTotal>k__BackingField",typeof(int)),
                ("<IsMoving>k__BackingField",typeof(bool)));
            internal static readonly ReadFields<Meter> Power=Project<Meter>(
                ("<PowerCharged>k__BackingField.Value",typeof(int)),("<PowerRequired>k__BackingField.Value",typeof(int)),
                ("m_consumedInBucket",typeof(int)),("<DidConsumeLastTick>k__BackingField",typeof(bool)),
                ("m_ticksWithoutPower",typeof(int)),("m_notEnoughPowerNotif.<NotificationId>k__BackingField.Value",typeof(uint)));
            internal static readonly ReadFields<Machine> Receiver=Project<Machine>(
                ("m_inputBuffers.<Count>k__BackingField",typeof(int)),("m_inputBuffers.m_items",typeof(Input[])),
                ("<IsDestroyed>k__BackingField",typeof(bool)),("<IsEnabled>k__BackingField",typeof(bool)));
            internal static readonly ReadFields<Input> Buffer=Project<Input>(
                ("<Quantity>k__BackingField.Value",typeof(int)),("<Capacity>k__BackingField.Value",typeof(int)),
                ("MinCapacity.Value",typeof(int)),("m_isRegisteredToLogistics",typeof(bool)),
                ("<IsDestroyed>k__BackingField",typeof(bool)),("<Product>k__BackingField",typeof(ProductProto)));
        }

        private sealed class Lease
        {
            internal readonly FluxInline Owner;
            internal Image* Graph;
            internal int Users;
            internal bool Retired;
            private readonly List<GCHandle> pins;
            private int measured;
            internal Lease(FluxInline owner)
            {
                Owner=owner;
                pins=new List<GCHandle>(owner.nodes.Length*2+16);
            }
            private void Pin(object instance)
            {
                var handle=GCHandle.Alloc(instance,GCHandleType.Pinned);
                try { pins.Add(handle); }
                catch { handle.Free(); throw; }
                ++active;
            }
            private T* Array<T>(T[] value) where T:unmanaged
            {
                Pin(value);
                fixed(T* ptr=value) return ptr;
            }
            private IntPtr Fields<T>(T value,ReadFields<T> project,int offset,int count) where T:class
            {
                Pin(value);
                IntPtr* cells=stackalloc IntPtr[8];
                project(value,cells);
                int* target=Graph->Delta+offset;
                for(int i=0;i<count;++i)
                {
                    var d=checked((int)((long)cells[i]-(long)cells[0]));
                    if(d< -16384 || d>16384 || (measured&(1<<offset))!=0 && d!=target[i])
                        throw new NotSupportedException("Inconsistent pinned fields "+typeof(T));
                    target[i]=d;
                }
                measured|=1<<offset;
                return cells[0];
            }
            private Slot InputAt(Input[] entries,IntPtr* slots,int i)
            {
                if(i>=entries.Length || entries[i]==null || entries[i].GetType()!=typeof(Input)) return default;
                var p=Fields(entries[i],Sources.Buffer,17,6);
                return new Slot{Identity=slots[i],Quantity=p};
            }
            private bool BindDoor(int j,int* proof,ref Check dst)
            {
                var doors=Owner.doors!;
                var entity=doors[j].Receiver!;
                ref var list=ref inputList(entity);
                var array=list.GetBackingArray();
                if(array==null || list.Count<=0 || list.Count>array.Length) return false;
                Pin(array);
                dst.Count=Fields(entity,Sources.Receiver,13,4);
                dst.Backing=*(IntPtr*)((byte*)dst.Count+Graph->Delta[14]);
                dst.Length=array.Length;
                dst.List=Sources.Slot(array,0);
                dst.Match=Sources.Match(doors,j);
                dst.First=Sources.First(doors,j);
                dst.Second=Sources.Second(doors,j);
                int index=Owner.exits[j].Proof;
                if((uint)index>=(uint)Owner.proof.Length) throw new NotSupportedException("Invalid pinned proof");
                dst.Proof=proof+index;
                var slots=(IntPtr*)dst.List;
                dst.A=InputAt(array,slots,0);
                dst.B=InputAt(array,slots,1);
                dst.C=InputAt(array,slots,2);
                return dst.A.Quantity!=IntPtr.Zero;
            }
            private bool BindGate(int j,ref Check dst)
            {
                var gate=Owner.exits[j].Gate;
                IntPtr* p=stackalloc IntPtr[2];
                if(liftGate && gate is Lift lift && Sources.Clock(lift) is SimLoopEvents clock && clock.GetType()==typeof(SimLoopEvents))
                {
                    Pin(lift);
                    Pin(clock);
                    Sources.Elevator(lift,p);
                    dst.Count=p[1];
                    dst.Backing=*(IntPtr*)p[1];
                    dst.A.Quantity=p[0];
                    dst.Reserved=1;
                    return true;
                }
                if(storeGate && gate is Storage storage && storage.Buffer.ValueOrNull is LogisticsBuffer buf)
                {
                    Pin(storage);
                    Pin(buf);
                    Sources.Store(storage,p);
                    dst.Count=p[0];
                    dst.Backing=*(IntPtr*)p[0];
                    Sources.Stock(buf,p);
                    dst.A.Quantity=p[0];
                    dst.B.Quantity=p[1];
                    dst.Reserved=2;
                    return true;
                }
                return false;
            }
            private bool BindTravel(int i,ref Flow cell)
            {
                IntPtr* ptr=stackalloc IntPtr[3];
                ref var node=ref Owner.nodes[i];
                if(Owner.hubs[i] is MiniZipper z)
                {
                    Pin(z);
                    Sources.Hub(z,ptr);
                    cell.Count=ptr[0];
                    cell.Outputs=node.Past-node.Start;
                    return true;
                }
                var q=Owner.queues[i]!;
                Sources.Recent(Owner.belts[i]!,ptr);
                cell.Recent=ptr[0];
                Pin(q);
                Sources.Queue(q,ptr);
                cell.Count=ptr[0];
                cell.Head=ptr[1];
                cell.Array=ptr[2];
                if(Cells(q) is TransportedProductMutable[] items && items.Length>0 && items.Length<=1048576 &&
                    node.Spacing>0 && node.Spacing<=1048576)
                {
                    Pin(items);
                    cell.Expected=*(IntPtr*)ptr[2];
                    cell.Capacity=items.Length;
                    cell.Positions=Sources.Position(items,0);
                    cell.Amounts=Sources.Amount(items,0);
                    cell.Stride=sizeof(TransportedProductMutable);
                    if(items.Length>=2 && (long)Sources.Position(items,1)-(long)cell.Positions!=cell.Stride)
                        throw new NotSupportedException("Unexpected packet stride");
                    cell.Stop=node.Stop;
                    cell.Kind=node.Kind;
                    cell.Spacing=node.Spacing;
                    cell.Limit=node.Limit;
                    cell.Upstream=Owner.first[i];
                }
                return true;
            }
            private void BindSupply(Transport b,ref FieldRow row)
            {
                var meter=(Meter)Power(b).Value;
                row.Stored=Fields(meter,Sources.Power,7,6);
                IntPtr* p=stackalloc IntPtr[1];
                Sources.Client(b,p);
                row.MeterRef=p[0];
                row.MeterKey=*(IntPtr*)p[0];
            }
            private ushort[]? latch;
            internal void Latches()
            {
                var current=Owner.latched;
                if(ReferenceEquals(current,latch)) return;
                if(current!=null && current.Length!=Graph->Size) throw new NotSupportedException("Unexpected latch length");
                Graph->Latched=current==null?null:Array(current);
                latch=current;
            }
            internal void Bind()
            {
                var lane=Owner;
                var n=lane.nodes.Length;
                if(n==0 || n!=lane.modes.Length) throw new NotSupportedException("Missing pinned rows");
                Graph=Array(new Image[1]);
                Graph->Size=n;
                Graph->Modes=Array(lane.modes);
                Graph->Data=Array(new FieldRow[n]);
                Graph->Rest=(lane.rest?1:0)|(lane.hubRest?2:0)|(lane.motion?4:0);
                int flags=mode;
                var flows=(flags&32)==0?null:Array(new Flow[n]);
                int* proof=Array(lane.proof);
                var doors=lane.doors;
                int nLinks=0;
                for(int j=0;j<lane.exits.Length;++j) if(lane.exits[j].To<0) ++nLinks;
                if(doors!=null && lane.db.Length!=0)
                {
                    Pin(doors);
                    Pin(lane.db);
                    Graph->Products=Sources.Product(lane.db,0);
                    Graph->ProductCount=lane.db.Length;
                }
                var links=nLinks==0?null:Array(new Check[nLinks]);
                int used=0;
                for(int i=0;i<n;++i)
                {
                    ref var row=ref Graph->Data[i];
                    ref var node=ref lane.nodes[i];
                    if(lane.belts[i] is Transport b)
                    {
                        row.Left=Fields(b,Sources.Belt,0,7);
                        if(node.Kind==2) BindSupply(b,ref row);
                    }
                    if(flows!=null && BindTravel(i,ref flows[i])) row.Travel=flows+i;
                    if(links==null) continue;
                    int first=used;
                    for(int j=node.Start;j<node.Past;++j)
                    {
                        if(lane.exits[j].To>=0) continue;
                        if(used>=nLinks) throw new NotSupportedException("Pinned gate capacity");
                        ref var link=ref links[used];
                        link=default;
                        bool eligible=doors!=null && doors[j].Receiver!=null && Graph->ProductCount!=0
                            ? BindDoor(j,proof,ref link)
                            : (flags&64)!=0 && BindGate(j,ref link);
                        if(!eligible) { used=first; break; }
                        if(used>first) links[used-1].Reserved|=256;
                        ++used;
                    }
                    if(used>first) row.Gate=links+first;
                }
                bindings+=used;
                pinned+=pins.Count;
                ++builds;
            }
            internal void Drop()
            {
                Retired=true;
                if(Users!=0) return;
                Turn.Vault.Retire(Owner);
                Graph=null;
                for(int i=pins.Count-1;i>=0;--i) { pins[i].Free(); --active; }
                pins.Clear();
            }
        }

        internal static void Install(Harmony owner)
        {
            Select(0);
            supported=false;
            if(Type.GetType("Mono.Runtime")==null || IntPtr.Size!=8 ||
                typeof(Transport).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b"))
                return;
            var check=ResidentLibrary.Bind<Abi>("fp_check");
            run=ResidentLibrary.Bind<Jump>("fp_pump");
            if(check(sizeof(Image),sizeof(FieldRow),sizeof(Check),sizeof(Slot),
                Marshal.OffsetOf(typeof(Image),nameof(Image.Counters)).ToInt32(),sizeof(Flow))!=0x4602)
                throw new NotSupportedException("Inconsistent pinned ABI");
            foreach(var name in new[]{"ReportCategoryA","ReportCategoryB","saveMonthlyData"}) Clean(typeof(ProductivityCounter),name);
            foreach(var name in new[]{"CanConsume","TryConsume","updateNotification","get_NotEnoughPower",
                "get_PowerCharged","set_PowerCharged","get_PowerRequired","set_DidConsumeLastTick"}) Clean(typeof(Meter),name);
            liftGate=Clear(typeof(MixedPile),"get_IsEmpty","get_CanStackMore","get_HasMembers","get_MemberCount") &&
                Clear(typeof(SimLoopEvents),"get_CurrentStep");
            storeGate=Clear(typeof(StorageBase),"get_Buffer","get_Capacity","get_CurrentQuantity") &&
                Clear(typeof(ProductBuffer),"get_Capacity","get_Quantity");
            owner.Patch(AccessTools.DeclaredMethod(typeof(FluxInline),nameof(Advance)),
                transpiler:new HarmonyMethod(typeof(Pinned),nameof(Replace)));
            owner.Patch(AccessTools.DeclaredMethod(typeof(FluxInline),nameof(Dispose)),
                prefix:new HarmonyMethod(typeof(Pinned),nameof(Release)));
            supported=true;
        }
        private static bool Clear(Type type,params string[] names)
        {
            foreach(var name in names)
            {
                var method=AccessTools.DeclaredMethod(type,name);
                if(method==null || Harmony.GetPatchInfo(method)?.Owners.Count>0) return false;
            }
            return true;
        }
        private static void Clean(Type type,string name)
        {
            var m=AccessTools.DeclaredMethod(type,name);
            if(m==null || Harmony.GetPatchInfo(m)?.Owners.Count>0)
                throw new NotSupportedException("Unexpected pinned override "+type+"."+name);
        }
        private static IEnumerable<CodeInstruction> Replace(IEnumerable<CodeInstruction> instructions)
        {
            var managed=AccessTools.DeclaredMethod(typeof(FluxInline),nameof(Dispatch));
            var pinnedCall=AccessTools.DeclaredMethod(typeof(Pinned),nameof(Execute));
            int count=0;
            foreach(var ins in instructions)
            {
                if(ins.Calls(managed))
                {
                    ins.opcode=OpCodes.Call;
                    ins.operand=pinnedCall;
                    ++count;
                }
                yield return ins;
            }
            if(count!=1) throw new NotSupportedException("Missing pinned dispatch");
        }
        private static void Release(FluxInline __instance)
        {
            if(live==null || !ReferenceEquals(__instance,live.Owner)) return;
            live.Drop();
            live=null;
        }
        // A single native prefix can use the full door/flow projection
        // without reentering native code at every managed event in its
        // suffix. The lease is immutable while borrowed by Turn.
        private static bool prefixOnly;
        internal static void SelectPrefix(int flags)
        {
            if(borrowed!=null) throw new InvalidOperationException("Transport prefix is running");
            Select(flags);
            prefixOnly=flags!=0;
        }
        internal static void Select(int flags)
        {
            if(flags!=0 && ((flags&1)==0 || (uint)flags>8191)) throw new ArgumentOutOfRangeException(nameof(flags));
            prefixOnly=false;
            if(live!=null) Release(live.Owner);
            elapsed=errors=pinned=total=bindings=builds=turns=shortcuts=0;
            counters=default;
            mode=flags;
        }
        internal static string Report()=>FormattableString.Invariant(
            $"fp_mode={mode} fp_support={(supported?1:0)} fp_build={builds} fp_build_ms={elapsed*1000d/Stopwatch.Frequency:F5} fp_pins={pinned} fp_active={active} fp_doors={bindings} fp_ranges={turns} fp_calls={counters.Calls} fp_quiet={counters.Quiet} fp_idle={counters.Idle} fp_power={counters.Power} fp_charge={counters.Spent} fp_moving={counters.Flight} fp_proof={counters.Proof} fp_first={counters.Front} fp_empty={counters.Empty} fp_hubs={counters.Hubs} fp_gate={counters.Checks} fp_native={total} fp_managed={shortcuts} fp_error={errors}");
        private static Lease? For(FluxInline lane)
        {
            if(live!=null && ReferenceEquals(live.Owner,lane)) return live;
            if(live!=null) Release(live.Owner);
            long begin=Stopwatch.GetTimestamp();
            var item=new Lease(lane);
            try { item.Bind(); return live=item; }
            catch(Exception error)
            {
                item.Drop();
                ++errors;
                supported=false;
                Mafi.Log.Info("[CSL] Pinned fallback "+error);
                return null;
            }
            finally { elapsed+=Stopwatch.GetTimestamp()-begin; }
        }
        private static void Execute(FluxInline lane,int start,int end)
        {
            if(prefixOnly) { lane.Dispatch(start,end); return; }
            int flags=mode;
            if(flags==0 || !supported || (flags&16)!=0 && end-start<5)
            {
                lane.Dispatch(start,end);
                return;
            }
            var lease=For(lane);
            if(lease==null) { lane.Dispatch(start,end); return; }
            lease.Latches();
            ++lease.Users;
            var graph=lease.Graph;
            var previous=graph->Counters;
            ++turns;
            try
            {
                int i=start;
                while(i<end && !lane.cancelled)
                {
                    if(lease.Retired) { lane.Dispatch(i,end); break; }
                    lane.running=i;
                    int mark=lane.modes[i];
                    if(mark==0?(flags&32)!=0:(mark<=4 || graph->Data[i].Gate!=null))
                    {
                        int after=run(graph,i,end,flags);
                        if(after==end) break;
                        if(after<i || after>end) throw new InvalidOperationException("Invalid pinned cursor");
                        i=after;
                    }
                    int next=i+1;
                    // Only choose where to attempt the next native call.
                    // The actual dispatch reads live state after every
                    // delivery, regardless of how this span was chosen.
                    if((flags&8)!=0)
                    {
                        while(next<end)
                        {
                            int m=lane.modes[next];
                            if(m==0?(flags&32)!=0:(m<=4 || graph->Data[next].Gate!=null)) break;
                            ++next;
                        }
                    }
                    shortcuts+=next-i;
                    lane.Dispatch(i,next);
                    i=next;
                }
            }
            finally
            {
                Account(lane,ref graph->Counters,previous);
                if(--lease.Users==0 && lease.Retired) lease.Drop();
            }
        }
        private static void Account(FluxInline lane,ref Stats after,Stats previous)
        {
            long q=after.Quiet-previous.Quiet;
            long z=after.Idle-previous.Idle;
            long p=after.Power-previous.Power;
            long m=after.Flight-previous.Flight;
            long front=after.Front-previous.Front;
            long empty=after.Empty-previous.Empty;
            long hubs=after.Hubs-previous.Hubs;
            long checks=after.Checks-previous.Checks;
            total+=q+z+m+front+empty+hubs;
            lane.quiet+=q;
            lane.idle+=z;
            lane.charge+=p;
            lane.glides+=m;
            lane.shifts+=m+front;
            lane.activeT+=front+empty;
            lane.activeZ+=hubs;
            if(lane.rest) lane.sleepT+=empty;
            if(lane.hubRest) lane.sleepZ+=hubs;
            lane.early+=checks;
            lane.liveDoors+=checks;
            counters.Quiet+=q;
            counters.Idle+=z;
            counters.Power+=p;
            counters.Flight+=m;
            counters.Front+=front;
            counters.Empty+=empty;
            counters.Hubs+=hubs;
            counters.Checks+=checks;
            counters.Spent+=after.Spent-previous.Spent;
            counters.Proof+=after.Proof-previous.Proof;
            counters.Calls+=after.Calls-previous.Calls;
        }
    }
}
