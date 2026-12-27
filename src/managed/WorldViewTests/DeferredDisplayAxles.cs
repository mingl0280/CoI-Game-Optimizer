using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections.ImmutableCollections;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Roads;
using Mafi.Core.Trains;

namespace CoISimProfiler;

internal static partial class DeferredDisplay
{
    private static readonly AccessTools.FieldRef<DrivingEntity,ImmutableArray<RoadPathSegment>> segments=
        AccessTools.FieldRefAccess<DrivingEntity,ImmutableArray<RoadPathSegment>>("m_roadSegments");
    private static readonly AccessTools.FieldRef<DrivingEntity,int> current=
        AccessTools.FieldRefAccess<DrivingEntity,int>("m_currentRoadSegmentIndex");
    private static bool axles;
    private static int paired,misses;

    // Raw road coordinates are in 1/1024 tiles. Restrict both local query
    // points and each local sample to +/-512 tiles. Their pairwise delta
    // times 1024 fits Int32, and dot*2048 + len^2 fits Int64.
    private const int Bound=524288;
    private const long Cutoff=16L*1024*1024;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Small(int n)=>unchecked((uint)(n+Bound))<=2*Bound;

    private struct Axle
    {
        internal int X,Y,Z;
        internal long Best;
        internal Axle(Tile2f p)
        {
            X=p.X.RawValue; Y=p.Y.RawValue;
            Z=0; Best=Cutoff;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Consider(int x,int y,int z,int dx,int dy,int dz,long length)
        {
            int px=X-x,py=Y-y;
            // Clip the quantized interpolation against the fixed threshold.
            if((px>=4096 && px-dx>=4096) || (px<=-4096 && px-dx<=-4096) ||
               (py>=4096 && py-dy>=4096) || (py<=-4096 && py-dy<=-4096)) return;
            long dot=(long)px*dx+(long)py*dy;
            // Positive Fix64 quotient truncates at 20 fractional bits,
            // then ToFix32 rounds half up. This folds both operations
            // exactly into one division after clamping [0,1].
            int f=dot<=0?0:dot>=length?1024:(int)(((dot<<11)+length)/(length<<1));
            int ex=(dx*f>>10)-px,ey=(dy*f>>10)-py;
            long d=(long)ex*ex+(long)ey*ey;
            if(d>=Best) return;
            Best=d;
            Z=z+(dz*f>>10);
        }
    }

    internal static bool ProjectPair(DrivingEntity vehicle,Tile2f front,Fix32 a,Tile2f rear,Fix32 b,
        out HeightTilesF first,out HeightTilesF second)
    {
        first=second=default;
        var route=segments(vehicle);
        int count=route.Length;
        if(count==0 || !Small(a.RawValue) || !Small(b.RawValue)) return false;
        int index=current(vehicle);
        if(index<0) index=count-1;
        if(index>=count) return false;
        int ra=Math.Max(1,a.ToIntCeiled())+1,rb=Math.Max(1,b.ToIntCeiled())+1;
        var left=new Axle(front);
        var right=new Axle(rear);
        int r=Math.Max(ra,rb);
        int last=Math.Min(count-1,index+r);
        for(int i=Math.Max(0,index-r);i<=last;i++)
        {
            var segment=route[i];
            var entity=segment.Entity;
            Type t=entity.GetType();
            if(t!=typeof(RoadEntity) && t!=typeof(RoadEntranceEntity) && t!=typeof(LevelCrossing)) return false;
            if(entity.IsDestroyed) continue;
            var lane=entity.GetTransformedRoadLane(segment.LaneIndex);
            var points=lane.LaneCenterSamples;
            if(points.Length>lane.LaneDirectionSamples.Length) return false;
            if(points.Length<2) continue;
            var offset=entity.CenterTile.CornerTile3f;
            int ox=offset.X.RawValue,oy=offset.Y.RawValue,oz=offset.Z.RawValue;
            if(Math.Abs((long)ox)>1<<28 || Math.Abs((long)oy)>1<<28 || Math.Abs((long)oz)>1<<28 ||
               !Small(left.X-ox) || !Small(left.Y-oy) || !Small(right.X-ox) || !Small(right.Y-oy)) return false;
            int j=Math.Abs(i-index);
            bool lf=j<=ra,rt=j<=rb;
            var sample=points[0];
            int x=sample.X.RawValue,y=sample.Y.RawValue,z=sample.Z.RawValue;
            if(!Small(x) || !Small(y) || !Small(z)) return false;
            for(int k=1;k<points.Length;k++)
            {
                sample=points[k];
                int nx=sample.X.RawValue,ny=sample.Y.RawValue,nz=sample.Z.RawValue;
                if(!Small(nx) || !Small(ny) || !Small(nz)) return false;
                int dx=nx-x,dy=ny-y,dz=nz-z;
                long length=(long)dx*dx+(long)dy*dy;
                if(lf) left.Consider(ox+x,oy+y,oz+z,dx,dy,dz,length);
                if(rt) right.Consider(ox+x,oy+y,oz+z,dx,dy,dz,length);
                x=nx; y=ny; z=nz;
            }
        }
        // With either unresolved point the game must still execute its
        // lazy Position3f path. Both original queries then run unchanged.
        if(left.Best==Cutoff || right.Best==Cutoff) return false;
        first=new HeightTilesF(Fix32.FromRaw(left.Z));
        second=new HeightTilesF(Fix32.FromRaw(right.Z));
        return true;
    }

