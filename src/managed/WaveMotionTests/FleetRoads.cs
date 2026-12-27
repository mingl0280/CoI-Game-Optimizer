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

namespace CoISimProfiler;

// The outer loop still reads each live road, lane, destruction flag, offset,
// terrain flag and ordered segment. Fuse just the numeric sample traversal.
// This does not change render callbacks or represent a second road graph.
internal static class FleetRoads
{
    private static int closest,transition,hit,fallback,mode;
    private static readonly Type R=typeof(FleetRoads),D=typeof(DrivingEntity);
    internal static string Report()=>$"road_mode={mode} road_lanes={closest} road_trans={transition} road_hits={hit} road_ref={fallback}";
    internal static void Install(Harmony h,int flags=3)
    {
        if(D.Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b") ||
           flags<=0 || (flags&~3)!=0)throw new NotSupportedException("Unsupported road geometry build");
        var a=AccessTools.DeclaredMethod(D,"FindClosestPointOnRoad",new[]{typeof(Tile2f),typeof(RelTile1f)});
        var b=AccessTools.DeclaredMethod(D,"tryProjectRoadHeightDuringTransition");
        if(a?.GetMethodBody()?.GetILAsByteArray()?.Length!=670 || b?.GetMethodBody()?.GetILAsByteArray()?.Length!=584 ||
            Harmony.GetPatchInfo(a)?.Owners.Count>0 || Harmony.GetPatchInfo(b)?.Owners.Count>0)
            throw new NotSupportedException("Modified driving geometry");
        foreach(var shape in new[]{typeof(Tile3f),typeof(RelTile2f),typeof(Fix32),typeof(Fix64)})
            foreach(var op in AccessTools.GetDeclaredMethods(shape))
                if((op.Name=="Lerp" || op.Name=="Dot" || op.Name=="get_LengthSqrAsFix32" ||
                    op.Name=="op_Division" || op.Name=="op_Multiply" || op.Name=="ToFix32") &&
                    Harmony.GetPatchInfo(op)?.Owners.Count>0)throw new NotSupportedException("Modified arithmetic");
        mode=flags;closest=transition=hit=fallback=0;
        if((flags&1)!=0)h.Patch(a,transpiler:new HarmonyMethod(R,nameof(Project)));
        if((flags&2)!=0)h.Patch(b,transpiler:new HarmonyMethod(R,nameof(Follow)));
    }
    private static IEnumerable<CodeInstruction> Project(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        if(c.Count!=227 || (c[80].operand as MethodInfo)?.Name!="GetTransformedRoadLane" ||
           c[89].opcode!=OpCodes.Ldc_I4_0 || c[75].opcode!=OpCodes.Brtrue ||
           !c[195].labels.Contains((Label)c[75].operand) || c[89].labels.Count!=0)
            throw new NotSupportedException("Road sample loop");
        c.InsertRange(89,new[]{new CodeInstruction(OpCodes.Ldarg_1),CodeInstruction.LoadLocal(12,true),
            CodeInstruction.LoadLocal(13),CodeInstruction.LoadLocal(4,true),CodeInstruction.LoadLocal(5,true),
            CodeInstruction.LoadLocal(6,true),CodeInstruction.LoadLocal(7,true),
            CodeInstruction.Call(R,nameof(Closest)),new CodeInstruction(OpCodes.Brtrue,c[75].operand)});
        return c;
    }
    private static IEnumerable<CodeInstruction> Follow(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=178 || (c[21].operand as MethodInfo)?.Name!="GetTransformedRoadLane" ||
           c[47].opcode!=OpCodes.Ldloca_S || c[46].opcode!=OpCodes.Brtrue ||
           !c[171].labels.Contains((Label)c[46].operand) || c[47].labels.Count!=0)
            throw new NotSupportedException("Road transition loop");
        var normal=generator.DefineLabel();
        var z=generator.DeclareLocal(typeof(HeightTilesF?));
        c[47].labels.Add(normal);
        c.InsertRange(47,new[]{CodeInstruction.LoadLocal(4),CodeInstruction.LoadLocal(2,true),
            CodeInstruction.LoadLocal(3),new CodeInstruction(OpCodes.Ldloca,z),
            CodeInstruction.Call(R,nameof(Transition)),new CodeInstruction(OpCodes.Brfalse,normal),
            new CodeInstruction(OpCodes.Ldloca,z),CodeInstruction.Call(typeof(HeightTilesF?),"get_HasValue"),
            new CodeInstruction(OpCodes.Brfalse,c[46].operand),new CodeInstruction(OpCodes.Ldloc,z),
            new CodeInstruction(OpCodes.Ret)});
        return c;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Small(int value)=>unchecked((uint)(value+65536))<=131072;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Local(RelTile3f point)=>Small(point.X.RawValue) && Small(point.Y.RawValue) && Small(point.Z.RawValue);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Fits(Tile3f offset)=>Math.Abs((long)offset.X.RawValue)<(1<<29) &&
        Math.Abs((long)offset.Y.RawValue)<(1<<29) && Math.Abs((long)offset.Z.RawValue)<(1<<29);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Length(int x,int y)=>(long)x*x+(long)y*y;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ShortLength(int x,int y)=>((long)x*x>>10)+((long)y*y>>10);
    private static bool Refuse(){++fallback;return false;}

