using System;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Machines;

namespace CoISimProfiler;

// Linked once per world roster. Jobs never retain a pointer or dereference
// an output collection while the main cursor runs. Four scalar snapshots
// are enough to precompute both fixed point ratios. They are consumed only
// after the stock guards and the exact live values have been checked.
internal static class Plant
{
    private struct Row
    {
        internal Machine Owner;
        internal int Index,Next,Duration,Utilization,Factor;
        internal Percent Progress,Speed;
    }
    private delegate void Read(Machine m,ref Row row);
    private static Read read=null!;
    private sealed class Planner
    {
        internal readonly AutoResetEvent Work=new AutoResetEvent(false);
        internal readonly AutoResetEvent Done=new AutoResetEvent(false);
        internal readonly Thread Thread;
        internal Row[] Rows=Array.Empty<Row>();
        internal volatile bool Exit;
        internal int Ready;
        internal Exception? Error;
        internal long Ticks;
        internal Planner()
        {
            Thread=new Thread(Run){IsBackground=true,Name="CSL machine schedule"};
            Thread.Start();
        }
        private void Run()
        {
            while(true)
            {
                Work.WaitOne();
                if(Exit) return;
                long start=Stopwatch.GetTimestamp();
                try
                {
                    var rows=Rows;
                    for(int k=0;k<rows.Length;k++)
                    {
                        ref var r=ref rows[k];
                        read(r.Owner,ref r);
                        int next=r.Next;
                        if(next>0 && next<r.Duration && (uint)r.Utilization<=100000 && (uint)r.Factor<=1000000)
                        {
                            var p=Percent.FromRatio(next,r.Duration);
                            r.Progress=p.IsNearHundred?Percent.Zero:p;
                            r.Speed=Percent.FromRaw(r.Utilization).ScaleBy(Percent.FromRaw(r.Factor));
                        }
                        else r.Next=0;
                        if((k&63)==63) Volatile.Write(ref Ready,k+1);
                    }
                    Volatile.Write(ref Ready,rows.Length);
                }
                catch(Exception ex) { Error=ex; }
                finally
                {
                    Ticks+=Stopwatch.GetTimestamp()-start;
                    Done.Set();
                }
            }
        }
        internal void Close()
        {
            Exit=true;
            Work.Set();
            Thread.Join();
            Work.Dispose();
            Done.Dispose();
        }
    }

    private static Planner? planner;
    private static int[] ordinals=Array.Empty<int>();
    private static IEntityWithSimUpdate[]? roster;
    private static int pos;
    private static bool pending;
    private static long dispatched,matched,missed,direct,used,wait,prepare,steps;
    internal static int mode;

    internal static void Select(int flags)
    {
        if(pending) throw new InvalidOperationException("Machine worker was not joined");
        roster=null;
        ordinals=Array.Empty<int>();
        mode=flags;
        dispatched=matched=missed=direct=used=wait=prepare=steps=0;
        if(planner!=null) { planner.Ticks=0; planner.Rows=Array.Empty<Row>(); }
    }
    internal static void Stop()
    {
        try { Finish(); }
        finally { planner?.Close(); planner=null; Select(0); }
    }
    internal static string Report()
    {
        double ms=1000d/Stopwatch.Frequency;
        return FormattableString.Invariant($"plant_mode={mode} plant_steps={steps} plant_plan={dispatched} plant_used={matched} plant_late={missed} plant_grid={direct} plant_tick={used} plant_join_ms={wait*ms:F5} plant_work_ms={(planner?.Ticks??0)*ms:F5} plant_build_ms={prepare*ms:F5}");
    }

