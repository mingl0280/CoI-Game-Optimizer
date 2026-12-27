using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi.Core.Buildings.Mine;
using Mafi.Core.Entities;

namespace CoISimProfiler;

// ATD 0.15.6 requests every mine tower on every tick. Only the ordered list
// of entity identities is reusable. Priority, product, claims, and the truck
// buffer registry are still evaluated in ATD at the original positions.
internal static class TowerIndex
{
    private static readonly FleetIndex.Roster<MineTower> towers=new FleetIndex.Roster<MineTower>();
    private static bool enabled;
    internal static long Mismatches=>towers.Mismatches;
    internal static void Select(bool value)
    {
        enabled=value;
        towers.Reset();
    }
    internal static string Report()=>$"tower={(enabled?1:0)} tower_hits={towers.Hits} tower_scans={towers.Builds} tower_skip={towers.Bypasses} tower_checks={towers.Checks} tower_mismatch={Mismatches}";
    internal static void Install(Harmony h,Assembly asm)
    {
        var method=AccessTools.DeclaredMethod(asm.GetType("AutoTerrainDesignations.AutoDepthDesignation",true)!, "SyncActiveDumpingDemand");
        var iterator=typeof(EntitiesManager).GetMethods().Single(m=>m.Name=="GetAllEntitiesOfType" &&
            m.IsGenericMethodDefinition && m.GetParameters().Length==0).MakeGenericMethod(typeof(MineTower));
        if(typeof(EntitiesManager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           !AtdBuild.Known(asm.ManifestModule.ModuleVersionId) ||
           method?.MetadataToken!=AtdBuild.TowerToken(asm.ManifestModule.ModuleVersionId) ||
           method.GetMethodBody()?.GetILAsByteArray()?.Length!=842 ||
           Harmony.GetPatchInfo(method)?.Owners.Count>0 || Harmony.GetPatchInfo(iterator)?.Owners.Count>0)
            throw new NotSupportedException("Modified dumping requests");
        Select(false);
        h.Patch(method,transpiler:new HarmonyMethod(typeof(TowerIndex),nameof(Rewrite)));
    }
    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
    {
        var code=instructions.ToList();
        var op=code.Single(i=>i.opcode==OpCodes.Callvirt && i.operand is MethodInfo m &&
            m.DeclaringType==typeof(IEntitiesManager) && m.Name=="GetAllEntitiesOfType" &&
            m.ReturnType==typeof(IEnumerable<MineTower>) && m.GetParameters().Length==0);
        op.opcode=OpCodes.Call;
        op.operand=AccessTools.DeclaredMethod(typeof(TowerIndex),nameof(Read));
        return code;
    }
    internal static IEnumerable<MineTower> Read(IEntitiesManager manager)=>
        enabled ? towers.Read(manager) : manager.GetAllEntitiesOfType<MineTower>();
}
