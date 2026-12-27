using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Factory.ElectricPower;
using Manager = Mafi.Core.Factory.ElectricPower.ElectricityManager;
using Load = Mafi.Core.Factory.ElectricPower.ElectricityConsumer;

namespace CoISimProfiler;

// b633 only. Replace the whole sorted consumer pass, retaining both statistics
// phases, generator generation, calendar rollover and all other callbacks.
internal static unsafe partial class WaveGrid
{
    [StructLayout(LayoutKind.Sequential)] internal struct Consumer { public int Token, Required, Charged, Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct Generator { public int Quantity, Surplus; }
    [StructLayout(LayoutKind.Sequential)] private struct Stat { public int Consumed, Demand, Max; }
    [StructLayout(LayoutKind.Sequential)] private struct Ledger
    {
        public int Current, Available, Consumed, Demand, Extra, Ignore, Changed, Grants;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern IntPtr LoadLibraryExW(string name,IntPtr file,uint flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Ansi,ExactSpelling=true)]
    private static extern IntPtr GetProcAddress(IntPtr module,string symbol);
    [DllImport("kernel32.dll",ExactSpelling=true)] private static extern bool FreeLibrary(IntPtr module);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Api();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Grid(
        Consumer* c,int n,Generator* g,int m,Stat* s,int k,Ledger* l,int* changed,int capacity);

    internal static T Bind<T>(string entry) where T:Delegate
    {
        var p=GetProcAddress(module,entry);
        if(p==IntPtr.Zero) throw new EntryPointNotFoundException(entry);
        return (T)Marshal.GetDelegateForFunctionPointer(p,typeof(T));
    }

    private static IntPtr module;
    private static Grid grid=null!;
    private static Func<Manager,bool> update=null!;
    private static Func<Manager,ulong> signature=null!;
    private static Consumer[] input=Array.Empty<Consumer>();
    private static Generator[] source=Array.Empty<Generator>();
    private static Stat[] proto=Array.Empty<Stat>();
    private static int[] dirty=Array.Empty<int>();
    private static long read,solve,write,attempts,buckets,hits,loads,grants;
    private static Manager? current;
    internal static bool Enabled;

    private static AccessTools.FieldRef<T,V> Field<T,V>(string name) where T:class =>
        AccessTools.FieldRefAccess<T,V>(name);
    private static readonly AccessTools.FieldRef<Manager,Lyst<IElectricityConsumerInternal>> Rows=
        Field<Manager,Lyst<IElectricityConsumerInternal>>("m_sortedConsumers");
    private static readonly AccessTools.FieldRef<Manager,int> Index=Field<Manager,int>("m_currentGeneratorIndex");
    private static readonly AccessTools.FieldRef<Manager,Electricity> Available=Field<Manager,Electricity>("m_currentFreeElectricity");
    private static readonly AccessTools.FieldRef<Manager,Electricity> Consumed=Field<Manager,Electricity>("<ConsumedThisTick>k__BackingField");
    private static readonly AccessTools.FieldRef<Manager,Electricity> Demand=Field<Manager,Electricity>("<DemandedThisTick>k__BackingField");
    private static readonly AccessTools.FieldRef<Manager,Electricity> Extra=Field<Manager,Electricity>("<SurplusDemandedThisTick>k__BackingField");
    private static readonly AccessTools.FieldRef<Load,Electricity> Charge=Field<Load,Electricity>("<PowerCharged>k__BackingField");
    private static readonly AccessTools.FieldRef<Load,bool> Did=Field<Load,bool>("<DidConsumeLastTick>k__BackingField");
    private static readonly AccessTools.FieldRef<Load,int> Without=Field<Load,int>("m_ticksWithoutPower");
    private static readonly AccessTools.FieldRef<Load,int> Bucket=Field<Load,int>("m_consumedInBucket");
    private static readonly AccessTools.FieldRef<Load,Fix32> Avg=Field<Load,Fix32>("m_avgConsumptionPerTick");

    private static void Reserve<T>(ref T[] data,int n)
    {
        if(n>data.Length) data=new T[Math.Max(n,data.Length*2)];
    }

    // These two private nested game types are closed here at installation.
    // Reflection never participates in the hot loop.
    private static class Adapter<TGen,TStat> where TGen:class where TStat:struct
    {
        private static readonly AccessTools.FieldRef<Manager,Lyst<TGen>> Generators=Field<Manager,Lyst<TGen>>("m_sortedGenerators");
        private static readonly AccessTools.FieldRef<TGen,Electricity> Quantity=Field<TGen,Electricity>("<Quantity>k__BackingField");
        private static readonly AccessTools.FieldRef<TGen,bool> Surplus=Field<TGen,bool>("<IsSurplusGenerator>k__BackingField");
        private static readonly AccessTools.FieldRef<Manager,LystStruct<TStat>> Stats=Field<Manager,LystStruct<TStat>>("m_consumptionStatsCache");
        private static readonly AccessTools.StructFieldRef<TStat,Electricity> Used=AccessTools.StructFieldRefAccess<TStat,Electricity>("Consumed");
        private static readonly AccessTools.StructFieldRef<TStat,Electricity> Need=AccessTools.StructFieldRefAccess<TStat,Electricity>("Demand");
        private static readonly AccessTools.StructFieldRef<TStat,Electricity> Max=AccessTools.StructFieldRefAccess<TStat,Electricity>("MaxPossibleConsumption");

        internal static ulong Hash(Manager m)
        {
            ulong sig=14695981039346656037UL;
            void Add(long v)=>sig=unchecked((sig^(ulong)v)*1099511628211UL);
            Add(Index(m)); Add(Available(m).Value); Add(m.ConsumedThisTick.Value);
            Add(m.DemandedThisTick.Value); Add(m.SurplusDemandedThisTick.Value);
            Add(m.GeneratedThisTick.Value); Add(m.WastedElectricityThisTick.Value);
            Add(m.GenerationCapacityThisTick.Value); Add(m.MaxGenerationCapacity.Value);
            var gens=Generators(m);
            Add(gens.Count);
            for(int i=0;i<gens.Count;++i) { Add(Quantity(gens[i]).Value); Add(Surplus(gens[i])?1:0); }
            var list=Rows(m);
            Add(list.Count);
            for(int i=0;i<list.Count;++i)
            {
                if(!(list[i] is Load c)) { Add(-1); continue; }
                Add(c.ProtoToken); Add(c.IsEnabled?1:0); Add(c.PowerRequired.Value);
                Add(c.PowerCharged.Value); Add(c.DidConsumeLastTick?1:0);
                Add(c.NotEnoughPower?1:0); Add(c.IsSurplusConsumer?1:0);
                Add(Without(c)); Add(Bucket(c)); Add(Avg(c).RawValue);
            }
            var stats=Stats(m);
            for(int i=0;i<stats.Count;++i)
            {
                ref var s=ref stats.GetRefAt(i);
                Add(Used(ref s).Value); Add(Need(ref s).Value); Add(Max(ref s).Value);
            }
            return sig;
        }

        internal static bool Process(Manager m)
        {
            long begin=Stopwatch.GetTimestamp();
            var list=Rows(m);
            var gens=Generators(m);
            var stats=Stats(m);
            int n=list.Count,g=gens.Count,k=stats.Count;
            if(k<1 || n<1) return false;
            Reserve(ref input,n); Reserve(ref dirty,n);
            Reserve(ref source,g); Reserve(ref proto,k);
            var items=list.GetBackingArray();
            bool fold=FoldEnabled(n,k);
            if(!fold)
            {
            if(!GridRead.Try(items,n,input))
            for(int i=0;i<n;++i)
            {
                if(!(items[i] is Load c) || c.GetType()!=typeof(Load)) return false;
                ref var row=ref input[i];
                row.Token=c.ProtoToken;
                row.Required=c.PowerRequired.Value;
                row.Charged=c.PowerCharged.Value;
                row.Flags=(c.IsEnabled?1:0)|(c.IsSurplusConsumer?2:0)|(c.NotEnoughPower?4:0)|(c.DidConsumeLastTick?8:0);
            }
            }
            for(int i=0;i<g;++i)
            {
                var a=gens[i];
                source[i].Quantity=Quantity(a).Value;
                source[i].Surplus=Surplus(a)?1:0;
            }
            for(int i=0;i<k;++i)
            {
                ref var s=ref stats.GetRefAt(i);
                proto[i].Consumed=Used(ref s).Value;
                proto[i].Demand=Need(ref s).Value;
                proto[i].Max=Max(ref s).Value;
            }
            Ledger ledger=new Ledger { Current=Index(m),Available=Available(m).Value,
                Consumed=m.ConsumedThisTick.Value,Demand=m.DemandedThisTick.Value,
                Extra=m.SurplusDemandedThisTick.Value,Ignore=m.IgnoreMissingPower?1:0 };
            long dispatch=Stopwatch.GetTimestamp();
            read+=dispatch-begin;
            int result;
            if(fold) result=folding!.Process(items,n,g,k,ref ledger);
            else
            fixed(Consumer* customers=input) fixed(Generator* buffers=source)
            fixed(Stat* totals=proto) fixed(int* changes=dirty)
                result=grid(customers,n,buffers,g,totals,k,&ledger,changes,dirty.Length);
            long apply=Stopwatch.GetTimestamp();
            solve+=apply-dispatch;
            // The native phase has only touched scratch. No original callback
            // has fired. Exceptional ticks can still execute entirely in-game.
            if(result==0) return false;
            if(result!=1 || (uint)ledger.Changed>(uint)n) throw new InvalidDataException("Invalid grid result");
            int committed=GridCommit.Apply(items,n,dirty,ledger.Changed);
            if(committed<0) return false;
            if(committed==0)
            for(int i=0;i<ledger.Changed;++i)
            {
                int d=dirty[i];
                var c=(Load)items[d<0?~d:d];
                Did(c)=false;
                if(d<0) continue;
                Charge(c)=c.PowerRequired;
                if(!c.IsSurplusConsumer) Without(c)=0;
            }
            for(int i=0;i<g;++i)
                if(Quantity(gens[i]).Value!=source[i].Quantity) Quantity(gens[i])=new Electricity(source[i].Quantity);
            for(int i=0;i<k;++i)
            {
                ref var s=ref stats.GetRefAt(i);
                Used(ref s)=new Electricity(proto[i].Consumed);
                Need(ref s)=new Electricity(proto[i].Demand);
                Max(ref s)=new Electricity(proto[i].Max);
            }
            Index(m)=ledger.Current;
            Available(m)=new Electricity(ledger.Available);
            Consumed(m)=new Electricity(ledger.Consumed);
            Demand(m)=new Electricity(ledger.Demand);
            Extra(m)=new Electricity(ledger.Extra);
            write+=Stopwatch.GetTimestamp()-apply;
            ++hits; loads+=n; grants+=ledger.Grants;
            return true;
        }
    }

    internal static bool Dispatch(Manager manager,bool closing)
    {
        current=manager;
        if(!Enabled) return false;
        ++attempts;
        if(closing) ++buckets;
        if(!GridCommit.Begin(closing)) return false;
        return update(manager);
    }
    internal static void Open(string root)
    {
        var path=Path.GetFullPath(Path.Combine(root,"native","CoISimWave.dll"));
        if(module!=IntPtr.Zero || IntPtr.Size!=8 || !File.Exists(path)) throw new InvalidOperationException(path);
        module=LoadLibraryExW(path,IntPtr.Zero,0x800);
        if(module==IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if(Bind<Api>("wave_api")()!=101 || sizeof(Consumer)!=16 || sizeof(Generator)!=8 ||
               sizeof(Stat)!=12 || sizeof(Ledger)!=32) throw new InvalidDataException("Grid ABI");
            grid=Bind<Grid>("wave_grid");
            var impl=typeof(Adapter<,>).MakeGenericType(
                AccessTools.Inner(typeof(Manager),"ElectricityGeneratorBuffer"),
                AccessTools.Inner(typeof(Manager),"ConsumptionLastTick"));
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(impl.TypeHandle);
            update=(Func<Manager,bool>)AccessTools.DeclaredMethod(impl,"Process").CreateDelegate(typeof(Func<Manager,bool>));
            signature=(Func<Manager,ulong>)AccessTools.DeclaredMethod(impl,"Hash").CreateDelegate(typeof(Func<Manager,ulong>));
        }
        catch { Reset(); throw; }
    }
    private static readonly bool B640=typeof(Manager).Module.ModuleVersionId==new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b");
    internal static void Install(Harmony h,string root)
    {
        var start=AccessTools.DeclaredMethod(typeof(Manager),"updateStart");
        if(!B640 && typeof(Manager).Module.ModuleVersionId!=new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") ||
           typeof(Lyst<int>).Module.ModuleVersionId!=new Guid(B640?"a4be5082-9eed-4128-bbc6-9c972a78470b":"2c132948-f4e2-4192-b4d6-d42c4bb52b19") ||
           start.GetMethodBody()?.GetILAsByteArray()?.Length!=(B640?1027:990) ||
           Harmony.GetPatchInfo(start)?.Transpilers.Count>0) throw new NotSupportedException("Grid loop");
        // b640 adds UnmetDemand only on a failed non-surplus grant. This
        // solver falls back transactionally on all unhandled shortages.
        foreach(int token in B640?new[]{0x8b10,0x8acc,0x8acd,0x8ad2,0x8b37,0x8ac0}:
                                  new[]{0x80ea,0x80a6,0x80a7,0x80ac,0x8111,0x809a})
        {
            var method=typeof(Manager).Module.ResolveMethod(0x06000000|token)!;
            if(Harmony.GetPatchInfo(method)?.Owners.Count>0) throw new NotSupportedException("Modified grid "+method);
            foreach(var op in PatchProcessor.GetOriginalInstructions(method))
                if(op.operand is MethodBase child && Harmony.GetPatchInfo(child)?.Owners.Count>0)
                    throw new NotSupportedException("Modified grid "+child);
        }
        Open(root);
        h.Patch(start,transpiler:new HarmonyMethod(typeof(WaveGrid),nameof(Replace)));
    }
    private static IEnumerable<CodeInstruction> Replace(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var code=instructions.ToList();
        int entry=code.FindIndex(c=>c.LoadsField(AccessTools.Field(typeof(Manager),"m_sortedConsumers")))-1;
        int exit=code.FindLastIndex(c=>(c.operand as MethodInfo)?.Name=="MoveNext")+2;
        if(entry<1 || code[entry].opcode!=OpCodes.Ldarg_0 || exit<=entry ||
           code[exit-1].opcode!=OpCodes.Brtrue || code[exit].opcode!=OpCodes.Ldc_I4_0 ||
           !(code[exit+1].operand is LocalBuilder loc) || loc.LocalIndex!=13 ||
           code[entry].labels.Count!=0 || code[entry].blocks.Count!=0)
            throw new InvalidProgramException("Consumer pass changed");
        var end=generator.DefineLabel();
        code[exit].labels.Add(end);
        code.InsertRange(entry,new[]{
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldloc_0),
            new CodeInstruction(OpCodes.Call,AccessTools.DeclaredMethod(typeof(WaveGrid),nameof(Dispatch))),
            new CodeInstruction(OpCodes.Brtrue,end)
        });
        return code;
    }
    internal static void BeginWindow()
    {
        read=solve=write=attempts=hits=buckets=loads=grants=0;
        folding?.Clear();
    }
    internal static string Snapshot() => "grid_sig="+signature(current??throw new InvalidOperationException("Missing grid")).ToString("x16");
    internal static string Report()
    {
        double scale=1000.0/Stopwatch.Frequency;
        return FormattableString.Invariant($"grid_attempts={attempts} grid_hits={hits} grid_buckets={buckets} grid_loads={loads} grid_grants={grants} grid_read={read*scale:F5} grid_solve={solve*scale:F5} grid_write={write*scale:F5}");
    }
    internal static void Reset()
    {
        FoldReset();
        Enabled=false; current=null; grid=null!; update=null!; signature=null!;
        if(module!=IntPtr.Zero) { FreeLibrary(module); module=IntPtr.Zero; }
        BeginWindow();
    }
}