    internal static bool TryAxles(DrivingEntity vehicle,Tile2f front,Fix32 a,Tile2f rear,Fix32 b,
        out HeightTilesF first,out HeightTilesF second)
    {
        if(!queryAxles) { first=second=default; return false; }
        if(ProjectPair(vehicle,front,a,rear,b,out first,out second)) { ++paired; return true; }
        ++misses;
        return false;
    }
    private static IEnumerable<CodeInstruction> DualQuery(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=138 || (c[7].operand as FieldInfo)?.Name!="m_groundEntity" ||
            (c[73].operand as MethodInfo)?.Name!="sampleAxleHeight" ||
            (c[79].operand as MethodInfo)?.Name!="sampleAxleHeight" ||
            (c[74].operand as LocalBuilder)?.LocalIndex!=9 || (c[80].operand as LocalBuilder)?.LocalIndex!=10)
            throw new NotSupportedException("Unexpected vehicle pose");
        var result=generator.DefineLabel();
        c[81].labels.Add(result);
        c.InsertRange(69,new[]{
            new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[69]),c[7].Clone(),
            c[70].Clone(),c[71].Clone(),c[76].Clone(),c[77].Clone(),
            new CodeInstruction(OpCodes.Ldloca_S,c[74].operand),new CodeInstruction(OpCodes.Ldloca_S,c[80].operand),
            CodeInstruction.Call(typeof(DeferredDisplay),nameof(TryAxles)),
            new CodeInstruction(OpCodes.Brtrue,result)
        });
        return c;
    }
    private static void InstallAxles(Harmony h)
    {
        var type=U.Assembly.GetType("Mafi.Unity.Entities.Dynamic.DynamicGroundEntityMb",true)!;
        var pose=AccessTools.DeclaredMethod(type,"computeSimPose");
        foreach(var m in new[]{pose,AccessTools.DeclaredMethod(type,"sampleAxleHeight"),
            AccessTools.DeclaredMethod(typeof(RoadEntityBase),"GetTransformedRoadLane"),
            AccessTools.DeclaredMethod(typeof(LevelCrossing),"GetTransformedRoadLane")})
            if(m==null || Harmony.GetPatchInfo(m)?.Owners.Count>0) throw new NotSupportedException("Modified axle visual");
        h.Patch(pose,transpiler:new HarmonyMethod(typeof(DeferredDisplay),nameof(DualQuery)));
    }
}
