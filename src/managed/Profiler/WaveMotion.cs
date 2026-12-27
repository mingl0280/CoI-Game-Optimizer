using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.PathFinding;
using Mafi.Core.Terrain;
using Mafi.Numerics;
using Chunk = Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Mask = Mafi.Numerics.UInt128;

namespace CoISimProfiler;

// One simulation thread. No predictions or delayed world writes. The plan cache
// contains numeric geometry only, never a previous pathability answer or a
// reference to the world. All stateful and uncertain cases use the original IL.
internal static partial class WaveMotion
{
    internal const int Routes=1, Tracks=2, Drive=4;
    private static int mode, routeSeen, routeBuilt, routePassed, trackSeen, trackPassed, driveSeen, drivePassed;
    private static Plan?[]? plans;
    private static int owner;
    internal static string Stats() =>
        $"motion_mode={mode} motion_routes={routeSeen} motion_plans={routeBuilt} motion_clear={routePassed} motion_tiles={trackSeen} motion_deep={trackPassed} motion_forward={driveSeen} motion_fused={drivePassed}";

    internal static void Reset()
    {
        mode=routeSeen=routeBuilt=routePassed=trackSeen=trackPassed=driveSeen=drivePassed=0;
        plans=null;
        owner=0;
    }

    private static readonly Type PF=typeof(PathFindingEntity), DE=typeof(DrivingEntity),
        Grid=typeof(ClearancePathabilityProvider), Ground=typeof(DynamicGroundEntity);
    private static MethodInfo Find(Type t,string name,Type[]? args=null)=>
        AccessTools.DeclaredMethod(t,name,args) ?? throw new MissingMethodException(t.Name,name);
    private static CodeInstruction Helper(string name)=>new CodeInstruction(OpCodes.Call,Find(typeof(WaveMotion),name));
    private static void RequireUnmodified(params MethodInfo[] methods)
    {
        foreach(var m in methods)
            if(Harmony.GetPatchInfo(m)?.Owners.Count>0)
                throw new NotSupportedException("WaveMotion conflicts with "+m.DeclaringType?.Name+"."+m.Name);
    }

