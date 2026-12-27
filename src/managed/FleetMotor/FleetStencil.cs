using System;
using System.Linq;
using System.Threading;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mask=Mafi.Numerics.UInt128;

// Compile the geometric part of hundreds of path checks on the two numeric
// workers. Only the live owner reads dirty masks and occupancy. Cached
// records contain coordinates and bit masks, never managed addresses.
internal sealed unsafe partial class FleetBridge
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Seed
    {
        internal Tile2i Start,A,B,C;
        internal Mask Mask;
        internal int Count,Reserved;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int StencilCheck(int size,int trial);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int StencilWorker(byte* records,Seed* seeds,sbyte* geometry,int begin,int end,int stride);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int StencilStep(PinGrid* map,MotorTrial* query,byte* record,int* counts);
    private sealed class Stencils
    {
        internal readonly int Size,Workers;
        internal readonly Seed[] Seeds;
        internal readonly byte[] Plans;
        internal readonly int[] Rank,Ready,Stats;
        internal int Compiled;
        internal readonly sbyte[] Offset;
        internal readonly StencilWorker Compile;
        internal readonly StencilStep Apply;
        internal int Frame,Mode,Calls,Late,Checks,Mismatch;
        internal Stencils(int capacity,int lanes,Func<string,IntPtr> resolve)
        {
            T Get<T>(string key) where T:class=>(T)(object)Marshal.GetDelegateForFunctionPointer(resolve(key),typeof(T));
            Size=Get<StencilCheck>("fm_stencil_check")(sizeof(Seed),sizeof(MotorTrial));
            Seed seed=default;
            if(Size<1024||Size>8192||sizeof(Seed)!=56||(byte*)&seed.Mask-(byte*)&seed!=32||
                (byte*)&seed.Count-(byte*)&seed!=48||lanes<1)throw new NotSupportedException("Fleet stencil ABI");
            Compile=Get<StencilWorker>("fm_stencil_compile");Apply=Get<StencilStep>("fm_stencil_step");
            Workers=lanes;Rank=new int[capacity];Ready=new int[capacity];Stats=new int[3];
            Plans=new byte[checked(Size*capacity)];Seeds=new Seed[capacity];
            Offset=(sbyte[])RouteField(typeof(MotorPins),"Lines").GetValue(null)!;
            if(Offset.Length!=65*65*66)throw new NotSupportedException("Fleet raster");
        }
        internal void Work(FleetBridge b,int begin,int end)
        {
            if(Mode==0 || Mismatch!=0)return;
            // The current roster is frozen until Join. A changed path may
            // yield a useless shape, but every array is checked locally and
            // the owner rechecks each operand before considering the plan.
            for(int slot=begin;slot<end;slot++)
            {
                ref var seed=ref Seeds[slot];
                seed.Count=0;
                if(!b.kernel.Outputs[slot].Ready)continue;
                var vehicle=b.trucks[Rank[slot]];
                var seg=Segment(vehicle).Value;
                if(seg==null)continue;
                ref var path=ref seg.PathRawReversed;
                var nodes=Volatile.Read(ref ReadMap.Nodes(ref path));
                int n=Volatile.Read(ref ReadMap.Count(ref path));
                if(nodes==null||n<=0||n>nodes.Length)continue;
                bool pop=b.kernel.Outputs[slot].Pop;
                seed.Start=pop?nodes[--n]:RawTarget(vehicle);
                if(n==0)continue;
                seed.A=nodes[n-1];
                if(n>1)seed.B=nodes[n-2];
                if(n>2)seed.C=nodes[n-3];
                seed.Mask=Footprint(vehicle);
                seed.Count=Math.Min(n,3);
            }
            int built;
            fixed(byte* records=Plans)
            fixed(Seed* input=Seeds)
            fixed(sbyte* lines=Offset)
                built=Compile(records,input,lines,begin,end,1);
            Interlocked.Add(ref Compiled,built);
            // The existing CurrentFleet publication follows every SolveRows
            // postfix and releases both numeric poses and these masks at once.
            for(int i=begin;i<end;i++)Ready[i]=Frame;
        }
    }
    private Stencils? stencil;
    internal static void InstallStencil(Harmony h,Func<string,IntPtr> resolve)
    {
        var b=timeline??throw new InvalidOperationException("Install timeline first");
        if(b.stencil!=null||motorPins==null||b.through==null||b.cross==null||b.runner!=0||!b.kernel.Overlap)
            throw new NotSupportedException("Stencil requires Motor, Through and Connections");
        var workers=(Array)RouteField(typeof(CurrentFleet),"workers").GetValue(b.kernel)!;
        b.stencil=new Stencils(b.trucks.Length,workers.Length,resolve);
        h.Patch(RouteMethod(RouteB,nameof(Gather)),postfix:new HarmonyMethod(RouteB,nameof(StartStencil)));
        h.Patch(RouteMethod(typeof(CurrentFleet),"SolveRows"),postfix:new HarmonyMethod(RouteB,nameof(PrepareStencil)));
        h.Patch(RouteMethod(RouteB,nameof(MotorAdvance)),transpiler:new HarmonyMethod(RouteB,nameof(StencilHook)){priority=Priority.Last-1400});
    }
    private static IEnumerable<CodeInstruction> StencilHook(IEnumerable<CodeInstruction> instructions)
    {
        var code=instructions.ToList();
        var site=code.Single(x=>x.Calls(RouteMethod(RouteB,nameof(RunMotor))));
        site.operand=RouteMethod(RouteB,nameof(RunStencil));return code;
    }
    private static void StartStencil(FleetBridge __instance)
    {
        var d=__instance.stencil;
        if(d==null)return;
        if(d.Frame==int.MaxValue)d.Mode=0;
        else ++d.Frame;
        if(d.Mode==0)return;
        for(int i=0;i<__instance.count;i++)
        {
            int slot=__instance.slots[i];
            if(slot>=0)d.Rank[slot]=i;
        }
    }
    private static void PrepareStencil(CurrentFleet __instance,int begin,int last)
    {
        var b=timeline;
        if(b!=null&&ReferenceEquals(b.kernel,__instance))b.stencil?.Work(b,begin,last);
    }
    internal static void SelectStencil(int mode)
    {
        var b=timeline;var d=b?.stencil;
        if(b==null||d==null||Volatile.Read(ref b.runner)!=0||(uint)mode>2||d.Frame==int.MaxValue)
            throw new InvalidOperationException("Select Stencil between passes");
        d.Mode=mode;d.Calls=d.Checks=d.Late=0;Array.Clear(d.Stats,0,d.Stats.Length);
        d.Compiled=0;
    }
    internal static string StencilReport()
    {
        var d=timeline?.stencil;
        if(d==null)return "sc_mode=0";
        int built=d.Compiled;
        return $"sc_mode={d.Mode} sc_plan={built} sc_path={d.Calls} sc_late={d.Late} sc_hit={d.Stats[0]} "+
            $"sc_visits={d.Stats[1]} sc_chunks={d.Stats[2]} sc_check={d.Checks} sc_diff={d.Mismatch}";
    }
    private static int RunStencil(MotorPins pins,PinGrid* map,MotorTrial* query)
    {
        var b=active;
        var s=b?.stencil;
        if(s==null||s.Mode==0||query->Targets==0||s.Mismatch!=0)return pins.Step(map,query);
        ++s.Calls;
        int rank=b!.slots[b.used];
        if((uint)rank>=(uint)s.Ready.Length||s.Ready[rank]!=s.Frame)
        {++s.Late;return pins.Step(map,query);}
        fixed(byte* start=s.Plans)
        fixed(int* stats=s.Stats)
        {
            byte* row=start+rank*s.Size;
            if(s.Mode==2&&(s.Calls&127)!=0)return s.Apply(map,query,row,stats);
            var test=*query;test.Apply=0;
            int guess=s.Apply(map,&test,row,stats);
            int real=pins.Step(map,query);
            // The new chunk order can encounter an unbound neighbor sooner.
            // Binding is lazy. Compare only resolved answers.
            if(test.Need<0&&query->Need<0){++s.Checks;if(guess!=real)++s.Mismatch;}
            return real;
        }
    }
}
