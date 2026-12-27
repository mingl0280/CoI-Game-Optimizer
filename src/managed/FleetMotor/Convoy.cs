using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using CoISimProfiler;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Roads;
using Path=Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.Core.Roads.RoadPathSegment>;
using Samples=Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.RelTile3f>;
using Position=System.ValueTuple<Mafi.Tile3f,Mafi.RelTile3f>;

internal sealed partial class FleetBridge
{
    // Each generation is double buffered. Workers can read only the previous
    // generation's coordinates and immutable geometry. The single owner reads
    // geometry again at the actual road step, after steering and traffic.
    private sealed partial class Convoy
    {
        internal readonly int Lanes,Installed;
        private sealed class Reference : IEqualityComparer<DrivingEntity>
        {
            public bool Equals(DrivingEntity a,DrivingEntity b)=>ReferenceEquals(a,b);
            public int GetHashCode(DrivingEntity entity)=>RuntimeHelpers.GetHashCode(entity);
        }
        internal readonly Dictionary<DrivingEntity,int> Index=new Dictionary<DrivingEntity,int>(new Reference());
        internal readonly RoadFrame[] Frames;
        internal int Generation,Size,Mode,Calls,Direct,Clipped,Stale,Late,Far,Original,Checked,Diff;
        internal long Full,Tested;
        internal static readonly Fix64 Max=(Fix64)RouteField(RouteD,"MAX_DISTANCE_TO_ROAD_NODE_SQUARED").GetValue(null)!;
        internal static readonly AccessTools.FieldRef<DrivingEntity,Path> Route=Field<DrivingEntity,Path>("m_roadSegments");
        internal static readonly AccessTools.FieldRef<DrivingEntity,int> At=Field<DrivingEntity,int>("m_currentRoadSegmentIndex");
        internal static readonly AccessTools.StructFieldRef<Samples,RelTile3f[]> Words=
            AccessTools.StructFieldRefAccess<Samples,RelTile3f[]>("m_items");
        internal Convoy(int size,int lanes,int mode)
        {
            Frames=new RoadFrame[size];Lanes=lanes;Installed=Mode=mode;
            if(lanes<1||Words==null||Route==null||At==null||Max.RawValue<=0)throw new NotSupportedException("Road frame fields");
        }
        internal void Begin()
        {
            if(Generation==int.MaxValue)
            {
                Size=Mode=0;
                return;
            }
            ++Generation;
            // Future entries are allocated only by the owner. This bound is
            // constant until that generation's final CurrentFleet.Join.
            Size=Mode==0||Diff!=0?0:Index.Count;
        }
        internal void Run(int lane)
        {
            int id=Generation;
            for(int i=lane-1;i<Size;i+=Lanes)
            {
                var row=Frames[i];
                var prior=row.Buffers[(id-1)&1];
                if(prior.Generation!=id-1||prior.Count==0)continue;
                prior.Driver?.Run();
                if(row.Compile(prior))Volatile.Write(ref row.Published,id);
            }
        }
        private Position Stock(DrivingEntity v,Tile2f q)
        {
            ++Original;
            return v.FindClosestPointOnRoad(q);
        }
        private static bool Equal(Position a,Position b)=>a.Item1.X==b.Item1.X&&a.Item1.Y==b.Item1.Y&&
            a.Item1.Z==b.Item1.Z&&a.Item2.X==b.Item2.X&&a.Item2.Y==b.Item2.Y&&a.Item2.Z==b.Item2.Z;
        internal Position Project(DrivingEntity v,Tile2f p)
        {
            if(Mode==0||Diff!=0||Generation==0)return Stock(v,p);
            ++Calls;
            if(!Index.TryGetValue(v,out int index))
            {
                if(Index.Count>=Frames.Length)return Stock(v,p);
                index=Index.Count;
                Index.Add(v,index);Frames[index]=new RoadFrame();
            }
            var row=Frames[index];
            int id=Generation;
            var now=row.Buffers[id&1];
            if(Mode>=3)CheckMove(this,v,p);
            if(!now.Read(v,p,id))return Stock(v,p);
            if(Mode>=3)(now.Driver??=new Cabin()).Read(v,p);
            if(Volatile.Read(ref row.Published)!=id){++Late;return Stock(v,p);}
            var last=row.Buffers[(id-1)&1];
            if(!last.Equivalent(now)){++Stale;return Stock(v,p);}
            int px=p.X.RawValue,py=p.Y.RawValue;
            int winner;
            if(px==row.X && py==row.Y)
            {
                ++Direct;
                winner=row.Winner;
            }
            else
            {
                if(Math.Abs((long)px-row.X)>Radius||Math.Abs((long)py-row.Y)>Radius)
                {++Far;return Stock(v,p);}
                ++Clipped;Tested+=row.Total;
                winner=row.Search(now,px,py);
            }
            Full+=row.Previous;
            if(winner<0)return Stock(v,p);
            int lane=winner>>20,point=(winner>>11)&511,frac=winner&2047;
            ref var line=ref now.Path[lane];
            var f=Fix32.FromRaw(frac);
            var tangent=line.Tangent;
            var center=line.Center;
            var result=new Position((line.Origin+center[point]).Lerp(line.Origin+center[point+1],f),
                tangent[point].Lerp(tangent[point+1],f));
            if((Mode&1)!=0||(Calls&127)==0)
            {
                var original=v.FindClosestPointOnRoad(p);
                ++Checked;
                if(!Equal(original,result))++Diff;
                return original;
            }
            return result;
        }
    }
    private const int Radius=1024;
    private struct Curve
    {
        internal RelTile3f[] Center,Tangent;
        internal Tile3f Origin;
    }
    private sealed class Atlas
    {
        internal readonly Curve[] Path=new Curve[5];
        internal int Count,Generation,X,Y;
        internal Cabin? Driver;
        internal bool Read(DrivingEntity v,Tile2f p,int step)
        {
            Count=0;Generation=0;
            var route=Convoy.Route(v);
            if(route.IsNotValidOrEmpty)return false;
            int index=Convoy.At(v);
            if(index<0)index=route.Length-1;
            if(index>=route.Length)return false;
            int end=Math.Min(route.Length-1,index+2);
            for(int i=Math.Max(index-2,0);i<=end;i++)
            {
                var link=route[i];
                var e=link.Entity;
                if(e==null||e.GetType()!=typeof(RoadEntity))return false;
                if(e.IsDestroyed)continue;
                var shape=e.GetTransformedRoadLane(link.LaneIndex);
                var origin=e.CenterTile.CornerTile3f;
                var a=shape.LaneCenterSamples;var d=shape.LaneDirectionSamples;
                var centers=Convoy.Words(ref a);var directions=Convoy.Words(ref d);
                if(centers==null||directions==null||directions.Length<centers.Length||centers.Length>512)return false;
                if(centers.Length<2)continue;
                if(Math.Abs((long)origin.X.RawValue)>=(1<<29)||Math.Abs((long)origin.Y.RawValue)>=(1<<29)||
                    Math.Abs((long)origin.Z.RawValue)>=(1<<29)||Math.Abs((long)p.X.RawValue-origin.X.RawValue)>524288||
                    Math.Abs((long)p.Y.RawValue-origin.Y.RawValue)>524288)return false;
                Path[Count++]=new Curve{Center=centers,Tangent=directions,Origin=origin};
            }
            if(Count==0)return false;
            var old=v.Position2f;
            X=unchecked(p.X.RawValue*2-old.X.RawValue);
            Y=unchecked(p.Y.RawValue*2-old.Y.RawValue);
            if(Math.Abs((long)X)>=(1<<30)||Math.Abs((long)Y)>=(1<<30))return false;
            Generation=step;
            return true;
        }
        internal bool Equivalent(Atlas actual)
        {
            if(Count!=actual.Count)return false;
            for(int i=0;i<Count;i++)
            {
                ref var a=ref Path[i];
                ref var b=ref actual.Path[i];
                // Directions are always read from the live shape after the
                // winning center is known. Only center geometry is shared.
                if(!ReferenceEquals(a.Center,b.Center)||a.Origin.X!=b.Origin.X||a.Origin.Y!=b.Origin.Y)return false;
            }
            return true;
        }
    }
    private sealed class RoadFrame
    {
        internal readonly Atlas[] Buffers={new Atlas(),new Atlas()};
        private readonly int[] choices=new int[64];
        internal int Published,X,Y,Winner,Total,Previous;
        private static bool Valid(RelTile3f t)=>Math.Abs((long)t.X.RawValue)<=65536&&
            Math.Abs((long)t.Y.RawValue)<=65536&&Math.Abs((long)t.Z.RawValue)<=65536;
        private static long Norm(long x,long y)=>x*x+y*y;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Projection(int x,int y,RelTile3f a,RelTile3f b,ref long best)
        {
            int dx=b.X.RawValue-a.X.RawValue,dy=b.Y.RawValue-a.Y.RawValue;
            if(dx==0&&dy==0)return -2;
            int px=x-a.X.RawValue,py=y-a.Y.RawValue;
            long len=Norm(dx,dy),dot=(long)px*dx+(long)py*dy;
            int f=dot<=0?0:dot>=len?1024:(int)(((dot<<11)+len)/(len<<1));
            long sq=Norm((dx*f>>10)-px,(dy*f>>10)-py);
            if(sq>=best)return -1;
            best=sq;return f;
        }
        // A fixed-point projection stays inside its endpoints' closed
        // coordinate box. Over the complete query square the farthest
        // corner of one edge is an upper bound on the nearest distance.
        // Reject an edge only if its closest possible corner is strictly
        // farther. Keeping original order preserves all endpoint ties.
        internal bool Compile(Atlas previous)
        {
            X=previous.X;Y=previous.Y;
            if(previous.Driver is Cabin p && p.GotPose){X=p.Pose.At.X.RawValue;Y=p.Pose.At.Y.RawValue;}
            int winner=-1;
            long best=Convoy.Max.RawValue,upper=long.MaxValue;
            Previous=0;
            for(int k=0;k<previous.Count;k++)
            {
                ref var a=ref previous.Path[k];
                int x=X-a.Origin.X.RawValue,y=Y-a.Origin.Y.RawValue;
                if(Math.Abs((long)x)>525312||Math.Abs((long)y)>525312)return false;
                var src=a.Center;
                if(!Valid(src[0]))return false;
                Previous+=src.Length-1;
                for(int i=1;i<src.Length;i++)
                {
                    var start=src[i-1];var end=src[i];
                    if(!Valid(end))return false;
                    int f=Projection(x,y,start,end,ref best);
                    if(f==-2)return false;
                    if(f>=0)winner=(k<<20)|((i-1)<<11)|f;
                    long ud=Norm(Radius+Math.Max(Math.Abs(x-start.X.RawValue),Math.Abs(x-end.X.RawValue)),
                        Radius+Math.Max(Math.Abs(y-start.Y.RawValue),Math.Abs(y-end.Y.RawValue)));
                    if(ud<upper)upper=ud;
                }
            }
            Winner=winner;Total=0;
            for(int k=0;k<previous.Count;k++)
            {
                ref var a=ref previous.Path[k];
                int x=X-a.Origin.X.RawValue,y=Y-a.Origin.Y.RawValue;
                var src=a.Center;
                for(int i=1;i<src.Length;i++)
                {
                    var v=src[i-1];var w=src[i];
                    int dx=Math.Max(Math.Min(v.X.RawValue,w.X.RawValue)-x,x-Math.Max(v.X.RawValue,w.X.RawValue));
                    int dy=Math.Max(Math.Min(v.Y.RawValue,w.Y.RawValue)-y,y-Math.Max(v.Y.RawValue,w.Y.RawValue));
                    if(Norm(Math.Max(0,dx-Radius),Math.Max(0,dy-Radius))>upper)continue;
                    if(Total>=choices.Length)return false;
                    choices[Total++]=(k<<20)|((i-1)<<11);
                }
            }
            return Total>0;
        }
        internal int Search(Atlas actual,int x,int y)
        {
            int winner=-1;
            long best=Convoy.Max.RawValue;
            for(int i=0;i<Total;i++)
            {
                int token=choices[i],j=token>>11&511;
                ref var a=ref actual.Path[token>>20];
                int f=Projection(x-a.Origin.X.RawValue,y-a.Origin.Y.RawValue,a.Center[j],a.Center[j+1],ref best);
                if(f>=0)winner=token|f;
            }
            return winner;
        }
    }
    private Convoy? convoy;
    internal static void SelectConvoy(int mode)
    {
        var t=timeline;
        var c=t?.convoy;
        if(c==null || t==null || Volatile.Read(ref t.runner)!=0 || mode<0 || mode>c.Installed ||
            (mode!=0 && (mode<=2)!=(c.Installed<=2)) || c.Generation==int.MaxValue)
            throw new InvalidOperationException("Select Convoy between world updates");
        c.Mode=mode;c.Calls=c.Direct=c.Clipped=c.Stale=c.Late=c.Far=c.Original=c.Checked=0;
        c.Full=c.Tested=0;c.Selected=c.Advanced=c.OnSteer=c.OnMove=0;
        c.Moving=c.WatchEntity=null;c.Move=c.Watch=null;
    }
    internal static string ConvoyReport()
    {
        var c=timeline?.convoy;
        return c==null?"cv_mode=0":$"cv_mode={c.Mode} cv_frames={c.Generation} cv_trucks={c.Index.Count} cv_n={c.Calls} "+
            $"cv_direct={c.Direct} cv_near={c.Clipped} cv_stale={c.Stale} cv_late={c.Late} cv_far={c.Far} "+
            $"cv_stock={c.Original} cv_front={c.Tested} cv_full={c.Full} cv_check={c.Checked} cv_diff={c.Diff} "+
            $"cv_steer={c.Selected} cv_shift={c.Advanced} cv_stcheck={c.OnSteer} cv_mvcheck={c.OnMove}";
    }
    private static void StartConvoy(FleetBridge __instance)=>__instance.convoy?.Begin();
    private static void ForecastRoads(CurrentFleet __instance,int lane)
    {
        var b=timeline;
        if(b!=null && ReferenceEquals(__instance,b.kernel))b.convoy!.Run(lane);
    }
    private static Position RoadPoint(DrivingEntity vehicle,Tile2f point)
    {
        var c=active?.convoy;
        return c!=null?c.Project(vehicle,point):vehicle.FindClosestPointOnRoad(point);
    }
    private static IEnumerable<CodeInstruction> RoadEntry(IEnumerable<CodeInstruction> instructions)
    {
        var src=instructions.ToList();
        var original=AccessTools.DeclaredMethod(RouteD,"FindClosestPointOnRoad",new[]{typeof(Tile2f)});
        var call=src.Single(x=>x.Calls(original));
        call.opcode=OpCodes.Call;call.operand=RouteMethod(RouteB,nameof(RoadPoint));return src;
    }
    internal static void InstallConvoy(Harmony h,int mode=2)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline before Convoy");
        var workers=(Array)RouteField(typeof(CurrentFleet),"workers").GetValue(b.kernel)!;
        var move=RouteMethod(RouteD,"performMoveStepOnRoad");
        if(mode<1||mode>4||b.runner!=0||b.convoy!=null||!b.kernel.Overlap||
            move.GetMethodBody()?.GetILAsByteArray()?.Length!=442||Harmony.GetPatchInfo(move)?.Owners.Count>0)
            throw new NotSupportedException("Unsupported road phase");
        foreach(var signature in new[]{new[]{typeof(Tile2f)},new[]{typeof(Tile2f),typeof(RelTile1f)}})
        {
            var m=AccessTools.DeclaredMethod(RouteD,"FindClosestPointOnRoad",signature);
            var p=Harmony.GetPatchInfo(m);
            if(p!=null&&(p.Prefixes.Count!=0||p.Postfixes.Count!=0||p.Finalizers.Count!=0||
                p.Transpilers.Any(a=>a.PatchMethod.DeclaringType!=typeof(FleetRoads)&&a.PatchMethod.DeclaringType!=typeof(FleetSpan))))
                throw new NotSupportedException("Changed road projection");
        }
        foreach(var name in new[]{"GetTransformedRoadLane","get_CenterTile","get_IsDestroyed","get_Transform"})
        {
            var m=AccessTools.Method(typeof(RoadEntity),name);
            if(m==null||Harmony.GetPatchInfo(m)?.Owners.Count>0)throw new NotSupportedException("Changed road shape "+name);
        }
        b.convoy=new Convoy(b.trucks.Length,workers.Length,mode);
        h.Patch(RouteMethod(RouteB,nameof(Gather)),prefix:new HarmonyMethod(RouteB,nameof(StartConvoy)));
        h.Patch(RouteMethod(typeof(CurrentFleet),"Range"),postfix:new HarmonyMethod(RouteB,nameof(ForecastRoads)){priority=Priority.First});
        h.Patch(move,transpiler:new HarmonyMethod(RouteB,nameof(RoadEntry)));
        if(mode>=3)InstallPilot(h,move);
    }
}
