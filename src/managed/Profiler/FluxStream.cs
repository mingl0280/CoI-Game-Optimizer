using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Vehicles.Trucks;

namespace CoISimProfiler;

// One independent memory stream to measure how much of the critical path
// depends on cold scattered rows. No pointer retention, simulation results,
// callbacks, virtual getters or writes on the helper. All reads terminate
// in volatile primitive loads within a single object (nested structs only).
internal static partial class Flux
{
    internal static class Stream
    {
        private struct Line
        {
            internal Func<object,int>? Read;
            internal object? Owner;
        }
        private const int Lead=2048, Block=512;
        private static readonly Dictionary<Type,Func<object,int>> read=new Dictionary<Type,Func<object,int>>();
        private static Line[] table=Array.Empty<Line>();
        private static Thread? worker;
        private static readonly AutoResetEvent signal=new AutoResetEvent(false);
        private static readonly AutoResetEvent finished=new AutoResetEvent(false);
        private static volatile bool exit;
        private static int request;
        private static volatile int target;
        private static volatile Exception? error;
        internal static int next=int.MaxValue;
        private static long work,join,build,steps,ready,total,loaded;
        private static int done,digest;
        private static bool enabled;

        private static void Specify(Type type,params string[] paths)
        {
            var method=new DynamicMethod("CSL_Line_"+type.Name,typeof(int),new[]{typeof(object)},typeof(Stream),true);
            var il=method.GetILGenerator();
            var slot=il.DeclareLocal(type);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass,type);
            il.Emit(OpCodes.Stloc,slot);
            il.Emit(OpCodes.Ldc_I4_0);
            foreach(var path in paths)
            {
                var names=path.Split('/');
                il.Emit(OpCodes.Ldloc,slot);
                Type t=type;
                for(int i=0;i<names.Length;++i)
                {
                    var key=names[i];
                    if(key[0]=='<') key+=">k__BackingField";
                    var f=AccessTools.Field(t,key);
                    if(f==null || f.IsStatic || !f.FieldType.IsValueType) throw new NotSupportedException(type.Name+" "+path);
                    t=f.FieldType;
                    if(i+1==names.Length)
                    {
                        if(t!=typeof(bool) && t!=typeof(int)) throw new NotSupportedException(type.Name+" scalar "+path);
                        il.Emit(OpCodes.Volatile); il.Emit(OpCodes.Ldfld,f); il.Emit(OpCodes.Xor);
                    }
                    else il.Emit(OpCodes.Ldflda,f);
                }
            }
            il.Emit(OpCodes.Ret);
            var action=(Func<object,int>)method.CreateDelegate(typeof(Func<object,int>));
            read.Add(type,action);
        }

