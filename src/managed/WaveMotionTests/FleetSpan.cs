using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Roads;
using Samples=Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.RelTile3f>;

namespace CoISimProfiler;

// Static lane geometry recurs across many vehicles. Compile immutable
// center samples into relative segments and reject entire lanes with a
// conservative integer bound. Keep the original road iteration, all live
// owner checks, tie order, direction samples and final interpolation.
internal static class FleetSpan
{
    private struct Edge
    {
        internal int X,Y,Dx,Dy;
        internal long Length;
    }
    private sealed class Lane
    {
        internal readonly RelTile3f[] Source;
        internal readonly Edge[] Edges;
        internal int Left,Right,Bottom,Top;
        internal bool Valid,Uniform;
        internal Lane(RelTile3f[] rows)
        {
            Source=rows;
            Edges=new Edge[rows.Length-1];
            Right=Top=int.MinValue;Left=Bottom=int.MaxValue;
            int lastX=0,lastY=0;
            for(int i=0;i<rows.Length;++i)
            {
                var p=rows[i];
                int x=p.X.RawValue,y=p.Y.RawValue;
                if(!Small(x) || !Small(y) || !Small(p.Z.RawValue))return;
                Left=Math.Min(x,Left);Right=Math.Max(x,Right);
                Bottom=Math.Min(y,Bottom);Top=Math.Max(y,Top);
                if(i>0)
                {
                    int dx=x-lastX,dy=y-lastY;
                    if(i==1)Uniform=(dx==0)!=(dy==0);
                    else Uniform&=dx==Edges[0].Dx && dy==Edges[0].Dy;
                    Edges[i-1]=new Edge{X=lastX,Y=lastY,Dx=dx,Dy=dy,Length=Square(dx,dy)};
                }
                lastX=x;lastY=y;
            }
            Valid=true;
        }
    }
    [ThreadStatic] private static Lane?[]? cache;
    private static int mode,total,built,skipped,lines,segments,inspected,old,checks,errors;
    private static readonly Type Self=typeof(FleetSpan);
    internal static string Report()=>$"span_mode={mode} span_total={total} span_build={built} span_skip={skipped} span_lines={lines} "+
        $"span_segments={segments} span_seen={inspected} span_ref={old} span_checks={checks} span_mismatch={errors}";
    internal static void Reset()
    {
        mode=total=built=skipped=lines=segments=inspected=old=checks=errors=0;
        cache=null;
    }
    internal static void Install(Harmony h,int flags=2)
    {
        Reset();
        var d=typeof(DrivingEntity);
        var m=AccessTools.DeclaredMethod(d,"FindClosestPointOnRoad",new[]{typeof(Tile2f),typeof(RelTile1f)});
        var info=Harmony.GetPatchInfo(m);
        if(flags<1 || flags>2 || info==null || info.Prefixes.Count!=0 || info.Postfixes.Count!=0 || info.Finalizers.Count!=0 ||
           info.Transpilers.Count!=1 || info.Transpilers[0].PatchMethod.DeclaringType!=typeof(FleetRoads) ||
           info.Transpilers[0].PatchMethod.Name!="Project" || m.GetMethodBody()?.GetILAsByteArray()?.Length!=670)
            throw new NotSupportedException("Span requires b640 FleetRoads.Project");
        mode=flags;
        h.Patch(m,transpiler:new HarmonyMethod(Self,nameof(Replace)){priority=Priority.Last});
    }
    private static IEnumerable<CodeInstruction> Replace(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        var op=c.SingleOrDefault(i=>i.Calls(AccessTools.DeclaredMethod(typeof(FleetRoads),"Closest")));
        if(op==null)return c;
        if(op.labels.Count!=0)throw new NotSupportedException("Road sample call site");
        c.InsertRange(c.IndexOf(op),new[]{CodeInstruction.LoadLocal(12,true),
            new CodeInstruction(OpCodes.Ldflda,AccessTools.DeclaredField(typeof(RoadLaneTrajectory),"LaneCenterSamples")),
            new CodeInstruction(OpCodes.Ldfld,AccessTools.DeclaredField(typeof(Samples),"m_items"))});
        op.operand=AccessTools.DeclaredMethod(Self,nameof(Sample));
        return c;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Small(int v)=>unchecked((uint)(v+65536))<=131072;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Square(int x,int y)=>(long)x*x+(long)y*y;
    private static Lane Get(RelTile3f[] src)
    {
        var slots=cache??=new Lane?[256];
        int h=RuntimeHelpers.GetHashCode(src);
        int i=(h^(h>>9)^(h>>17))&255;
        var p=slots[i];
        if(p!=null && ReferenceEquals(p.Source,src))return p;
        int j=i^1;
        var other=slots[j];
        if(other==null || !ReferenceEquals(other.Source,src)){++built;other=new Lane(src);}
        slots[j]=p;
        return slots[i]=other;
    }
    private static bool Sample(Tile2f point,ref RoadLaneTrajectory lane,Tile3f offset,
        ref bool found,ref Fix64 best,ref Tile3f result,ref RelTile3f tangent,RelTile3f[] src)
    {
        int x=point.X.RawValue-offset.X.RawValue,y=point.Y.RawValue-offset.Y.RawValue;
        if(src==null || src.Length<=1 || src.Length>512 || lane.LaneDirectionSamples.Length<src.Length ||
           errors!=0 || Math.Abs((long)offset.X.RawValue)>=(1<<29) || Math.Abs((long)offset.Y.RawValue)>=(1<<29) ||
           Math.Abs((long)offset.Z.RawValue)>=(1<<29) || Math.Abs((long)x)>524288 || Math.Abs((long)y)>524288)
            return Original(point,ref lane,offset,ref found,ref best,ref result,ref tangent);
        var plan=Get(src);
        if(!plan.Valid)return Original(point,ref lane,offset,ref found,ref best,ref result,ref tangent);
        ++total;
        if(mode==2 && (total&127)!=0)
        {
            Query(x,y,plan,ref lane,offset,ref found,ref best,ref result,ref tangent);
            return true;
        }
        ++checks;
        var f=found;var d=best;var point2=result;var heading=tangent;
        Query(x,y,plan,ref lane,offset,ref f,ref d,ref point2,ref heading);
        bool ok=FleetRoads.Closest(point,ref lane,offset,ref found,ref best,ref result,ref tangent);
        if(!ok || f!=found || best!=d || result.X!=point2.X || result.Y!=point2.Y || result.Z!=point2.Z ||
           tangent.X!=heading.X || tangent.Y!=heading.Y || tangent.Z!=heading.Z)++errors;
        return ok;
    }
    private static bool Original(Tile2f point,ref RoadLaneTrajectory lane,Tile3f offset,
        ref bool found,ref Fix64 best,ref Tile3f result,ref RelTile3f tangent)
    {
        ++old;
        return FleetRoads.Closest(point,ref lane,offset,ref found,ref best,ref result,ref tangent);
    }
    private static void Query(int x,int y,Lane p,ref RoadLaneTrajectory lane,Tile3f origin,
        ref bool found,ref Fix64 best,ref Tile3f result,ref RelTile3f tangent)
    {
        var edges=p.Edges;
        int a=0,b=edges.Length;
        segments+=b;
        long min=found?best.RawValue:long.MaxValue;
        if(found)
        {
            int dx=x<p.Left?p.Left-x:x>p.Right?x-p.Right:0;
            int dy=y<p.Bottom?p.Bottom-y:y>p.Top?y-p.Top:0;
            if(Square(dx,dy)>=min){++skipped;return;}
        }
        if(p.Uniform && b>3)
        {
            // On a uniform axis-aligned polyline the containing segment
            // or a neighbour wins. Keep both neighbours for ties induced
            // by integer interpolation, including decreasing coordinates.
            ref var e=ref edges[0];
            int j=e.Dx!=0?(x-e.X)/e.Dx:(y-e.Y)/e.Dy;
            j=Math.Max(0,Math.Min(b-1,j));
            a=Math.Max(0,j-1);b=Math.Min(b,j+2);++lines;
        }
        inspected+=b-a;
        int winner=-1,fraction=0;
        for(int k=a;k<b;++k)
        {
            ref var edge=ref edges[k];
            int qx=x-edge.X,qy=y-edge.Y;
            int ex=edge.Dx,ey=edge.Dy;
            long len=edge.Length,dot=(long)ex*qx+(long)ey*qy;
            int u=dot<=0?0:dot>=len?1024:(int)(((dot<<11)+len)/(len<<1));
            long sq=Square((ex*u>>10)-qx,(ey*u>>10)-qy);
            if(sq<min){winner=k;fraction=u;min=sq;}
        }
        if(winner<0)return;
        var src=p.Source;var directions=lane.LaneDirectionSamples;
        var f=Fix32.FromRaw(fraction);
        result=(origin+src[winner]).Lerp(origin+src[winner+1],f);
        tangent=directions[winner].Lerp(directions[winner+1],f);
        best=Fix64.FromRaw(min);found=true;
    }
}
