using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using CoISimProfiler;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.PathFinding;
using Mafi.Core.Vehicles.Trucks;

internal sealed partial class FleetBridge
{
    // Bind a packet to the roster row, not the rank among the trucks that
    // happen to move today. Each lane owns the exact same slots during copy
    // and solve. Managed-object access is confined to the frozen read phase.
    // Main-thread replay may start as soon as every reader has published.
    private sealed class ReadPhase
    {
        internal readonly int Workers;
        internal readonly int[] Flags;
        internal int Failures,Rows,Frames;
        internal volatile bool Gathering;
        internal long Wait;
        internal ReadPhase(int lanes)
        {
            Workers=lanes;Flags=new int[lanes*32];
        }
    }
    private ReadPhase? readPhase;
    internal static string PackedReport()
    {
        var r=timeline?.readPhase;
        return r==null?"packed_frames=0":
            FormattableString.Invariant($"packed_frames={r.Frames} packed_rows={r.Rows} packed_failed={r.Failures} packed_wait_ms={r.Wait*1000.0/Stopwatch.Frequency:F4}");
    }
    internal static void InstallPacked(Harmony h)
    {
        var t=timeline??throw new InvalidOperationException("Install the timeline before packed reads");
        if(t.runner!=0 || !t.kernel.Overlap || t.readPhase!=null)throw new InvalidOperationException("Invalid packed timeline");
        var workers=(Array)AccessTools.Field(typeof(CurrentFleet),"workers").GetValue(t.kernel)!;
        int block=(int)AccessTools.Field(typeof(CurrentFleet),"Block").GetRawConstantValue();
        if(block!=8 || workers.Length<1)throw new NotSupportedException("Unknown numeric lane configuration");
        void Check(Type type,params string[] names)
        {
            foreach(var name in names)
            {
                var methods=AccessTools.GetDeclaredMethods(type).Where(m=>m.Name==name).ToArray();
                if(methods.Length==0 || methods.Any(m=>Harmony.GetPatchInfo(m)?.Owners.Count>0))
                    throw new NotSupportedException("Unexpected reader "+type.Name+"."+name);
            }
        }
        Check(typeof(DynamicGroundEntity),"get_IsSpawned");
        Check(typeof(DrivingEntity),"get_DrivingState","get_TargetIsTerminal","get_CurrentOrLastDrivingTarget");
        Check(typeof(PathFindingEntity),"get_PfState","get_PathFindingParams");
        Check(typeof(Mafi.Core.Entities.Entity),"get_IsDestroyed","get_Id");
        Check(typeof(CurrentFleet),"Begin","Range");
        t.readPhase=new ReadPhase(workers.Length);
        h.Patch(AccessTools.DeclaredMethod(typeof(FleetBridge),nameof(Open)),
            transpiler:new HarmonyMethod(typeof(FleetBridge),nameof(StartPacked)));
        h.Patch(AccessTools.DeclaredMethod(typeof(CurrentFleet),"Range"),
            prefix:new HarmonyMethod(typeof(FleetBridge),nameof(ReadLane)));
    }
    private static IEnumerable<CodeInstruction> StartPacked(IEnumerable<CodeInstruction> instructions)
    {
        var code=instructions.ToList();
        var gather=code.Single(op=>op.Calls(AccessTools.DeclaredMethod(typeof(FleetBridge),nameof(Gather))));
        var solve=code.Single(op=>op.Calls(AccessTools.DeclaredMethod(typeof(CurrentFleet),"Begin")));
        gather.operand=AccessTools.DeclaredMethod(typeof(FleetBridge),nameof(PreparePacked));
        solve.opcode=OpCodes.Call;
        solve.operand=AccessTools.DeclaredMethod(typeof(FleetBridge),nameof(BeginPacked));
        return code;
    }
    private int PreparePacked()
    {
        var phase=readPhase!;
        ++phase.Frames;
        for(int i=0;i<phase.Workers;++i)phase.Flags[i*32]=0;
        return count;
    }
    private static void BeginPacked(CurrentFleet instance,int n)
    {
        var t=timeline!;
        var phase=t.readPhase!;
        phase.Gathering=true;
        instance.Begin(n);
        try
        {
            // IDs and roster order have one writer, even on index collisions.
            for(int i=0;i<n;++i)t.index![t.trucks[i].Id.Value&(t.index.Length-1)]=i;
        }
        finally
        {
            long start=Stopwatch.GetTimestamp();
            int accepted=0;
            for(int i=0;i<phase.Workers;++i)
            {
                int done;
                int attempts=0;
                while((done=Volatile.Read(ref phase.Flags[i*32]))==0)
                {
                    Thread.SpinWait(32);
                    if(++attempts!=256)continue;
                    attempts=0;
                    if(Stopwatch.GetTimestamp()-start<Stopwatch.Frequency/20)continue;
                    // A failed or missing hook can never expose a stale
                    // packet, or release a lane still reading live objects.
                    instance.Join();
                    for(int k=0;k<n;++k)t.slots[k]=-1;
                    accepted=0;i=phase.Workers;done=-1;break;
                }
                if(done<0)++phase.Failures;
                else accepted+=done-1;
            }
            phase.Gathering=false;
            phase.Wait+=Stopwatch.GetTimestamp()-start;
            phase.Rows+=accepted;
            t.Gathered+=accepted;
        }
    }
    private static void ReadLane(CurrentFleet __instance,int lane)
    {
        var t=timeline;
        var phase=t?.readPhase;
        if(phase==null || !phase.Gathering || !ReferenceEquals(t!.kernel,__instance) || lane<1 || lane>phase.Workers)return;
        int start=(lane-1)*8,stride=phase.Workers*8,done=1;
        try
        {
            for(int first=start;first<t.count;first+=stride)
            {
                int end=Math.Min(first+8,t.count);
                for(int row=first;row<end;++row)if(t.ReadPacket(row))++done;
            }
        }
        catch(Exception)
        {
            // All or nothing for one reader. The solver rejects zero speed
            // before consulting any tuning fields. The live vehicle path is
            // untouched and will do the work for these rows.
            for(int first=start;first<t.count;first+=stride)
            {
                int end=Math.Min(first+8,t.count);
                for(int row=first;row<end;++row)
                {
                    t.slots[row]=-1;t.kernel.Inputs[row].Speed=default;
                }
            }
            done=-1;
        }
        finally{Volatile.Write(ref phase.Flags[(lane-1)*32],done);}
    }
    private bool ReadPacket(int i)
    {
        slots[i]=-1;
        ref var packet=ref kernel.Inputs[i];
        packet.Speed=default;
        var v=trucks[i];
        if(!v.IsSpawned || !Ordinary(v))return false;
        var pathPart=Segment(v).ValueOrNull;
        if(pathPart==null)return false;
        var d=v.DrivingData;
        var engine=Motor(v);
        ref var tune=ref kernel.Fleet[i];
        if(!ReferenceEquals(models[i],d) || tune.Max!=Max(engine) || tune.Accel!=Accel(engine) ||
           !VerifyModel(d,in tune))
        {
            if(!TuneModel(d,Max(engine),Accel(engine),out tune))
            {
                models[i]=null;
                return false;
            }
            models[i]=d;
        }
        tune.HalfSize=((DrivingEntity)v).Prototype.EntitySize.X.HalfFast;
        tune.Clearance=v.PathFindingParams.MinSizeClearance.Value;
        packet.Goal=v.CurrentOrLastDrivingTarget;
        packet.Start=v.Position2f;packet.Heading=v.Direction;
        packet.Speed=engine.Speed;packet.Wheel=Steering(v).Speed;
        packet.Limit=Limit(v);packet.Terminal=v.TargetIsTerminal;
        var points=pathPart.PathRawReversed;
        packet.Remaining=points.Count;
        if(points.Count>0)packet.RawNext=points.Last;
        slots[i]=i;
        return true;
    }
    private static bool TuneModel(DrivingData d,Fix32 max,Fix32 accel,out CurrentFleet.Tune tune)
    {
        tune=default;
        var angle=d.MaxSteeringAngle;
        if(d.CanTurnInPlace || angle.Degrees.RawValue<5120 || angle.Degrees.RawValue>75*1024 ||
           d.MaxForwardsSpeed.Value.RawValue<=0 || d.MaxForwardsSpeed.Value.RawValue>16384 ||
           d.AxlesDistance.Value.RawValue<=0 || d.AxlesDistance.Value.RawValue>65536 ||
           d.NonSteeringAxleOffset.IsNegative || d.NonSteeringAxleOffset>d.AxlesDistance ||
           d.Braking.Value.RawValue<=0 || d.Braking.Value.RawValue>16384 ||
           d.BrakingConservativness<1 || d.BrakingConservativness>10 ||
           d.SteeringSpeedMult.RawValue<0 || d.SteeringSpeedMult>Percent.Hundred ||
           d.MaxSteeringSpeed.Degrees<=0 || d.MaxSteeringSpeed.Degrees>180 ||
           max<=0 || max>16 || accel<0 || accel>16)return false;
        tune=new CurrentFleet.Tune{
            Axles=d.AxlesDistance.Value,Rear=d.NonSteeringAxleOffset.Value,Angle=angle,
            Steer=angle.Degrees,SteerStep=d.MaxSteeringSpeed.Degrees,Max=max,Accel=accel,
            Brake=d.Braking.Value,Safety=d.BrakingConservativness,
            Turning=d.AxlesDistance.Value/(0.9.ToFix32()*angle).Tan().ToFix32(),
            Top=d.MaxForwardsSpeed,TurnFraction=d.SteeringSpeedMult,
            TurnCap=d.MaxForwardsSpeed.ScaledBy(d.SteeringSpeedMult)};
        return true;
    }
}
