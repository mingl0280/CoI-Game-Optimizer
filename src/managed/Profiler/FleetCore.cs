using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Roads;
using Mafi.Core.Vehicles.Trucks;
using Mafi.Numerics;

namespace CoISimProfiler;

// Off-thread forecasts, one update ahead. Only a fully revalidated forecast
// may commit. Obstacles, road changes, arrivals, jobs, fuel and movement
// events stay in the original order, on the simulation thread.
internal static partial class FleetCore
{
    private const int AuditCount = 256;
    private static readonly Type Drive = typeof(DrivingEntity);
    private static readonly Fix64 StopThreshold = (Fix64)AccessTools.Field(Drive,"DRIVING_STOP_THRESHOLD_SQR").GetValue(null)!;
    private static readonly AngleDegrees1f Behind = (AngleDegrees1f)AccessTools.Field(Drive,"s_goalBehindAngle").GetValue(null)!;
    private static readonly Fix32 ReachFactor = 0.9.ToFix32();
    private static readonly Fix32 Close = 0.05.Tiles().Value;
    private static readonly Percent Scale = 120.Percent();
    private static readonly AccessTools.FieldRef<DrivingEntity,Tile2f> Target = Field<Tile2f>("DrivingTarget");
    private static readonly AccessTools.FieldRef<DrivingEntity,RelTile1f> Limit = Field<RelTile1f>("m_speedLimitPerTick");
    private static readonly AccessTools.FieldRef<DrivingEntity,bool> Reverse = Field<bool>("m_driveBackwards");
    private static readonly AccessTools.FieldRef<DrivingEntity,bool> Approach = Field<bool>("m_approachingRoad");
    private static readonly AccessTools.FieldRef<DrivingEntity,bool> NoCheck = Field<bool>("m_doNotSlowDownForObstacles");
    private static readonly AccessTools.FieldRef<DrivingEntity,RoadPathSegment> Segment = Field<RoadPathSegment>("m_currentRoadSegment");
    private static readonly AccessTools.FieldRef<DrivingEntity,SmoothDriver> Motor = Field<SmoothDriver>("m_speedDriver");
    private static readonly AccessTools.FieldRef<DrivingEntity,SmoothDriver> Wheel = Field<SmoothDriver>("m_steeringDriver");
    private static readonly AccessTools.FieldRef<SmoothDriver,Fix32> Speed = Scalar("<Speed>k__BackingField");
    private static readonly AccessTools.FieldRef<SmoothDriver,Fix32> MaxForward = Scalar("m_maxForwardsSpeed");
    private static readonly AccessTools.FieldRef<SmoothDriver,Fix32> MaxBack = Scalar("m_maxBackwardsSpeed");
    private static readonly AccessTools.FieldRef<SmoothDriver,Fix32> Accel = Scalar("m_maxAcceleration");
    private static readonly AccessTools.FieldRef<SmoothDriver,Fix32> Brake = Scalar("m_maxBraking");
    private static readonly AccessTools.FieldRef<SmoothDriver,Fix32> Safety = Scalar("m_brakingConservativeness");
    private static AccessTools.FieldRef<DrivingEntity,T> Field<T>(string n) => AccessTools.FieldRefAccess<DrivingEntity,T>(n);
    private static AccessTools.FieldRef<SmoothDriver,Fix32> Scalar(string n) => AccessTools.FieldRefAccess<SmoothDriver,Fix32>(n);
    private static readonly Func<DrivingEntity,RelTile1f,bool> IsClear =
        (Func<DrivingEntity,RelTile1f,bool>)AccessTools.DeclaredMethod(Drive,"canDriveForwards")
            .CreateDelegate(typeof(Func<DrivingEntity,RelTile1f,bool>));

    private sealed class Work
    {
        internal Input[] Inputs = new Input[512];
        internal Output[] Results = new Output[512];
        internal int Count, Pending;
        internal bool Fault;
        private static readonly WaitCallback Run = RunChunk;
        private static void RunChunk(object? state)
        {
            var work = (Work)state!;
            try
            {
                for (int i=0;i<work.Count;i++)
                    work.Results[i] = Predict(in work.Inputs[i]);
            }
            catch (Exception) { work.Fault = true; }
            finally { Volatile.Write(ref work.Pending,0); }
        }

        internal void Start()
        {
            if (Count == 0) return;
            Volatile.Write(ref Pending,1);
            try
            {
                if (ThreadPool.QueueUserWorkItem(Run,this)) return;
            }
            catch (Exception) { }
            Fault = true;
            Volatile.Write(ref Pending,0);
        }
    }