    internal static void Install(Harmony h) => Install(h,Routes|Tracks|Drive);
    internal static void Install(Harmony h,int requested)
    {
        var core=DE.Module.ModuleVersionId;
        var math=typeof(Fix32).Module.ModuleVersionId;
        bool supported=(core==new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") &&
                        math==new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19")) ||
                       (core==new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") &&
                        math==new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"));
        if(mode!=0 || (requested&~7)!=0 || requested==0 || !supported)
            throw new NotSupportedException("Unexpected WaveMotion state or game version.");
        var changes=new List<(MethodInfo Method,MethodInfo Patch)>();
        void Add(MethodInfo m,string patch)
        {
            RequireUnmodified(m);
            changes.Add((m,Find(typeof(WaveMotion),patch)));
        }
        if((requested&Routes)!=0)
        {
            RequireUnmodified(Find(Grid,"IsPathableRaw"),Find(Grid,"ExtractClearanceFromMask"),
                Find(Grid,"TryGetChunkIndexIfNotOffLimits"),Find(Grid,"GetOrCreateChunkAt"),
                Find(typeof(Chunk),"EnsureAllNeighbors"),Find(typeof(Chunk),"EnsureNotDirty"),
                Find(typeof(Chunk),"getLocalCoord"),Find(typeof(Chunk),"get_IsDirty"),
                Find(typeof(Chunk),"get_IsDirtyForSim"),Find(typeof(Chunk),"get_IsAdoptedBySim"),
                Find(typeof(Chunk),"IsPathable",new[]{typeof(Tile2i),typeof(RelTile1i),typeof(Mask)}),
                Find(typeof(Chunk),"IsPathable",new[]{typeof(RelTile2i),typeof(RelTile1i),typeof(Mask)}),
                Find(typeof(TerrainManager),"GetChunk8Index",new[]{typeof(Tile2i)}),
                Find(typeof(TerrainManager),"IsOffLimitsOrInvalid",new[]{typeof(Tile2i)}));
            Add(Find(PF,"checkPathValid"),nameof(Route));
        }
        if((requested&Tracks)!=0)
        {
            if(!FleetPatchGuard.PermitsDisrupt(Find(typeof(TerrainManager),"Disrupt")))
                throw new NotSupportedException("Modified terrain disruption");
            RequireUnmodified(
                Find(typeof(TerrainManager),"tryConvertMaterialOnTile"),
                Find(typeof(TerrainManager),"ExtendTileIndex",new[]{typeof(Tile2i)}),
                Find(typeof(TerrainManager),"get_TileLayersData"),Find(typeof(TerrainManager),"get_DisruptedMaterialIds"),
                Find(typeof(ThicknessTilesF),"ScaledBy",new[]{typeof(Percent)}));
            Add(Find(Ground,"disruptSurfaceAt",new[]{typeof(Tile2i)}),nameof(Track));
        }
        if((requested&Drive)!=0)
        {
            VerifyDrive();
            Add(Find(DE,"handleDrivingForwards"),nameof(Controller));
            foreach(string name in new[]{"PerformMoveStep","getRelativeTurnCenter","canDriveForwards"})
                Add(Find(DE,name),nameof(Movement));
        }
        Reset();
        owner=System.Threading.Thread.CurrentThread.ManagedThreadId;
        if((requested&Routes)!=0) plans=new Plan?[2048];
        try
        {
            foreach(var item in changes) h.Patch(item.Method,transpiler:new HarmonyMethod(item.Patch));
            mode=requested;
        }
        catch
        {
            Reset();
            foreach(var item in changes) h.Unpatch(item.Method,item.Patch);
            throw;
        }
    }

    private static IEnumerable<CodeInstruction> Route(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        if(c.Count!=532 || c[18].opcode!=OpCodes.Brfalse ||
            !c[116].labels.Contains((Label)c[18].operand) ||
            !(c[23].operand is FieldInfo p) || p.FieldType!=typeof(LystStruct<Tile2i>) ||
            c[22].opcode!=OpCodes.Ldloca_S || c[23].opcode!=OpCodes.Ldflda ||
            (c[44].operand as MethodInfo)?.Name!="IsPathableRaw" || c[19].labels.Count!=0)
            throw new NotSupportedException("Unexpected route block");
        // A successful proof skips the rasterizer and both following waypoints.
        // Continue at the original live road-transition test, even on success.
        c.InsertRange(19,new[] {
            c[38].Clone(),c[39].Clone(),c[42].Clone(),c[43].Clone(),
            new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(PF,"m_targetRaw")),
            c[22].Clone(),c[23].Clone(),Helper(nameof(Clear)),
            new CodeInstruction(OpCodes.Brtrue,c[18].operand)
        });
        return c;
    }

    private sealed class Plan
    {
        private Tile2i start,end,next,after,min,max;
        private Mask mask;
        private int width,length,chunkCount,rowCount;
        private bool ready;
        private struct Part { internal int Id, Neighbors, FirstRow; }
        private struct Test { internal int Index; internal ulong High,Low; }
        private Part[] parts=new Part[8];
        private Test[] tests=new Test[40];

        internal bool Matches(Tile2i a,Tile2i b,Tile2i c,Tile2i d,int n,Mask m,TerrainManager terrain) =>
            ready && start==a && end==b && next==c && after==d && length==n &&
            m.ValueHigh==mask.ValueHigh && m.ValueLow==mask.ValueLow &&
            width==terrain.Chunk8PerWidth && min==terrain.MinOnLimits && max==terrain.MaxOnLimitsExcl;

        internal bool Build(Tile2i a,Tile2i b,Tile2i c,Tile2i d,int n,Mask m,TerrainManager terrain)
        {
            ready=false;
            int size=(int)(m.ValueHigh>>56);
            if(size<1 || size>5 || Math.Abs((long)b.X-a.X)>128 || Math.Abs((long)b.Y-a.Y)>128 ||
                terrain.IsOffLimitsOrInvalid(a) || terrain.IsOffLimitsOrInvalid(b)) return false;
            start=a; end=b; next=c; after=d; length=n; mask=m;
            width=terrain.Chunk8PerWidth; min=terrain.MinOnLimits; max=terrain.MaxOnLimitsExcl;
            chunkCount=rowCount=0;
            var raw=new Mask(m.ValueHigh&0x00ffffffffffffffUL,m.ValueLow);
            foreach(var point in new LineRasterizer(a.Vector2i,b.Vector2i,false))
                if(!Add(new Tile2i(point),size,raw,terrain))return false;
            if(n>1 && !Add(c,size,raw,terrain))return false;
            if(n>2 && !Add(d,size,raw,terrain))return false;
            ready=true;
            return true;
        }

        private bool Add(Tile2i tile,int size,Mask raw,TerrainManager terrain)
        {
            if(terrain.IsOffLimitsOrInvalid(tile))return false;
            int id=terrain.GetChunk8Index(tile).Value;
            if(chunkCount==0 || parts[chunkCount-1].Id!=id)
            {
                if(chunkCount==parts.Length)Array.Resize(ref parts,chunkCount*2);
                parts[chunkCount++]=new Part{Id=id,FirstRow=rowCount};
            }
            ref var part=ref parts[chunkCount-1];
            int x=tile.X&7,y=tile.Y&7;
            bool right=x+size>8, up=y+size>8;
            if(right)part.Neighbors|=1;
            if(up)part.Neighbors|=2;
            if(right && up)part.Neighbors|=4;
            var maskHere=raw<<(x*10);
            for(int i=0;i<size;i++)
            {
                int index=id*12+y+i,j=rowCount-1;
                while(j>=part.FirstRow && tests[j].Index!=index)j--;
                if(j<part.FirstRow)
                {
                    if(rowCount==tests.Length)Array.Resize(ref tests,rowCount*2);
                    tests[j=rowCount++]=new Test{Index=index};
                }
                tests[j].High|=maskHere.ValueHigh;
                tests[j].Low|=maskHere.ValueLow;
            }
            return true;
        }

        private static bool Clean(Chunk? c)=>c!=null && !c.IsDirty && !c.IsDirtyForSim;
        internal bool Prove(Option<Chunk>[] data,Mask[] rows)
        {
            for(int i=0;i<chunkCount;++i)
            {
                ref var p=ref parts[i];
                if((uint)p.Id>=(uint)data.Length)return false;
                var c=data[p.Id].ValueOrNull;
                if(c==null || !c.IsAdoptedBySim || !c.AllNeighborsEnsured || !SimReady(c) ||
                    !Clean(c) || c.ChunkIndex.Value!=p.Id)return false;
                if((p.Neighbors&1)!=0 && !Clean(c.PlusXNeighbor.ValueOrNull))return false;
                if((p.Neighbors&2)!=0 && !Clean(c.PlusYNeighbor.ValueOrNull))return false;
                if((p.Neighbors&4)!=0 && !Clean(c.PlusXyNeighbor.ValueOrNull))return false;
            }
            ulong blocked=0;
            for(int i=0;i<rowCount;++i)
            {
                ref var b=ref tests[i];
                if((uint)b.Index>=(uint)rows.Length)return false;
                ref var r=ref rows[b.Index];
                blocked|=(r.ValueHigh&b.High)|(r.ValueLow&b.Low);
            }
            return blocked==0;
        }
    }

    private static AccessTools.FieldRef<T,V> Field<T,V>(string name) where T:class=>AccessTools.FieldRefAccess<T,V>(name);
    private static readonly AccessTools.FieldRef<ClearancePathabilityProvider,Option<Chunk>[]> Data=Field<ClearancePathabilityProvider,Option<Chunk>[]>("m_data");
    private static readonly AccessTools.FieldRef<ClearancePathabilityProvider,Mask[]> Rows=Field<ClearancePathabilityProvider,Mask[]>("m_chunkPfData");
    private static readonly AccessTools.FieldRef<Chunk,bool> SimReady=Field<Chunk,bool>("m_simEnsuredAllNeighbors");

    internal static bool Clear(IPathabilityProvider provider,Mask mask,Tile2i a,ref LystStruct<Tile2i> path)
    {
        var cache=plans;
        if(cache==null || System.Threading.Thread.CurrentThread.ManagedThreadId!=owner || provider.GetType()!=Grid)return false;
        routeSeen++;
        var grid=(ClearancePathabilityProvider)provider;
        int n=Math.Min(3,path.Count);
        var b=path.Last;
        Tile2i c=n>1 ? path[path.Count-2]:default,d=n>2 ? path[path.Count-3]:default;
        int slot=unchecked((a.X*2377+a.Y*1049+b.X*73+b.Y*513)&(cache.Length-1));
        var plan=cache[slot]??(cache[slot]=new Plan());
        if(!plan.Matches(a,b,c,d,n,mask,grid.TerrainManager))
        {
            routeBuilt++;
            if(!plan.Build(a,b,c,d,n,mask,grid.TerrainManager))return false;
        }
        if(!plan.Prove(Data(grid),Rows(grid)))return false;
        routePassed++;
        return true;
    }
}
