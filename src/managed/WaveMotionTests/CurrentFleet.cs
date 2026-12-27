// Experimental, test-process only. No game libraries or object references in
// the handoff itself. Geometry uses the pinned Mafi fixed-point primitives.
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using CoISimProfiler;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Numerics;

internal sealed class CurrentFleet : IDisposable
{
    internal struct Tune
    {
        internal Fix32 Axles,Rear,HalfSize,Max,Accel,Brake,Safety,Steer,SteerStep,Turning;
        internal RelTile1f Top,TurnCap;
        internal AngleDegrees1f Angle;
        internal Percent TurnFraction;
        internal int Clearance;
    }
    internal struct Packet
    {
        internal Tile2f Start,Goal;
        internal Tile2i RawNext;
        internal int Remaining;
        internal AngleDegrees1f Heading;
        internal Fix32 Speed,Wheel;
        internal RelTile1f Limit;
        internal bool Terminal;
    }
    internal struct Pose
    {
        internal Tile2f At;
        internal AngleDegrees1f Angle;
        internal Fix32 Speed;
        internal bool Arc;
    }
    internal struct ActionPair
    {
        internal Tile2f Goal;
        internal RelTile1f Limit;
        internal Tile2i Probe;
        internal Fix32 Wheel;
        internal Pose Open,Blocked;
        internal bool Ready,Terminal,Pop;
    }
    private static readonly Fix64 StopAt=(Fix64)AccessTools.Field(typeof(DrivingEntity),"DRIVING_STOP_THRESHOLD_SQR").GetValue(null)!;
    private static readonly AngleDegrees1f Behind=(AngleDegrees1f)AccessTools.Field(typeof(DrivingEntity),"s_goalBehindAngle").GetValue(null)!;
    private static readonly Fix32 Close=0.05.Tiles().Value;
    private static readonly Percent Tight=120.Percent();
    internal readonly Tune[] Fleet;
    internal readonly Packet[] Inputs;
    internal readonly ActionPair[] Outputs;
    private readonly Worker[] workers;
    // One monotone publication cursor per worker. Avoid both false sharing
    // and waiting for unrelated late trucks at the head of the world tick.
    private readonly int[] published;
    private const int Block=8,Padding=32;
    internal readonly bool Overlap;
    private int rows;
    internal CurrentFleet(int count,int lanes,bool overlap=false)
    {
        if(count<1 || lanes<1 || lanes>32)throw new ArgumentOutOfRangeException();
        Fleet=new Tune[count]; Inputs=new Packet[count]; Outputs=new ActionPair[count];
        workers=new Worker[lanes-1];
        published=new int[workers.Length*Padding];
        Overlap=overlap && lanes>1;
        for(int k=0;k<workers.Length;++k)workers[k]=new Worker(this,k+1);
    }
    private sealed class Worker:IDisposable
    {
        private readonly CurrentFleet engine;
        private readonly int id;
        private readonly Thread thread;
        private readonly ManualResetEventSlim begin=new(false),done=new(false);
        private volatile bool close;
        internal Exception? Error;
        internal Worker(CurrentFleet engine,int i)
        {
            this.engine=engine;id=i;
            thread=new Thread(Run){IsBackground=true,Name="CSL lane "+id};
            thread.Start();
        }
        private void Run()
        {
            while(true)
            {
                begin.Wait();begin.Reset();
                if(close)return;
                try {engine.Range(id);}
                catch(Exception ex){Error=ex;}
                finally{done.Set();}
            }
        }
        internal void Launch(){done.Reset();begin.Set();}
        internal void Wait()=>done.Wait();
        public void Dispose(){close=true;begin.Set();thread.Join();done.Dispose();begin.Dispose();}
    }
    public void Dispose(){foreach(var w in workers)w.Dispose();}
    internal void Begin(int count)
    {
        rows=count;
        if(Overlap)for(int k=0;k<workers.Length;k++)Volatile.Write(ref published[k*Padding],0);
        foreach(var w in workers)w.Launch();
        if(!Overlap)
        {
            try{Range(0);}
            finally{Join();}
        }
    }
    internal void Join()
    {
        foreach(var w in workers)w.Wait();
        foreach(var w in workers)if(w.Error!=null)throw new InvalidOperationException("fleet worker",w.Error);
    }
    internal bool IsDone(int slot)
    {
        if(!Overlap)return true;
        int lane=(slot/Block)%workers.Length;
        return Volatile.Read(ref published[lane*Padding])>slot;
    }
    private void Range(int lane)
    {
        if(Overlap)
        {
            int index=lane-1,stride=workers.Length*Block;
            for(int start=index*Block;start<rows;start+=stride)
            {
                int end=Math.Min(rows,start+Block);
                SolveRows(start,end);
                // No output may be touched by the sim thread prior to
                // release. A missed slot executes the ordinary game IL.
                Volatile.Write(ref published[index*Padding],end);
            }
            return;
        }
        int size=workers.Length+1,begin=lane*rows/size,last=(lane+1)*rows/size;
        SolveRows(begin,last);
    }
    private void SolveRows(int begin,int last)
    {
        for(int i=begin;i<last;++i)
        {
            ref var output=ref Outputs[i];
            output.Ready=false;
            Solve(in Inputs[i],in Fleet[i],ref output);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Bound(int value,int b)=>value>=-b && value<=b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Fix32 Adjust(Fix32 start,Fix32 request,Fix32 limit,Fix32 up,Fix32 down)
    {
        var target=request.Clamp(-limit,limit);
        var step=(target<0 ? start-target : target-start).Clamp(-down,up);
        return target<0 ? start-step : start+step;
    }
    private static bool Steering(in Tune t,RelTile2f local,out AngleDegrees1f command)
    {
        command=local.Angle;
        if(command.Abs>=t.Angle)return true;
        if(local.Y.Abs()<Close){command=command.ScaledBy(Tight);return true;}
        int x=local.X.RawValue+t.Rear.RawValue,y=local.Y.RawValue;
        if(Math.Abs(x)<Close.RawValue || local.Y.IsNearZero())return false;
        long mx=(x+Math.Sign(x))/2,my=(y+Math.Sign(y))/2;
        long z=((mx*x+my*y)<<10)/y;
        if(Math.Abs(z)>1L<<36)return false;
        int axleY=(int)((z+Math.Sign(z)*512)/1024);
        if(axleY==0 || Math.Abs((long)x*x+(long)y*y-2L*axleY*y)>=(1<<20))return false;
        var radians=(t.Axles/Fix32.FromRaw(axleY)).Atan();
        if(radians.IsZero)command=AngleDegrees1f.Zero;
        else
        {
            if(radians.Sign()!=Math.Sign(axleY))return false;
            command=AngleDegrees1f.FromRadians(radians*(1+(t.Rear/Fix32.FromRaw(x)).Min(1)));
        }
        return true;
    }

    private static bool Advance(in Packet p,Fix32 wheel,Fix32 speed,RelTile2f center,Fix32 radius,out Pose dst)
    {
        var steer=AngleDegrees1f.FromDegrees(wheel);
        dst=new Pose{Speed=speed};
        if(steer.Abs<2.Degrees())
        {
            dst.Angle=(p.Heading+steer).Normalized;
            dst.At=p.Start+new RelTile2f(dst.Angle.DirectionVector*speed);
        }
        else
        {
            if(speed<=0 || radius<=0)return false;
            var arc=steer.Sign*MafiMath.ArcAngle(speed,radius);
            if(arc.Abs>=30.Degrees())return false;
            var zero=RelTile2f.Zero;
            var delta=WaveMotion.Pivot(ref zero,arc,center);
            if(delta.IsZero)delta=new RelTile2f(p.Heading.DirectionVector*speed);
            dst.At=p.Start+delta;
            dst.Angle=arc;
            dst.Arc=true;
        }
        return true;
    }

    // A row describes the current step. A path change made by an earlier
    // world callback invalidates the entire pair at commit. No future step
    // reads or advances this record until the simulation thread has joined.
    private static void Solve(in Packet p,in Tune t,ref ActionPair dst)
    {
        // KeepSpeed can brake over several ticks after a dynamic speed-factor
        // reduction. SetSpeed clamps immediately, so let the game decelerate
        // natively while the current speed exceeds the new driver limit.
        if(p.Speed<=0 || p.Speed>t.Max || p.Speed.RawValue>16384 || p.Speed.RawValue/t.Brake.RawValue>256 ||
           !Bound(p.Wheel.RawValue,t.Steer.RawValue) || !Bound(p.Start.X.RawValue,1<<26) ||
           !Bound(p.Start.Y.RawValue,1<<26))return;
        var stop=SmoothDriver.ComputeDistanceToFullStop(p.Speed,t.Brake);
        dst.Pop=(stop+t.HalfSize).Squared()>=p.Start.DistanceSqrTo(p.Goal);
        if(dst.Pop)
        {
            if(p.Remaining<=0 || !Bound(p.RawNext.X,65536) || !Bound(p.RawNext.Y,65536))return;
            dst.Goal=p.RawNext.CornerTile2f.AddXy(t.Clearance.Over(2));
            dst.Limit=default;
            dst.Terminal=p.Remaining==1;
        }
        else{dst.Goal=p.Goal;dst.Limit=p.Limit;dst.Terminal=p.Terminal;}
        var delta=dst.Goal-p.Start;
        if(!Bound(delta.X.RawValue,65536) || !Bound(delta.Y.RawValue,65536) ||
            delta.IsZero || delta.LengthSqr<StopAt)return;
        var heading=p.Heading.DirectionVector;
        if(heading.AngleTo(delta.Vector2f).Abs>Behind)return;
        var left=new RelTile2f(-t.Rear,t.Turning);
        var right=left.SetY(-t.Turning);
        if((delta-WaveMotion.Spin(ref left,p.Heading)).LengthSqr<=left.LengthSqr ||
           (delta-WaveMotion.Spin(ref right,p.Heading)).LengthSqr<=right.LengthSqr)return;
        if(!Steering(in t,WaveMotion.Spin(ref delta,-p.Heading),out var request))return;
        dst.Wheel=Adjust(p.Wheel,request.Degrees,t.Steer,t.SteerStep,t.SteerStep);
        dst.Probe=(p.Start+new RelTile2f(heading*stop)).Tile2i;
        var fraction=Percent.FromRatio(dst.Wheel.Abs(),t.Steer,false);
        var cap=t.Top.Lerp(t.TurnCap,fraction).Min(t.Top);
        if(dst.Limit.IsPositive)cap=cap.Min(dst.Limit);
        var distance=delta.Length;
        if(!dst.Terminal)distance=distance.Times2Fast;
        Fix32 braking=distance;
        if(distance>=t.Brake)
        {
            var b=t.Brake/t.Safety;
            braking=(b+b.MultAsFix64(8*distance+b).SqrtToFix32())/2;
        }
        var open=Adjust(p.Speed,cap.Value.Min(braking),t.Max,t.Accel,t.Brake);
        var blocked=Adjust(p.Speed,cap.Min(t.Top/4).Value.Min(braking),t.Max,t.Accel,t.Brake);
        var center=RelTile2f.Zero;
        var radius=Fix32.Zero;
        if(dst.Wheel.Abs()>=2)
        {
            int curve=(t.Axles/AngleDegrees1f.FromDegrees(dst.Wheel).Tan()).ToIntRounded();
            center=new RelTile2f(-t.Rear,curve);
            center=WaveMotion.Spin(ref center,p.Heading);
            radius=center.Length;
        }
        if(!Advance(in p,dst.Wheel,open,center,radius,out dst.Open))return;
        if(open==blocked)dst.Blocked=dst.Open;
        else if(!Advance(in p,dst.Wheel,blocked,center,radius,out dst.Blocked))return;
        dst.Ready=true;
    }
}
