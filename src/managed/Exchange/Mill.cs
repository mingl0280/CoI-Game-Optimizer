using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Entities;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Maintenance;
using Output=Mafi.Core.Factory.Machines.Machine.MachineOutputBuffer;
namespace CoISimProfiler;

internal sealed partial class FluxInline
{
    // Per-world typed field bindings. A reference is an equality token only.
    // Never form an address by following a native pointer through an object.
    internal static unsafe partial class Mill
    {
        private const int Fields=38;
        [StructLayout(LayoutKind.Sequential)]
        private struct Layout { internal fixed int D[Fields]; internal int Hundred; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Outlet
        {
            internal IntPtr Id,Target,Base;
            internal ushort* Seal;
            internal int Port,Index;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct Row
        {
            internal IntPtr Base,Broken,Charge,Maintenance,Meter,Outputs;
            internal IntPtr* Slots;
            internal Outlet* Ports;
            internal int Length,Reserved;
            internal IntPtr Run;
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Version(int l,int r,int o,int f);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Process(Layout* l,Row* r,int flags);
        private static Process process=null!;
        private delegate void Read<T>(T value,IntPtr* destination);
        private static Read<T> Compile<T>(params string[] paths) where T:class
        {
            var dm=new DynamicMethod("Mill_"+typeof(T).Name,typeof(void),new[]{typeof(T),typeof(IntPtr*)},typeof(Mill),true);
            var il=dm.GetILGenerator();
            for(int i=0;i<paths.Length;i++)
            {
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldc_I4,i*IntPtr.Size);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldarg_0);
                var type=typeof(T);
                var key=paths[i].Split(':');
                var names=key[1].Split('/');
                for(int k=0;k<names.Length;k++)
                {
                    var f=AccessTools.Field(type,names[k]);
                    if(f==null || f.IsStatic || k!=names.Length-1 && !f.FieldType.IsValueType)
                        throw new NotSupportedException("Invalid binding "+paths[i]);
                    il.Emit(OpCodes.Ldflda,f);
                    type=f.FieldType;
                }
                var t=type.IsEnum ? Enum.GetUnderlyingType(type) : type;
                bool ok=key[0] switch{
                    "b"=>t==typeof(bool),"u"=>t==typeof(uint),"i"=>t==typeof(int),"r"=>!t.IsValueType,
                    "s"=>t==typeof(ushort),"c"=>t==typeof(char),"j"=>t==typeof(byte),_=>false
                };
                if(!ok) throw new NotSupportedException(typeof(T)+"."+paths[i]+" = "+type);
                il.Emit(OpCodes.Conv_I);
                il.Emit(OpCodes.Stind_I);
            }
            il.Emit(OpCodes.Ret);
            return (Read<T>)dm.CreateDelegate(typeof(Read<T>));
        }
        private static Func<Output[],IntPtr> ArrayStart()
        {
            var dm=new DynamicMethod("Mill_Slot",typeof(IntPtr),new[]{typeof(Output[])},typeof(Mill),true);
            var il=dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldelema,typeof(Output)); il.Emit(OpCodes.Conv_I); il.Emit(OpCodes.Ret);
            return (Func<Output[],IntPtr>)dm.CreateDelegate(typeof(Func<Output[],IntPtr>));
        }
        private static readonly Func<Output[],IntPtr> SlotsAt=ArrayStart();
        private static readonly Read<Machine> machine=Compile<Machine>(
            "i:<CurrentState>k__BackingField","b:<IsEnabled>k__BackingField",
            "b:<Mafi.Core.Population.IEntityWithWorkers.HasWorkersCached>k__BackingField",
            "b:<IsBoostRequested>k__BackingField","b:<IsBoosted>k__BackingField","i:m_assignedRecipesCount",
            "r:m_computingConsumer/Value","r:m_productInNeedOfTransport/Value",
            "u:m_needsTransportNotif/<NotificationId>k__BackingField/Value","u:m_noRecipeSelectedNotif/<NotificationId>k__BackingField/Value",
            "i:m_speedFactorSecondary/RawValue","r:<Maintenance>k__BackingField","r:m_electricityConsumer/Value",
            "r:m_recipeResult/<Recipe>k__BackingField/Value","i:m_recipeResult/Duration/Ticks","i:m_recipeResult/DurationDone/Ticks",
            "i:m_statusWhenNoNeedForRecipe","i:m_recipesFast/<Count>k__BackingField","b:m_hasNoNeedToSearchForRecipe",
            "b:m_allConnectedOutputsBuffersEmpty","i:m_productivityCounter/m_lastMonthCounter",
            "s:m_productivityCounter/m_monthly/CategoryB","s:m_productivityCounter/m_monthly/CategoryC",
            "s:m_productivityCounter/m_monthly/CategoryD","i:m_outputBuffers/<Count>k__BackingField","r:m_outputBuffers/m_items",
            "b:<IsDestroyed>k__BackingField");
        private static readonly Read<EntityMaintenanceProvider> health=Compile<EntityMaintenanceProvider>("b:<Status>k__BackingField/IsBroken");
        private static readonly Read<ElectricityConsumer> power=Compile<ElectricityConsumer>(
            "i:<PowerCharged>k__BackingField/Value","i:<PowerRequired>k__BackingField/Value","b:<IsSurplusConsumer>k__BackingField",
            "u:m_notEnoughPowerNotif/<NotificationId>k__BackingField/Value","i:m_ticksWithoutPower");
        private static readonly Read<Output> output=Compile<Output>("i:<Quantity>k__BackingField/Value",
            "b:<IsAnyPortConnected>k__BackingField","i:m_memberRotation","c:m_portFast/Name",
            "r:m_portFast/ConnectedTo/Value","j:m_portFast/ConnectedPortToken/PortIndex");
        private static readonly AccessTools.FieldRef<Machine,LystStruct<Output>> List=Field<Machine,LystStruct<Output>>("m_outputBuffers");
        private static readonly AccessTools.FieldRef<Machine,Option<IElectricityConsumer>> Source=Field<Machine,Option<IElectricityConsumer>>("m_electricityConsumer");
        private static readonly AccessTools.FieldRef<Machine,IEntityMaintenanceProvider> Provider=Field<Machine,IEntityMaintenanceProvider>("<Maintenance>k__BackingField");
        private static Lease? live;
        internal static long Generation { get; private set; }
        private static int flags,at;
        private static bool supported;
        private static long calls,waiting,advanced,held,rotated,checks,errors,maps,cost;
        private static bool HasBody(Machine m)
        {
            return HasMachineBody(m);
        }
        private sealed partial class Lease : IDisposable
        {
            internal readonly FluxInline Lane;
            internal readonly Machine?[] Owners;
            internal readonly Row[] Rows;
            private readonly List<GCHandle> pins=new List<GCHandle>(32768);
            internal Layout Offsets;
            private int seen;
            private void Pin(object obj)
            {
                if(pins.Count==pins.Capacity) pins.Capacity=pins.Count*2;
                pins.Add(GCHandle.Alloc(obj,GCHandleType.Pinned));
            }
            private void Record(IntPtr* fields,int start,int n)
            {
                int bit=1<<(start/4);
                for(int i=0;i<n;i++)
                {
                    int delta=checked((int)((long)fields[i]-(long)fields[0]));
                    if((seen&bit)!=0 && Offsets.D[start+i]!=delta) throw new NotSupportedException("Unexpected field alignment");
                    Offsets.D[start+i]=delta;
                }
                seen|=bit;
            }
            internal Lease(FluxInline net,IEntityWithSimUpdate[] actors)
            {
                Lane=net;
                Owners=new Machine[actors.Length];
                Rows=new Row[actors.Length];
                try
                {
                    Offsets.Hundred=Percent.Hundred.RawValue;
                    Pin(Rows);
                    Pin(this);
                    int n=0;
                    foreach(var obj in actors)
                        if(obj is Machine m && HasBody(m) && (uint)List(m).Count<=8) n+=List(m).Count;
                    var all=new Outlet[Math.Max(n,1)];
                    Pin(all);
                    if(net.latched!=null) Pin(net.latched);
                    int cursor=0;
                    fixed(Outlet* ports=all)
                    fixed(ushort* latch=net.latched)
                    {
                        for(int i=0;i<actors.Length;i++)
                        {
                            if(!(actors[i] is Machine m) || !HasBody(m)) continue;
                            Owners[i]=m;
                            Bind(m,ref Rows[i],ports,ref cursor,latch);
                        }
                    }
                    if((flags&16)!=0) BindWork();
                }
                catch { Dispose(); throw; }
            }
            private void Bind(Machine m,ref Row row,Outlet* ports,ref int cursor,ushort* latch)
            {
                IntPtr* f=stackalloc IntPtr[27];
                Pin(m);
                machine(m,f);
                Record(f,0,27);
                row.Base=f[0];
                row.Maintenance=*(IntPtr*)f[11];
                row.Meter=*(IntPtr*)f[12];
                row.Outputs=*(IntPtr*)f[25];
                if(Provider(m) is EntityMaintenanceProvider h && h.GetType()==typeof(EntityMaintenanceProvider))
                {
                    Pin(h);
                    health(h,f);
                    row.Broken=f[0];
                }
                if(Source(m).ValueOrNull is ElectricityConsumer c && c.GetType()==typeof(ElectricityConsumer))
                {
                    Pin(c);
                    power(c,f);
                    Record(f,27,5);
                    row.Charge=f[0];
                }
                ref var list=ref List(m);
                int size=list.Count;
                var array=list.GetBackingArray();
                if(size<=0 || size>8 || array==null || size>array.Length) return;
                Pin(array);
                row.Slots=(IntPtr*)SlotsAt(array);
                row.Ports=ports+cursor;
                row.Length=size;
                cursor+=size;
                for(int j=0;j<size;j++)
                {
                    var o=array[j];
                    if(o==null || o.GetType()!=typeof(Output)) continue;
                    Pin(o);
                    output(o,f);
                    Record(f,32,6);
                    ref var link=ref row.Ports[j];
                    link.Id=row.Slots[j];
                    link.Base=f[0];
                    var port=Exchange.Outlet(o);
                    var dest=port.ConnectedTo.ValueOrNull;
                    if(latch==null || !port.IsValid || !(dest is Transport || dest is MiniZipper)) continue;
                    int target=Lane.Find(dest.Id.Value);
                    if(target<0 || !ReferenceEquals(dest,(object?)Lane.belts[target]??Lane.hubs[target])) continue;
                    Pin(dest);
                    link.Target=*(IntPtr*)f[4];
                    link.Port=port.ConnectedPortToken.PortIndex;
                    link.Index=target;
                    link.Seal=latch+target;
                }
            }
            public void Dispose()
            {
                BookDispose();
                foreach(var p in pins) p.Free();
                pins.Clear();
            }
        }
        internal static void Install()
        {
            if(machine==null || output==null || IntPtr.Size!=8 ||
               typeof(Machine).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b"))
                throw new NotSupportedException("Unsupported mill layout");
            if(ResidentLibrary.Bind<Version>("mill_abi")(sizeof(Layout),sizeof(Row),sizeof(Outlet),Fields)!=0x6407)
                throw new NotSupportedException("Mill ABI");
            canWork=VerifyActive();
            resume=ResidentLibrary.Bind<Process>("mill_resume");
            process=ResidentLibrary.Bind<Process>("mill_run");
            BookInstall();
            try
            {
                var h=GCHandle.Alloc(new object[]{new object()},GCHandleType.Pinned);
                h.Free();
                supported=true;
            }
            catch(ArgumentException) { supported=false; }
            Select(0);
        }
        internal static void Select(int mask)
        {
            BookSelect(0);
            ResumeSelect(0);
            ++Generation;
            live?.Dispose();
            live=null;
            at=-1;
            flags=supported?mask:0;
            if(!canWork) flags&=~16;
            equipped=committed=0;
            calls=waiting=advanced=held=rotated=checks=errors=maps=cost=0;
        }
        internal static void Begin(FluxInline lane,IEntityWithSimUpdate[] actors)
        {
            at=-1;
            if(flags==0 || live!=null && ReferenceEquals(live.Lane,lane) && live.Rows.Length==actors.Length) return;
            long ts=Stopwatch.GetTimestamp();
            ++Generation;
            live?.Dispose();
            live=null;
            live=new Lease(lane,actors);
            ++maps;
            cost+=Stopwatch.GetTimestamp()-ts;
        }
        // Address lifetime is tied to this lease. The owner must recheck the
        // generation AND the current iterator identities before entry. No
        // callbacks or delayed calls are allowed inside a native span.
        internal static bool TryLink(FluxInline lane,IEntityWithSimUpdate[] roster,int i,out IntPtr layout,out IntPtr row)
        {
            var t=live;
            layout=row=IntPtr.Zero;
            if(t==null || lane.cancelled || t.Lane!=lane || (flags&5)!=5 ||
               (uint)i>=(uint)t.Rows.Length || (uint)i>=(uint)roster.Length ||
               t.Owners[i]==null || !ReferenceEquals(roster[i],t.Owners[i])) return false;
            fixed(Layout* l=&t.Offsets)
            fixed(Row* p=&t.Rows[i]) { layout=(IntPtr)l; row=(IntPtr)p; }
            return true;
        }
        internal static void Cursor(int i)=>at=i;
        private static Process resume=null!;
        private static bool resumeOn;
        private static int sendWork,sendWait;
        internal static void ResumeSelect(int mask)
        {
            resumeOn=mask!=0 && (flags&5)==5;
            sendWork=sendWait=0;
        }
        internal static int Tick(Machine m)
        {
            if(bookDeclined!=null && ReferenceEquals(bookDeclined,m)) { bookDeclined=null; return 0; }
            if(resumeOn) return Visit(m,32);
            return (flags&3)!=0 && (flags&8)==0?Visit(m,flags&7):0;
        }
        internal static bool Flush(Machine m)=>(flags&4)!=0 && Visit(m,8)!=0;
        private static int Visit(Machine m,int kind)
        {
            int slot=at;
            var t=live;
            if(t==null || t.Lane.cancelled || !ReferenceEquals(t.Lane,Exchange.current) ||
               (uint)slot>=(uint)t.Rows.Length || !ReferenceEquals(t.Owners[slot],m)) return 0;
            ++calls;
            int result;
            fixed(Layout* l=&t.Offsets)
            fixed(Row* row=&t.Rows[slot])
                result=(kind==32?resume:process)(l,row,kind);
            if((result&2048)!=0)
            {
                if((result&3)==3) { ++sendWork; return 5; }
                ++sendWait;
                return 4;
            }
            if(result==0) return 0;
            if(kind==8) ++held;
            else if((result&3)==3) { ++committed; result&=1023; }
            else if(result==2) ++advanced;
            else ++waiting;
            CheckRotations(t,slot,result>>2);
            if(kind==32) return result&3;
            return (result&3)==3?1:result&3;
        }
        private static void CheckRotations(Lease t,int slot,int mask)
        {
            for(int i=0;mask!=0;i++,mask>>=1)
            {
                if((mask&1)==0) continue;
                ++rotated;
                if((rotated&511)!=0) continue;
                ++checks;
                ref var edge=ref t.Rows[slot].Ports[i];
                if(t.Lane.Open(edge.Index,edge.Port)) ++errors;
            }
        }
        internal static string Report()=>
            $"resume_mode={(resumeOn?1:0)} resume_work={sendWork} resume_wait={sendWait} "+
            $"mill_equipped={equipped} mill_committed={committed} mill_work={(canWork?1:0)} "+
            FormattableString.Invariant(
            $"mill_cap={(supported?1:0)} mill_mode={flags} mill_maps={maps} mill_calls={calls} mill_wait={waiting} mill_run={advanced} mill_hold={held} mill_rotate={rotated} mill_check={checks} mill_error={errors} mill_build_ms={cost*1000d/Stopwatch.Frequency:F5}");
    }
}