        internal static void Start()
        {
            if(worker!=null) return;
            read.Clear();
            Specify(typeof(Transport),"<IsEnabled","m_endStopIndex","m_powerLow","<ProductsIndexBase","m_productivityCounter/m_lastMonthCounter");
            Specify(typeof(MiniZipper),"<IsEnabled","m_lastUsedOutputPortIndex","m_reserveStep/Value");
            Specify(typeof(Machine),"<IsEnabled","<IsBoosted","m_assignedRecipesCount","m_recipeResult/DurationDone/Ticks",
                "m_lowPowerChargeLeft/Ticks","m_hasNoNeedToSearchForRecipe","m_productivityCounter/m_lastMonthCounter");
            Specify(typeof(Lift),"<IsEnabled","<QuantityInOutputBuffer/Value","m_pendingInputStep/Value","m_isMissingPower");
            Specify(typeof(Storage),"<IsEnabled","<AllowNonAssignedOutput","m_isEnforcingCustomVehicles","m_ignorePower","m_consumePowerFor/Ticks");
            Specify(typeof(Truck),"<IsEnabled","<IsDriving","m_currentRoadSegmentIndex","m_ticksWithNoFuel","<Capacity/Value","m_productivityCounter/m_lastMonthCounter");
            exit=false;
            error=null;
            signal.Reset();
            finished.Reset();
            target=request=0;
            worker=new Thread(Run){IsBackground=true,Name="CSL entity stream"};
            worker.Start();
        }
        internal static void Stop()
        {
            if(worker!=null)
            {
                exit=true;
                signal.Set();
                worker.Join();
                worker=null;
            }
            Select(false);
            read.Clear();
        }
        internal static void Select(bool on)
        {
            if(on && worker==null) throw new InvalidOperationException("Missing entity stream");
            table=Array.Empty<Line>();
            enabled=on;
            next=int.MaxValue;
            work=join=build=steps=ready=total=loaded=0;
        }
        internal static string Report()
        {
            double scale=1000d/Stopwatch.Frequency;
            return FormattableString.Invariant($"stream_on={(enabled?1:0)} stream_steps={steps} stream_rows={total} stream_read={loaded} stream_lead={ready} stream_work_ms={work*scale:F5} stream_join_ms={join*scale:F5} stream_build_ms={build*scale:F5}");
        }
        internal static bool Enabled=>enabled;
        internal static void Begin(IEntityWithSimUpdate[] items,int length)
        {
            if(length!=table.Length || (steps&63)==0)
            {
                long start=Stopwatch.GetTimestamp();
                if(length!=table.Length) table=new Line[length];
                for(int i=0;i<length;++i)
                {
                    var v=items[i];
                    if(v==null || ReferenceEquals(table[i].Owner,v)) continue;
                    if(read.TryGetValue(v.GetType(),out var probe)) table[i]=new Line{Read=probe,Owner=v};
                    else table[i]=default;
                }
                build+=Stopwatch.GetTimestamp()-start;
            }
            ++steps;
            total+=length;
            done=0;
            next=Block;
            target=Math.Min(Lead,length);
            signal.Set();
        }
        internal static void Advance(int index)
        {
            if(Volatile.Read(ref done)>index) ++ready;
            next=index+Block;
            if(target>=table.Length) return;
            target=Math.Min(index+Lead,table.Length);
            signal.Set();
        }
        internal static void End()
        {
            long start=Stopwatch.GetTimestamp();
            next=int.MaxValue;
            Interlocked.Increment(ref request);
            signal.Set();
            finished.WaitOne();
            join+=Stopwatch.GetTimestamp()-start;
            if(error!=null) throw new InvalidOperationException("Stream worker",error);
        }
        private static void Run()
        {
            int pos=0,completed=0;
            while(true)
            {
                signal.WaitOne();
                if(exit) return;
                int wanted=Volatile.Read(ref request);
                if(wanted==completed)
                {
                    int stop=target;
                    if(stop==0) continue;
                    long start=Stopwatch.GetTimestamp();
                    try
                    {
                        var data=table;
                        int value=digest, count=0;
                        while(pos<stop)
                        {
                            ref var r=ref data[pos++];
                            if(r.Read!=null) { value^=r.Read(r.Owner!); ++count; }
                        }
                        digest=value;
                        loaded+=count;
                        Volatile.Write(ref done,pos);
                    }
                    catch(Exception ex) { error=ex; }
                    work+=Stopwatch.GetTimestamp()-start;
                }
                // Multiple signals can coalesce, or a pending one can race
                // with End. Acknowledge each request number exactly once.
                else
                {
                    completed=wanted;
                    pos=0;
                    target=0;
                    finished.Set();
                }
            }
        }
    }

    private static bool CircuitWalk(EntitiesManager manager,ref int index,ref int limit,ref IEntityWithSimUpdate[] items)
    {
        if(!busy && enabled && index==-1 && (uint)limit<=(uint)items.Length && (Plant.mode&1)!=0)
        {
            Plant.Begin(items,limit);
            try { return Walk(manager,ref index,ref limit,ref items); }
            finally { Plant.Finish(); }
        }
        if(!Stream.Enabled || busy || !enabled || index!=-1 || (uint)limit>(uint)items.Length)
            return Walk(manager,ref index,ref limit,ref items);
        Stream.Begin(items,limit);
        try { return Walk(manager,ref index,ref limit,ref items); }
        finally { Stream.End(); }
    }
}