    internal static void Start()
    {
        if(planner!=null) return;
        if(typeof(Machine).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Percent).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))
            throw new NotSupportedException("Machine schedule requires b640");
        void Check(Module source,params int[] ids)
        {
            foreach(int id in ids)
            {
                var m=source.ResolveMethod(0x06000000|id)!;
                if(Harmony.GetPatchInfo(m)?.Owners.Count>0) throw new NotSupportedException("Changed machine helper "+m);
            }
        }
        Check(typeof(Machine).Module,0x88c1,0x88c2,0x88c3,0x8adf,0x8ad0,0x8acf,0x8ad2,
            0x8aba,0x8abb,0x8abc,0x8abf,0x8ac0,0x700f,0x7013);
        Check(typeof(Percent).Module,0xaf8,0xafe,0xaff,0xb34,0xb55,0xb56,0xb5a,0xb5b);
        var dm=new DynamicMethod("CSL_ReadPlan",typeof(void),new[]{typeof(Machine),typeof(Row).MakeByRefType()},typeof(Plant),true);
        var il=dm.GetILGenerator();
        void Scalar(string dest,bool advance,params string[] names)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_0);
            Type t=typeof(Machine);
            for(int j=0;j<names.Length;j++)
            {
                var f=AccessTools.Field(t,names[j]);
                if(f==null || f.IsStatic || !f.FieldType.IsValueType)
                    throw new NotSupportedException("Plan field "+names[j]);
                if(j==names.Length-1)
                {
                    if(f.FieldType!=typeof(int)) throw new NotSupportedException("Invalid plan scalar");
                    il.Emit(OpCodes.Volatile);
                    il.Emit(OpCodes.Ldfld,f);
                }
                else il.Emit(OpCodes.Ldflda,f);
                t=f.FieldType;
            }
            if(advance){ il.Emit(OpCodes.Ldc_I4_1);il.Emit(OpCodes.Add); }
            il.Emit(OpCodes.Stfld,AccessTools.Field(typeof(Row),dest));
        }
        Scalar(nameof(Row.Next),true,"m_recipeResult","DurationDone","Ticks");
        Scalar(nameof(Row.Duration),false,"m_recipeResult","Duration","Ticks");
        Scalar(nameof(Row.Factor),false,"<SpeedFactor>k__BackingField","RawValue");
        Scalar(nameof(Row.Utilization),false,"m_lastWorkUtilization","RawValue");
        il.Emit(OpCodes.Ret);
        read=(Read)dm.CreateDelegate(typeof(Read));
        planner=new Planner();
    }
    internal static void Begin(IEntityWithSimUpdate[] list,int limit)
    {
        if(pending || (mode&1)==0) return;
        var p=planner!;
        if(!ReferenceEquals(list,roster) || limit!=ordinals.Length || (steps&255)==0)
        {
            long begin=Stopwatch.GetTimestamp();
            int n=0;
            for(int i=0;i<limit;++i) if(list[i] is Machine) ++n;
            if(p.Rows.Length!=n) p.Rows=new Row[n];
            if(ordinals.Length!=limit) ordinals=new int[limit];
            n=0;
            for(int i=0;i<limit;++i)
            {
                if(list[i] is Machine m)
                {
                    p.Rows[n]=new Row{ Owner=m,Index=i };
                    ordinals[i]=n++;
                }
                else ordinals[i]=-1;
            }
            roster=list;
            prepare+=Stopwatch.GetTimestamp()-begin;
        }
        ++steps;
        dispatched+=p.Rows.Length;
        pos=-1;
        Volatile.Write(ref p.Ready,0);
        pending=true;
        p.Work.Set();
    }
    internal static void Finish()
    {
        if(!pending) return;
        long begin=Stopwatch.GetTimestamp();
        planner!.Done.WaitOne();
        pending=false;
        wait+=Stopwatch.GetTimestamp()-begin;
        if(planner.Error!=null) throw new InvalidOperationException("Machine worker",planner.Error);
    }
    internal static void Cursor(int row)=>pos=row;
    internal static bool Prepared=>pending && Volatile.Read(ref planner!.Ready)==planner.Rows.Length;
    // This is reached strictly inside a recipe, after its real advancement.
    internal static bool Animate(Machine m)
    {
        ++used;
        if(!pending || (uint)pos>=(uint)ordinals.Length) return false;
        int at=ordinals[pos];
        var p=planner!;
        if((uint)at>=(uint)Volatile.Read(ref p.Ready)) { ++missed; return false; }
        ref var r=ref p.Rows[at];
        if(!ReferenceEquals(m,r.Owner) || r.Next<=0 || !m.WorkedThisTick || m.RecipeProductionTicks.Ticks!=r.Next) return false;
        Row now=default;
        read(m,ref now);
        if(r.Next!=now.Next-1 || r.Duration!=now.Duration ||
           r.Factor!=now.Factor || r.Utilization!=now.Utilization) return false;
        ++matched;
        m.AnimationStatesProvider.Step(r.Speed,r.Progress);
        return true;
    }

    private static readonly AccessTools.FieldRef<ElectricityConsumer,int> Without=AccessTools.FieldRefAccess<ElectricityConsumer,int>("m_ticksWithoutPower");
    private static readonly AccessTools.FieldRef<ElectricityConsumer,Electricity> Charge=AccessTools.FieldRefAccess<ElectricityConsumer,Electricity>("<PowerCharged>k__BackingField");
    private static readonly AccessTools.FieldRef<ElectricityConsumer,bool> Spent=AccessTools.FieldRefAccess<ElectricityConsumer,bool>("<DidConsumeLastTick>k__BackingField");
    private static readonly AccessTools.FieldRef<ElectricityConsumer,int> Bucket=AccessTools.FieldRefAccess<ElectricityConsumer,int>("m_consumedInBucket");
    // Always load the real consumer again after animation. Preserve
    // notification transitions and low power work in the original method.
    internal static bool Consume(Option<IElectricityConsumer> source,bool silent)
    {
        if(FluxInline.Exchange.TryCharge(source.ValueOrNull,silent,out bool paid)) return paid;
        if((mode&2)!=0 && source.ValueOrNull is ElectricityConsumer c &&
           c.GetType()==typeof(ElectricityConsumer) && (silent || (!c.NotEnoughPower && Without(c)==0)))
        {
            ref var real=ref Charge(c);
            var cost=c.PowerRequired;
            if(real.Value>=cost.Value)
            {
                real-=cost;
                Spent(c)=true;
                Bucket(c)=unchecked(Bucket(c)+cost.Value);
                ++direct;
                return true;
            }
        }
        return source.TryConsume(silent);
    }
}
