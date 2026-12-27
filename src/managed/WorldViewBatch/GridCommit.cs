using System;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Load=Mafi.Core.Factory.ElectricPower.ElectricityConsumer;
using Source=Mafi.Core.Factory.ElectricPower.IElectricityConsumerInternal;

namespace CoISimProfiler;

// b640. Run only after wave_grid returns a complete solution. On a
// short-bucket boundary, the native exclusion of shortages/notifications
// also proves no subscriber can observe a partially closed bucket.
// CloseInfoOverlayBucket reads only that customer's own average and sum.
// Overflow can log, so reject the entire tick before the first write.
internal static class GridCommit
{
    private static readonly AccessTools.FieldRef<Load,int> sum=
        AccessTools.FieldRefAccess<Load,int>("m_consumedInBucket");
    private static Action<Source[],int[],int> scatter=null!;
    private static bool closing;
    private static int available,mode,commits,writes,intervals,meters,refused;
    private static long recording,writing;
    internal static void BeginWindow()
    {
        commits=writes=intervals=meters=refused=0;
        recording=writing=0;
    }
    internal static void Select(int choice)
    {
        if((uint)choice>3) throw new ArgumentOutOfRangeException(nameof(choice));
        mode=available&choice;
        BeginWindow();
    }
    internal static void Reset()
    {
        closing=false; scatter=null!; available=0; Select(0);
    }
    internal static string Report()=>FormattableString.Invariant(
        $"gco_cap={available} gco_mode={mode} gco_calls={commits} gco_writes={writes} gco_periods={intervals} gco_meters={meters} gco_stock={refused} gco_close_ms={recording*1000.0/Stopwatch.Frequency:F4} gco_scatter_ms={writing*1000.0/Stopwatch.Frequency:F4}");
    internal static bool Begin(bool close)
    {
        closing=close;
        return !close || (mode&2)!=0;
    }
    // -1 = rerun the complete stock manager. 0 = let the existing
    // WaveGrid consumer write loop run. 1 = already wrote all customers.
    internal static int Apply(Source[] items,int n,int[] dirty,int changed)
    {
        if(closing)
        {
            long start=Stopwatch.GetTimestamp();
            // The original uses FromFraction(bucket,60). This bound leaves
            // the rounded (bucket*1024 +/- 30)/60 inside a signed Int32.
            for(int i=0;i<n;i++)
            {
                int p=sum((Load)items[i]);
                if(p < -125829119 || p>125829119)
                {
                    ++refused;
                    return -1;
                }
            }
            for(int i=0;i<n;i++) ((Load)items[i]).CloseInfoOverlayBucket();
            ++intervals;
            meters+=n;
            recording+=Stopwatch.GetTimestamp()-start;
        }
        if((mode&1)==0) return 0;
        long t=Stopwatch.GetTimestamp();
        scatter(items,dirty,changed);
        writing+=Stopwatch.GetTimestamp()-t;
        ++commits;
        writes+=changed;
        return 1;
    }
    // One delegate for the full ordered scatter rather than up to three
    // FieldRef calls per customer. Reading live Required and Surplus keeps
    // the old behavior even for unusual repeated indices.
    private static Action<Source[],int[],int> Writer()
    {
        var method=new DynamicMethod("CommitPowerChanges",typeof(void),
            new[]{typeof(Source[]),typeof(int[]),typeof(int)},typeof(GridCommit),true);
        var il=method.GetILGenerator();
        var i=il.DeclareLocal(typeof(int));
        var d=il.DeclareLocal(typeof(int));
        var p=il.DeclareLocal(typeof(Load));
        var test=il.DefineLabel();
        var loop=il.DefineLabel();
        var pick=il.DefineLabel();
        var next=il.DefineLabel();
        FieldInfo Auto(string n)=>AccessTools.DeclaredField(typeof(Load),"<"+n+">k__BackingField")
            ??throw new MissingFieldException(typeof(Load).Name,n);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc,i);
        il.Emit(OpCodes.Br,test);
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc,i);
        il.Emit(OpCodes.Ldelem_I4);
        il.Emit(OpCodes.Stloc,d);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc,d);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Bge,pick);
        il.Emit(OpCodes.Not);
        il.MarkLabel(pick);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Castclass,typeof(Load));
        il.Emit(OpCodes.Stloc,p);
        il.Emit(OpCodes.Ldloc,p);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld,Auto("DidConsumeLastTick"));
        il.Emit(OpCodes.Ldloc,d);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Blt,next);
        il.Emit(OpCodes.Ldloc,p);
        il.Emit(OpCodes.Ldloc,p);
        il.Emit(OpCodes.Ldfld,Auto("PowerRequired"));
        il.Emit(OpCodes.Stfld,Auto("PowerCharged"));
        il.Emit(OpCodes.Ldloc,p);
        il.Emit(OpCodes.Ldfld,Auto("IsSurplusConsumer"));
        il.Emit(OpCodes.Brtrue,next);
        il.Emit(OpCodes.Ldloc,p);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld,AccessTools.DeclaredField(typeof(Load),"m_ticksWithoutPower"));
        il.MarkLabel(next);
        il.Emit(OpCodes.Ldloc,i);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc,i);
        il.MarkLabel(test);
        il.Emit(OpCodes.Ldloc,i);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Blt,loop);
        il.Emit(OpCodes.Ret);
        return (Action<Source[],int[],int>)method.CreateDelegate(typeof(Action<Source[],int[],int>));
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Load).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        bool Plain(MethodInfo? m,int n)=>m!=null && m.GetMethodBody()?.GetILAsByteArray()?.Length==n &&
            !(Harmony.GetPatchInfo(m)?.Owners.Count>0);
        if(Plain(AccessTools.DeclaredPropertyGetter(typeof(Load),"IsSurplusConsumer"),7) &&
           Plain(AccessTools.DeclaredPropertyGetter(typeof(Load),"PowerRequired"),7))
        {
            scatter=Writer();
            available|=1;
        }
        var type=typeof(Load).Assembly.GetType("Mafi.Core.Utils.InfoOverlayAverage",true)!;
        if(!Plain(AccessTools.DeclaredMethod(typeof(Load),"CloseInfoOverlayBucket"),31) ||
           !Plain(AccessTools.DeclaredMethod(type,"CloseCompactBucket"),22) ||
           !Plain(AccessTools.DeclaredMethod(type,"stepTowards"),93) ||
           !Plain(AccessTools.DeclaredMethod(typeof(Fix32),"FromFraction",new[]{typeof(long),typeof(long)}),190) ||
           !Plain(AccessTools.DeclaredMethod(typeof(Fix32),"FromRaw",new[]{typeof(int)}),7)) return;
        available|=2;
    }
}