    // Nearest point, including ties in favour of the earlier segment.
    // For positive dot products, truncation to Q20 followed by rounding
    // to Q10 is equivalent to (dot * 2048 + length) / (2 * length).
    internal static bool Closest(Tile2f point,ref RoadLaneTrajectory lane,Tile3f offset,
        ref bool found,ref Fix64 best,ref Tile3f result,ref RelTile3f tangent)
    {
        var samples=lane.LaneCenterSamples;
        int count=samples.Length;
        if(count<=1)return true;
        if(!Fits(offset) || lane.LaneDirectionSamples.Length<count)return Refuse();
        int qx=point.X.RawValue-offset.X.RawValue,qy=point.Y.RawValue-offset.Y.RawValue;
        if(Math.Abs((long)qx)>524288 || Math.Abs((long)qy)>524288)return Refuse();
        var a=samples[0];
        if(!Local(a))return Refuse();
        int winner=-1,fraction=0;
        long d=found?best.RawValue:long.MaxValue;
        for(int j=1;j<count;j++)
        {
            var b=samples[j];
            if(!Local(b))return Refuse();
            int x=a.X.RawValue,y=a.Y.RawValue,px=qx-x,py=qy-y;
            int dx=b.X.RawValue-x,dy=b.Y.RawValue-y;
            long len=Length(dx,dy),dot=(long)px*dx+(long)py*dy;
            int u=dot<=0?0:dot>=len?1024:(int)(((dot<<11)+len)/(len<<1));
            long candidate=Length((dx*u>>10)-px,(dy*u>>10)-py);
            if(candidate<d){d=candidate;fraction=u;winner=j-1;}
            a=b;
        }
        ++closest;
        if(winner>=0)
        {
            var f=Fix32.FromRaw(fraction);
            var directions=lane.LaneDirectionSamples;
            found=true;best=Fix64.FromRaw(d);
            result=(offset+samples[winner]).Lerp(offset+samples[winner+1],f);
            tangent=directions[winner].Lerp(directions[winner+1],f);
        }
        return true;
    }

    // This method asks for first acceptable height, not nearest distance.
    // The stock perpendicular test quantizes each squared component before
    // adding it, then multiplies by the separately rounded parameter square.
    // The final segment alone has a second test for overshooting its endpoint.
    internal static bool Transition(RelTile2f point,ref RoadLaneTrajectory lane,Tile3f offset,out HeightTilesF? z)
    {
        z=null;
        int qx=point.X.RawValue,qy=point.Y.RawValue;
        if(!Fits(offset) || Math.Abs((long)qx)>512000 || Math.Abs((long)qy)>512000)return Refuse();
        var samples=lane.LaneCenterSamples;
        int n=samples.Length;
        if(n<=1)return true;
        var a=samples[0];
        if(!Local(a))return Refuse();
        for(int j=1;j<n;++j)
        {
            var b=samples[j];
            if(!Local(b))return Refuse();
            int x=a.X.RawValue,y=a.Y.RawValue,px=qx-x,py=qy-y;
            int dx=b.X.RawValue-x,dy=b.Y.RawValue-y;
            long len=Length(dx,dy);
            if(len==0)return Refuse();
            long dot=(long)px*dx+(long)py*dy;
            long scaled=dot<<11;
            // Negative fractions rounding to zero are still valid.
            if(scaled>-len)
            {
                int f=(int)((scaled+len)/(len<<1));
                if(f<=1024)
                {
                    long sq=ShortLength(px,py)-(((f*f>>10)*ShortLength(dx,dy))>>10);
                    if(sq<=1024)
                    {
                        z=(offset+a).Lerp(offset+b,Fix32.FromRaw(f)).Height;
                        ++hit;break;
                    }
                }
                else if(j==n-1)
                {
                    long over=(f-1024)*ShortLength(dx,dy)>>10;
                    if(over>int.MaxValue)return Refuse();
                    if(over<=4096 && ShortLength(px-dx,py-dy)<=4096)
                    {
                        z=(offset+b).Height;
                        ++hit;break;
                    }
                }
            }
            a=b;
        }
        ++transition;
        return true;
    }
}