    // These references never cross the worker boundary. Keep identity separate
    // from numerical states so the worker scans compact, contiguous value rows.
    private sealed class Batch
    {
        internal readonly Work Work = new Work();
        internal DrivingEntity?[] Entities = new DrivingEntity?[512];
        internal DrivingData?[] Data = new DrivingData?[512];

        internal void Clear()
        {
            Array.Clear(Entities,0,Work.Count);
            Array.Clear(Data,0,Work.Count);
            Work.Count=0;
        }

        internal void Grow()
        {
            int length=Entities.Length*2;
            Array.Resize(ref Entities,length);
            Array.Resize(ref Data,length);
            Array.Resize(ref Work.Inputs,length);
            Array.Resize(ref Work.Results,length);
        }
    }

    private sealed class Run
    {
        internal Batch Previous=new Batch(), Next=new Batch();
        internal int Cursor, Owner;
        internal int Verified;
        internal bool Failed;
        internal DrivingEntity? Checking;
        internal bool WasOpen;
        internal Output Expected;
        internal int Frames, Busy, Queued, Tried, Found, Valid, Hit, Applied, Checked, Errors, Blocked;
    }
    private static Run? run;
    [ThreadStatic] private static Run? active;
    private static volatile bool enabled;
    internal static bool Enabled
    {
        get => enabled;
        set => enabled=value;
    }

    internal static string Report()
    {
        var r=run;
        if (r==null) return "fleet_installed=0";
        string s=$"fleet_frames={r.Frames} fleet_busy={r.Busy} fleet_queued={r.Queued} fleet_attempts={r.Tried} fleet_hits={r.Hit} fleet_applied={r.Applied} fleet_audits={r.Checked} fleet_verified={r.Verified} fleet_blocked={r.Blocked} fleet_errors={r.Errors} fleet_disabled={(r.Failed?1:0)}";
        s+=$" fleet_found={r.Found} fleet_valid={r.Valid}";
        r.Frames=r.Busy=r.Queued=r.Tried=r.Found=r.Valid=r.Hit=r.Applied=r.Checked=r.Blocked=r.Errors=0;
        return s;
    }
    internal static void Reset()
    {
        enabled=false;
        run=null;
        active=null;
    }

    private static void Fail(Run r)
    {
        r.Errors++;
        r.Failed=true;
    }

    internal static void Begin(out bool __state)
    {
        var r=run;
        __state=false;
        if (!enabled || r==null || r.Failed) return;
        if (Interlocked.CompareExchange(ref r.Owner,1,0)!=0) { Fail(r); return; }
        __state=true;
        var work=r.Previous.Work;
        if (Volatile.Read(ref work.Pending)!=0)
        {
            r.Busy++;
            return;
        }
        if (work.Fault) { Fail(r); return; }
        r.Frames++;
        r.Cursor=0;
        active=r;
    }

    internal static void End(bool __state,Exception? __exception)
    {
        if (!__state) return;
        var r=run;
        if (r==null) return;
        bool ready=ReferenceEquals(active,r);
        active=null;
        try
        {
            if (__exception!=null || r.Checking!=null) Fail(r);
            if (!ready || r.Failed) return;
            var reuse=r.Previous;
            reuse.Clear();
            r.Previous=r.Next;
            r.Next=reuse;
            r.Queued+=r.Previous.Work.Count;
            r.Previous.Work.Start();
        }
        finally { Volatile.Write(ref r.Owner,0); }
    }

    internal static void Gather(DrivingEntity __instance)
    {
        var r=active;
        var v=__instance;
        if (r==null || r.Failed || v.DrivingState!=DrivingState.DrivingForwards || v.GetType()!=typeof(Truck)) return;
        try
        {
            var d=v.DrivingData;
            if (d.CanTurnInPlace || Reverse(v) || Approach(v) || Segment(v).IsValid) return;
            var speed=Motor(v);
            if (speed.Speed.RawValue<=0) return;
            var wheel=Wheel(v);
            var b=r.Next;
            int i=b.Work.Count;
            if (i==b.Entities.Length) b.Grow();
            b.Entities[i]=v;
            b.Data[i]=d;
            b.Work.Inputs[i]=new Input {
                Position=v.Position2f, Target=Target(v), Heading=v.Direction,
                MaxTurn=d.MaxSteeringAngle, Axles=d.AxlesDistance.Value, Rear=d.NonSteeringAxleOffset.Value,
                TurnStep=d.MaxSteeringSpeed.Degrees, TurnFactor=d.SteeringSpeedMult, MaxSpeed=d.MaxForwardsSpeed,
                Speed=speed.Speed, Brake=Brake(speed), Safety=Safety(speed), Accel=Accel(speed), DriveMax=MaxForward(speed),
                Steering=wheel.Speed, Limit=Limit(v), Terminal=v.TargetIsTerminal
            };
            b.Work.Count++;
        }
        catch (Exception) { Fail(r); }
    }
    private static bool Match(DrivingEntity v, in Input q, SmoothDriver speed, SmoothDriver wheel)
    {
        return Target(v)==q.Target && v.Position2f==q.Position && v.Direction==q.Heading &&
            Limit(v)==q.Limit && v.TargetIsTerminal==q.Terminal &&
            !Reverse(v) && !Approach(v) && !Segment(v).IsValid &&
            speed.Speed==q.Speed && wheel.Speed==q.Steering &&
            MaxForward(speed)==q.DriveMax && Accel(speed)==q.Accel &&
            Brake(speed)==q.Brake && Safety(speed)==q.Safety && MaxBack(speed)>=0 &&
            MaxForward(wheel)==q.MaxTurn.Degrees && MaxBack(wheel)==q.MaxTurn.Degrees &&
            Accel(wheel)==q.TurnStep && Brake(wheel)==q.TurnStep;
    }

