using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;

namespace CoISimProfiler;
internal sealed partial class FluxInline
{
    // Borrow the same pinned addresses as the ordinary T/Z dispatcher.
    // Counters are private to this window: the normal suffix is allowed
    // to use Pinned.Execute without reporting any row twice.
    internal static unsafe partial class Pinned
    {
        private static Lease? borrowed;
        internal static bool Supported=>supported;
        internal static bool Valid=>borrowed!=null && !borrowed.Retired;
        internal static int ImageSize=>sizeof(Image);
        internal static int PrefixFlags { get; private set; }=15;
        internal static void PrefixWindow(int value)
        {
            if(borrowed!=null || !prefixOnly || mode!=1135 || (value&~mode)!=0 || (value&1)==0)
                throw new InvalidOperationException("Incompatible transport map");
            PrefixFlags=value;
        }
        internal static int Borrow(FluxInline lane,IntPtr copy)
        {
            if(!supported || borrowed!=null) return 0;
            var t=For(lane);
            if(t==null || t.Retired) return 0;
            t.Latches();
            ++t.Users;
            borrowed=t;
            var scratch=(Image*)copy;
            *scratch=*t.Graph;
            scratch->Counters=default;
            if(prefixOnly && mode==1135) return PrefixFlags;
            return mode==0?15:mode;
        }
        internal static void GiveBack(FluxInline lane,IntPtr copy,int ranges)
        {
            var t=borrowed!;
            borrowed=null;
            Account(lane,ref ((Image*)copy)->Counters,default);
            turns+=ranges;
            if(--t.Users==0 && t.Retired) t.Drop();
        }
    }
    internal static unsafe partial class Turn
    {
        private const int Slots=44;
        [StructLayout(LayoutKind.Sequential)]
        private struct Row { internal int Type,End; internal IntPtr Data; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Window
        {
            internal IntPtr Graph;
            internal Row* Rows;
            internal IntPtr Actual,Owners,Layout;
            internal int Size,Flags;
            internal int Calls,Lanes,Runs,Mills,Lifts,Stores,Rotation,LiftHeld,StoreHeld,Miss,Joined,Mismatch;
            internal int Working,Drawing;
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Check(int n,int row,int slots);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Drive(Window* w,int position,int sent);
        private static Drive run=null!;
        private static Action<long,long,long,long,long,long> account=null!;
        private static int mode,allowed;
        private static long steps,builds,errors,cost,bound,active,rows,calls,miss,mills,lifts,stores,rotation,liftHeld,storeHeld,joined,mismatch,tails,remaining;
        private static Table? live,walking;
        private static long Generation=>
            Mill.Generation;
        private static bool Clean(Type type,string name)
        {
            var target=AccessTools.Method(type,name);
            return target!=null && !(Harmony.GetPatchInfo(target)?.Owners.Count>0);
        }
        internal static void Install(Harmony h)
        {
            Select(0);
            allowed=0;
            if(!Pinned.Supported) return;
            var abi=ResidentLibrary.Bind<Check>("tp_check");
            run=ResidentLibrary.Bind<Drive>("tp_pump");
            if(abi(sizeof(Window),sizeof(Row),Slots)!=0x4612) throw new NotSupportedException("Transport pass ABI");
            allowed=1;
            const string update="Mafi.Core.Entities.IEntityWithSimUpdate.SimUpdate";
            var sim=AccessTools.DeclaredMethod(typeof(Machine),update);
            if(sim?.MetadataToken==0x060088d9 && !(Harmony.GetPatchInfo(sim)?.Owners.Count>0)) allowed|=2;
            if(Clean(typeof(Lift),update) && SafeLift()) allowed|=4;
            if(Clean(typeof(Storage),update) && SafeStorage()) allowed|=8;
            h.Patch(AccessTools.DeclaredMethod(typeof(FluxInline),nameof(Dispose)),
                prefix:new HarmonyMethod(typeof(Turn),nameof(Release)));
            var dm=new DynamicMethod("CSL_TurnLedger",typeof(void),new[]{typeof(long),typeof(long),
                typeof(long),typeof(long),typeof(long),typeof(long)},typeof(Flux.Resident),true);
            var il=dm.GetILGenerator();
            int k=0;
            foreach(string name in new[]{"spans","skips","devices","machine","store","lift"})
            {
                var field=AccessTools.Field(typeof(Flux.Resident),name);
                if(field==null || !field.IsStatic || field.FieldType!=typeof(long)) throw new NotSupportedException("Missing ledger "+name);
                il.Emit(OpCodes.Ldsfld,field);
                il.Emit(OpCodes.Ldarg,(short)k++);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stsfld,field);
            }
            il.Emit(OpCodes.Ret);
            account=(Action<long,long,long,long,long,long>)dm.CreateDelegate(typeof(Action<long,long,long,long,long,long>));
        }
        internal static void Select(int flags)
        {
            working=drawing=0;
            if(flags!=0 && ((flags&1)==0 || (uint)flags>255)) throw new ArgumentOutOfRangeException(nameof(flags));
            if(live!=null) Release(live.Lane);
            mode=flags&(allowed|240);
            steps=builds=errors=cost=bound=rows=calls=miss=mills=lifts=stores=rotation=liftHeld=storeHeld=joined=mismatch=tails=remaining=0;
        }
        private static long working,drawing;
        internal static string Report()=>$"tp_working={working} tp_drawing={drawing} "+FormattableString.Invariant(
            $"tp_mode={mode} tp_cap={allowed} tp_steps={steps} tp_maps={builds} tp_build_ms={cost*1000d/Stopwatch.Frequency:F4} tp_bound={bound} tp_pins={active} tp_calls={calls} tp_miss={miss} tp_rows={rows} tp_mills={mills} tp_lifts={lifts} tp_stores={stores} tp_rotate={rotation} tp_lift_hold={liftHeld} tp_store_hold={storeHeld} tp_join={joined} tp_tail={tails} tp_suffix={remaining} tp_changed={mismatch} tp_error={errors}");
        private static void Release(FluxInline __instance)
        {
            if(live==null || !ReferenceEquals(live.Lane,__instance)) return;
            if(!ReferenceEquals(live,walking)) live.Dispose();
            live=null;
        }
        private sealed partial class Table : IDisposable
        {
            internal readonly FluxInline Lane;
            internal readonly IEntityWithSimUpdate[] Source,Owner;
            internal readonly int[] Ranges,Cut;
            internal int Tails,Remaining;
            internal readonly long MillId;
            internal Window* State;
            private readonly List<GCHandle> pins=new List<GCHandle>(16384);
            private void Pin(object o)
            {
                if(pins.Count==pins.Capacity) pins.Capacity=checked(pins.Count*2);
                pins.Add(GCHandle.Alloc(o,GCHandleType.Pinned));
                ++active;
            }
            private T* Block<T>(int n) where T:unmanaged
            {
                var array=new T[n];
                Pin(array);
                fixed(T* p=array) return p;
            }
            public void Dispose()
            {
                Vault.Retire(Lane);
                for(int i=pins.Count-1;i>=0;--i) { pins[i].Free(); --active; }
                pins.Clear();
                State=null;
            }
            internal Table(FluxInline lane,IEntityWithSimUpdate[] actual,IEntityWithSimUpdate[] owners,int[] skipTo,int[] cut)
            {
                Lane=lane; Source=actual; Owner=owners; Ranges=skipTo; Cut=cut; MillId=Generation;
                try
                {
                    int size=owners.Length;
                    Pin(owners); Pin(actual);
                    // The first cookie belongs to Atlas, the second to the
                    // compiled lease. Neither changes the shared Window ABI.
                    var w=State=(Window*)Block<byte>(sizeof(Window)+2*IntPtr.Size);
                    w->Graph=(IntPtr)Block<byte>(Pinned.ImageSize);
                    w->Actual=ArrayAt<IEntityWithSimUpdate>.At(actual,0);
                    w->Owners=ArrayAt<IEntityWithSimUpdate>.At(owners,0);
                    w->Size=size;
                    w->Rows=Block<Row>(size);
                    int targets=0,j=0,n=0;
                    if((mode&12)!=0)
                        foreach(var item in owners) if(item is Lift || item is Storage) ++targets;
                    const int width=Slots+Valve.Extra;
                    ValveMeter=Block<int>(Valve.Count);
                    var dock=targets==0?null:Block<IntPtr>(checked(width*targets));
                    if(lane.latched!=null) Pin(lane.latched);
                    for(int i=0;i<size;++i)
                    {
                        var obj=owners[i];
                        ref var row=ref w->Rows[i];
                        if(skipTo[i]!=i)
                        {
                            if((uint)j>=(uint)lane.nodes.Length || !ReferenceEquals(obj,(object?)lane.belts[j]??lane.hubs[j]) ||
                               skipTo[i]<=i || skipTo[i]>size) throw new NotSupportedException("Bad T/Z roster index");
                            ++j;
                            if(skipTo[i]==i+1 && ((uint)cut[i+1]>=(uint)lane.before.Length || lane.before[cut[i+1]]!=j))
                                throw new NotSupportedException("Bad T/Z roster cut");
                            row.Type=1; row.End=skipTo[i];
                            continue;
                        }
                        if((mode&2)!=0 && obj is Machine && Mill.TryLink(lane,owners,i,out var layout,out var ptr))
                        {
                            if(w->Layout!=IntPtr.Zero && w->Layout!=layout) throw new NotSupportedException("Changed Mill ABI");
                            w->Layout=layout;
                            row.Data=ptr;
                            row.Type=2;
                            ++n;
                            continue;
                        }
                        if((mode&4)!=0 && obj.GetType()==typeof(Lift) && Attach((Lift)obj,dock)) row.Type=3;
                        else if((mode&8)!=0 && obj.GetType()==typeof(Storage) && Attach((Storage)obj,dock)) row.Type=4;
                        else continue;
                        row.Data=(IntPtr)dock;
                        if(Valve.Supported && ExtendDock(obj,dock)) row.End=Valve.Marker;
                        dock+=width;
                        ++n;
                    }
                    if(j!=lane.nodes.Length) throw new NotSupportedException("Incomplete roster");
                    bound+=n;
                    ++builds;
                }
                catch { Dispose(); throw; }
            }
        }
        internal static bool Begin(FluxInline lane,int index,int limit,IEntityWithSimUpdate[] actual,IEntityWithSimUpdate[] owners,int[] skipTo,int[] cut)
        {
            if((mode&1)==0 || index!=-1 || limit<=0 || limit!=owners.Length || limit>actual.Length ||
               !lane.active || lane.sent!=0 || lane.groupsActive || lane.cancelled || walking!=null) return false;
            try
            {
                var t=live;
                if(t==null || t.Lane!=lane || t.MillId!=Generation || t.Ranges!=skipTo || t.Source!=actual || t.Owner!=owners)
                {
                    long start=Stopwatch.GetTimestamp();
                    if(t!=null) Release(t.Lane);
                    t=live=new Table(lane,actual,owners,skipTo,cut);
                    cost+=Stopwatch.GetTimestamp()-start;
                }
                var w=t.State;
                int flags=Pinned.Borrow(lane,w->Graph);
                if(flags==0) return false;
                t.Tails=t.Remaining=0;
                w->Flags=flags;
                w->Working=w->Drawing=0;
                w->Calls=w->Lanes=w->Runs=w->Mills=w->Lifts=w->Stores=0;
                w->Rotation=w->LiftHeld=w->StoreHeld=w->Miss=w->Joined=w->Mismatch=0;
                Valve.Start(t.ValveMeter);
                try { Atlas.Prepare(t); }
                catch { Pinned.GiveBack(lane,w->Graph,0); throw; }
                walking=t;
                Current.Enter();
                Orbit.Enter();
                Vault.Enter();
                ++steps;
                return true;
            }
            catch(Exception e)
            {
                ++errors;
                mode=0;
                if(live!=null) Release(live.Lane);
                Mafi.Log.Info("[CSL] pass setup declined "+e);
                return false;
            }
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Pump(FluxInline lane,ref int index,ref int limit,ref IEntityWithSimUpdate[] items)
        {
            var t=walking!;
            var w=t.State;
            while((uint)index<(uint)w->Size)
            {
                ref var first=ref w->Rows[index];
                // A prior stall only suppresses standalone entry. An
                // earlier run may retry this device at any time.
                if(first.Type==0 || first.Type>=8 || first.Type!=1 && (mode&16)!=0) return;
                if(limit!=w->Size || items!=t.Source || t.MillId!=Generation || lane.cancelled ||
                   t!=live || !Pinned.Valid || w->Mismatch!=0) return;
                if(first.Type!=1 || ((mode&32)==0 || first.End-index>=5) &&
                   ((mode&64)==0 || lane.modes[lane.sent]!=0))
                {
                    int prev=w->Lanes;
                    AtlasStep.Before(t);
                    index=run(w,index,lane.sent);
                    AtlasStep.Flush(t);
                    lane.sent+=w->Lanes-prev;
                }
                if((mode&128)==0 || index==limit || w->Rows[index].Type!=1 ||
                   w->Mismatch!=0 || !ReferenceEquals(items[index],t.Owner[index])) return;
                // Same stop as Flux.Resident.Walk: the host sees this
                // range's last position during a callback, including any
                // adjustment performed by LystMutableDuringIter.
                int next=t.Ranges[index];
                next=AtlasStep.Suffix(t,index,next);
                ++t.Tails;
                t.Remaining+=next-index;
                index=next-1;
                lane.Advance(t.Cut[next]);
                ++index;
                if(limit!=w->Size) { Flux.Resident.Barrier(); return; }
                if(lane.cancelled) return;
            }
        }
        internal static void End(FluxInline lane)
        {
            Vault.Leave();
            Orbit.Leave();
            Current.Leave();
            var t=walking!;
            walking=null;
            var w=t.State;
            Pinned.GiveBack(lane,w->Graph,w->Runs);
            Valve.End(t.ValveMeter);
            working+=w->Working; drawing+=w->Drawing;
            calls+=w->Calls; miss+=w->Miss; rows+=w->Lanes; mills+=w->Mills; lifts+=w->Lifts;
            stores+=w->Stores; rotation+=w->Rotation; liftHeld+=w->LiftHeld; storeHeld+=w->StoreHeld;
            joined+=w->Joined; mismatch+=w->Mismatch;
            tails+=t.Tails; remaining+=t.Remaining;
            lane.advances+=w->Runs;
            account(w->Runs+t.Tails,w->Lanes+t.Remaining,w->Mills+w->Lifts+w->Stores,w->Mills,w->Stores,w->Lifts);
            if(t!=live) t.Dispose();
        }
    }
}
