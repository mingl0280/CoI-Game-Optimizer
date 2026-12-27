using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.PathFinding;
using Mafi.Core.Terrain;
using Provider=Mafi.Core.PathFinding.ShipsClearancePathabilityProvider;
using Tiles=Mafi.Collections.Lyst<Mafi.Tile2i>;
using Docks=Mafi.Collections.Dict<Mafi.Tile2i,int>;

namespace CoISimProfiler;

// b640 6b56: IsBlockingShips is true on all non-ocean cells. Both
// height classes then set one lane, no observable operation provided
// both bits were already present. Preserve updateTile on every other
// cell. The assertion, dirty event and queue clears stay in their IL.
internal static class ShipLanes
{
    private static readonly AccessTools.FieldRef<Provider,Tiles> pending=
        AccessTools.FieldRefAccess<Provider,Tiles>("m_changedTiles");
    private static readonly AccessTools.FieldRef<Provider,Tiles> changed=
        AccessTools.FieldRefAccess<Provider,Tiles>("m_dirtyTilesToReportTmp");
    private static readonly AccessTools.FieldRef<Provider,Docks> docks=
        AccessTools.FieldRefAccess<Provider,Docks>("m_cargoDockBlocking");
    private static readonly AccessTools.FieldRef<Provider,ulong[][]> lanes=
        AccessTools.FieldRefAccess<Provider,ulong[][]>("m_chunkBlocking");
    private static readonly AccessTools.FieldRef<Provider,int> columns=
        AccessTools.FieldRefAccess<Provider,int>("m_fineCountX");
    private static readonly AccessTools.FieldRef<Provider,BitMap> invalid=
        AccessTools.FieldRefAccess<Provider,BitMap>("m_finePathabilityDirty");
    private static readonly AccessTools.FieldRef<Provider,TerrainManager> world=
        AccessTools.FieldRefAccess<Provider,TerrainManager>("TerrainManager");
    private static readonly AccessTools.FieldRef<TerrainManager,TerrainManager.TerrainData> state=
        AccessTools.FieldRefAccess<TerrainManager,TerrainManager.TerrainData>("m_data");
    private static Action<Provider,Tile2i,BitMap,Tiles>? update;
    private static int owner,cap,enabled,groups,total,skip;
    internal static void Begin()
    {
        owner=Environment.CurrentManagedThreadId;
        groups=total=skip=0;
    }
    internal static void Select(bool on)
    {
        enabled=on?cap:0;
        Begin();
    }
    internal static string Report()=>$"shl_cap={cap} shl_mode={enabled} shl_calls={groups} shl_count={total} shl_skip={skip}";
    internal static void Reset()
    {
        owner=cap=enabled=groups=total=skip=0;
        update=null;
    }

    private static bool Process(Provider target)
    {
        if(enabled==0 || owner!=Environment.CurrentManagedThreadId || target.GetType()!=typeof(Provider))return false;
        var input=pending(target);
        if(input==null || input.Count<16)return false;
        var table=docks(target);
        var map=world(target);
        var bits=lanes(target);
        var output=changed(target);
        if(table==null || !table.HasDefaultComparer || map==null || bits==null || bits.Length<2 ||
           bits[0]==null || bits[1]==null || output==null || ReferenceEquals(input,output))return false;
        var flags=state(map).Flags;
        int width=map.TerrainWidth,cols=columns(target);
        if(flags==null || width<=0 || cols<=0)return false;
        var dirty=invalid(target);
        var a=bits[0]; var b=bits[1];
        int n=input.Count,passed=0;
        var queue=input.GetBackingArray();
        for(int j=0;j<n;++j)
        {
            var t=queue[j];
            int id=t.X+t.Y*width;
            int cell=(t.X>>2)+(t.Y>>2)*cols;
            if((uint)id<(uint)flags.Length && (flags[id]&4)==0 &&
               (uint)cell<(uint)a.Length && (uint)cell<(uint)b.Length &&
               (a[cell]&b[cell]&(1UL<<((t.X&3)+((t.Y&3)<<2))))!=0)
                ++passed;
            else update!(target,t,dirty,output);
        }
        ++groups;
        total+=n;
        skip+=passed;
        return true;
    }

    private static IEnumerable<CodeInstruction> Replace(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=39 || c[5].opcode!=OpCodes.Ldarg_0 || c[23].opcode!=OpCodes.Ldarg_0 ||
           !(c[19].operand is MethodInfo m) || m.MetadataToken!=0x06006b56 ||
           !(c[24].operand is FieldInfo f) || f.Name!="OnMultipleFineChunksDirtied")
            throw new NotSupportedException("Unknown b640 ship update loop");
        var done=generator.DefineLabel();
        c[23].labels.Add(done);
        c.InsertRange(5,new[]{
            new CodeInstruction(OpCodes.Ldarg_0),
            CodeInstruction.Call(typeof(ShipLanes),nameof(Process)),
            new CodeInstruction(OpCodes.Brtrue,done)
        });
        return c;
    }
    internal static void Install(Harmony owner)
    {
        Reset();
        var m=typeof(Provider).Module;
        if(m.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b")) return;
        bool Clean(Type t,params string[] names)=>AccessTools.GetDeclaredMethods(t).Where(a=>names.Contains(a.Name))
            .All(a=>(Harmony.GetPatchInfo(a)?.Owners.Count??0)==0);
        var entry=m.ResolveMethod(0x06006b57)!;
        var one=(MethodInfo)m.ResolveMethod(0x06006b56)!;
        if(entry.Name!="UpdateChangedTiles" || entry.DeclaringType!=typeof(Provider) ||
           entry.GetMethodBody()?.GetILAsByteArray()?.Length!=129 || one.Name!="updateTile" ||
           !Clean(typeof(Provider),"updateTile","UpdateChangedTiles","IsOceanTileBlocked","markDirty") ||
           !Clean(typeof(TerrainManager),"get_TerrainWidth","IsBlockingShips","get_BlocksShipsFlagsMask") ||
           !Clean(typeof(Docks),"TryGetValue") ||
           !Clean(m.GetType("Mafi.Core.PathFinding.ShipHeightClassExtensions")!,"GetMinDepth","GetShipHeight"))return;
        update=(Action<Provider,Tile2i,BitMap,Tiles>)one.CreateDelegate(typeof(Action<Provider,Tile2i,BitMap,Tiles>));
        owner.Patch(entry,transpiler:new HarmonyMethod(typeof(ShipLanes),nameof(Replace)));
        cap=1;
    }
}