    private static bool Apply(DrivingEntity v, ref DrivingState __result)
    {
        var r=active;
        if (r==null || r.Failed || v.GetType()!=typeof(Truck)) return true;
        if (r.Checking!=null) { Fail(r); return true; }
        r.Tried++;
        var b=r.Previous;
        // Advancing at most a short distance handles trucks entering/leaving
        // the state in the middle of the ordered list. A miss is always safe.
        int i=r.Cursor, end=Math.Min(i+12,b.Work.Count);
        while (i<end && !ReferenceEquals(b.Entities[i],v)) i++;
        if (i>=end) return true;
        r.Cursor=i+1;
        r.Found++;
        ref var output=ref b.Work.Results[i];
        if (!output.Valid || !ReferenceEquals(b.Data[i],v.DrivingData)) return true;
        r.Valid++;
        var speed=Motor(v);
        var wheel=Wheel(v);
        if (!Match(v,in b.Work.Inputs[i],speed,wheel)) return true;
        r.Hit++;
        if (r.Verified<AuditCount || (r.Hit & 127)==0)
        {
            r.Checking=v;
            r.Expected=output;
            r.WasOpen=true;
            return true;
        }
        // SmoothDriver.StartUpdate has already committed both LastStepSpeed
        // values. The stock KeepSpeed methods change only the Speed fields.
        // Never run the original method after a side effect or a live query.
        Speed(wheel)=output.Steering;
        bool canGo=NoCheck(v) || IsClear(v,output.Stop);
        if (!canGo) r.Blocked++;
        Speed(speed)=canGo ? output.Open : output.Blocked;
        __result=DrivingState.DrivingForwards;
        r.Applied++;
        return false;
    }

    private static bool BeforeDrive(DrivingEntity __instance, ref DrivingState __result) =>
        Apply(__instance,ref __result);

    private static void AfterDrive(DrivingEntity __instance, DrivingState __result)
    {
        var r=active;
        if (r==null || !ReferenceEquals(r.Checking,__instance)) return;
        r.Checking=null;
        r.Checked++;
        if (__result!=DrivingState.DrivingForwards ||
            Wheel(__instance).Speed!=r.Expected.Steering ||
            Motor(__instance).Speed!=(r.WasOpen?r.Expected.Open:r.Expected.Blocked)) Fail(r);
        else if (r.Verified<AuditCount) r.Verified++;
    }

    private static RelTile1f ObserveDistance(RelTile1f stop)
    {
        var r=active;
        if (r?.Checking!=null && stop!=r.Expected.Stop) Fail(r);
        return stop;
    }

    private static bool ObserveObstacle(bool canGo)
    {
        var r=active;
        if (r?.Checking!=null) r.WasOpen=canGo;
        return canGo;
    }

    private static IEnumerable<CodeInstruction> Observe(IEnumerable<CodeInstruction> instructions)
    {
        var list=instructions.ToList();
        int probe=list.FindIndex(c=>c.Calls(AccessTools.DeclaredMethod(Drive,"canDriveForwards")));
        if (probe<1 || (list[probe-1].operand as MethodInfo)?.Name!="get_DistanceToFullStop")
            throw new NotSupportedException("Unknown obstacle call site.");
        list.Insert(probe+1,new CodeInstruction(OpCodes.Call,AccessTools.DeclaredMethod(typeof(FleetCore),nameof(ObserveObstacle))));
        list.Insert(probe,new CodeInstruction(OpCodes.Call,AccessTools.DeclaredMethod(typeof(FleetCore),nameof(ObserveDistance))));
        return list;
    }

    private static IEnumerable<MethodInfo> Dependencies(MethodInfo method)
    {
        var code=PatchProcessor.GetOriginalInstructions(method);
        // In the checked build exactly one direct call to Log.Error(string)
        // is guarded by a missing line intersection. Predict rejects that
        // case before any write. The original method, including its patched
        // logger, executes on the sim thread. Do not exempt other call sites.
        bool fallbackLog=method.DeclaringType==Drive && method.MetadataToken==0x06008da8 &&
            method.Name=="getRequiredSteeringAngleFor" && code.Count==159 &&
            code[75].Calls(AccessTools.DeclaredMethod(typeof(Line2f),"Intersect",new[]{typeof(Line2f)})) &&
            code[78].Calls(AccessTools.PropertyGetter(typeof(Vector2f?),"HasValue")) &&
            code[79].opcode==OpCodes.Brtrue && code[79].operand is Label success &&
            code[94].labels.Contains(success) && code[80].opcode==OpCodes.Ldstr &&
            code[81].Calls(AccessTools.DeclaredMethod(typeof(Log),"Error",new[]{typeof(string)}));
        for(int i=0;i<code.Count;i++)
            if (!(fallbackLog && i==81) && code[i].operand is MethodInfo target) yield return target;
    }

    internal static void Install(Harmony h)
    {
        var step=AccessTools.DeclaredMethod(typeof(EntitiesManager),"simUpdate");
        var update=AccessTools.DeclaredMethod(Drive,"SimUpdateInternal");
        var forward=AccessTools.DeclaredMethod(Drive,"handleDrivingForwards");
        if (run!=null || Drive.Module.ModuleVersionId!=new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") ||
            typeof(Fix32).Module.ModuleVersionId!=new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19") ||
            forward?.GetMethodBody()?.GetILAsByteArray()?.Length!=827 ||
            typeof(Truck).GetProperty("Speed")?.GetMethod?.DeclaringType!=Drive)
            throw new NotSupportedException("Unsupported fleet controller.");

        var dependencies=new[] {
            forward, AccessTools.DeclaredMethod(Drive,"isTargetUnreachable", Type.EmptyTypes),
            AccessTools.DeclaredMethod(Drive,"isTargetUnreachable", new[]{typeof(Fix32)}),
            AccessTools.DeclaredMethod(Drive,"getRequiredSteeringAngleFor"),
            AccessTools.DeclaredMethod(Drive,"steerTowardsGoal"),
            AccessTools.DeclaredMethod(Drive,"steerTowards", new[]{typeof(Tile2f),typeof(bool)}),
            AccessTools.DeclaredMethod(Drive,"get_Speed"),
            AccessTools.DeclaredMethod(Drive,"get_DistanceToFullStop"),
            AccessTools.DeclaredMethod(typeof(SmoothDriver),"ComputeDistanceToFullStop"),
            AccessTools.DeclaredMethod(typeof(SmoothDriver),"EstMaxSpeedTo"),
            AccessTools.DeclaredMethod(typeof(SmoothDriver),"KeepSpeed",new[]{typeof(Fix32)}),
            AccessTools.DeclaredMethod(typeof(SmoothDriver),"KeepSpeed",new[]{typeof(Fix32),typeof(Fix32)})
        };
        if (dependencies.Any(method=>method==null))
            throw new NotSupportedException("Missing fleet controller dependency");
        var conflicts=dependencies.Concat(dependencies.SelectMany(Dependencies)).Distinct()
            .Where(m=>Harmony.GetPatchInfo(m)?.Owners.Count>0)
            .Select(m=>m.DeclaringType?.FullName+"."+m).ToArray();
        if (conflicts.Length!=0)
            throw new NotSupportedException("Modified fleet controller dependencies: "+string.Join(", ",conflicts));

        HarmonyMethod H(string name)=>new HarmonyMethod(typeof(FleetCore),name);
        try
        {
            h.Patch(forward,prefix:H(nameof(BeforeDrive)),postfix:H(nameof(AfterDrive)),transpiler:H(nameof(Observe)));
            h.Patch(update,postfix:H(nameof(Gather)));
            h.Patch(step,prefix:H(nameof(Begin)),finalizer:H(nameof(End)));
            run=new Run();
            enabled=true;
        }
        catch
        {
            Reset();
            foreach(var method in new[]{step,update,forward})
                foreach(var name in new[]{nameof(BeforeDrive),nameof(AfterDrive),nameof(Observe),nameof(Gather),nameof(Begin),nameof(End)})
                    h.Unpatch(method,AccessTools.DeclaredMethod(typeof(FleetCore),name));
            throw;
        }
    }
}
