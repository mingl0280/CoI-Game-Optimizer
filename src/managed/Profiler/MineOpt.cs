using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Vehicles.Trucks;

namespace CoISimProfiler;

// Only the free-excavation request, never the global truck provider.
internal static class MineOpt
{
    internal static bool Supported(Guid mod,Guid core)
    {
        return (mod==new Guid("fba548df-91b9-4ebd-9ba0-9b48c722c232") &&
            (core==new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe") ||
             core==new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b"))) ||
            (AtdBuild.Known(mod) &&
             core==new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b"));
    }

    internal static void Install(Harmony harmony,Assembly atd)
    {
        const string root = "AutoTerrainDesignations.AutoDepthDesignation";
        var mine = atd.GetType(root + "+DefaultMine", true)!;
        if (!Supported(mine.Module.ModuleVersionId,typeof(Truck).Module.ModuleVersionId))
            throw new NotSupportedException("Unsupported mine and game builds.");

        var request = AccessTools.DeclaredMethod(mine, "RequestTruck");
        var closure = atd.GetType(root + "+DefaultMine+<>c__DisplayClass42_0", true);
        var filter = AccessTools.DeclaredMethod(closure, "<RequestTruck>b__0");
        if (request == null || filter == null)
            throw new NotSupportedException("Missing ATD RequestTruck or its filter.");
        var requestInfo = Harmony.GetPatchInfo(request);
        if (requestInfo != null && (requestInfo.Owners.Any(id => id != "coisimlab.measure") ||
            requestInfo.Transpilers.Count != 0 || requestInfo.Finalizers.Count != 0))
            throw new NotSupportedException("Conflicting patch on ATD.RequestTruck: " + string.Join(", ", requestInfo.Owners));
        if (Harmony.GetPatchInfo(filter)?.Owners.Count > 0)
            throw new NotSupportedException("Conflicting patch on ATD.RequestTruck filter.");

        // Only the known ATD ownership/assignment readers may be present on these calls.
        CheckReader(typeof(Truck), "IsAvailableToBalanceCargo", atd.GetType(root + "+DefaultMinePatches", true)!, "AvailabilityPostfix");
        CheckReader(typeof(Vehicle), "get_AssignedTo", atd.GetType(root, true)!, "VehicleAssignedToPostfix");
        harmony.Patch(filter, transpiler: new HarmonyMethod(typeof(MineOpt), nameof(Filter)));
        try { harmony.Patch(request, transpiler: new HarmonyMethod(typeof(MineOpt), nameof(Request))); }
        catch
        {
            harmony.Unpatch(filter, HarmonyPatchType.Transpiler, harmony.Id);
            throw;
        }
    }

    private static void CheckReader(Type type, string name, Type owner, string postfix)
    {
        var info = Harmony.GetPatchInfo(AccessTools.DeclaredMethod(type, name));
        if (info != null && (info.Prefixes.Count != 0 || info.Transpilers.Count != 0 || info.Finalizers.Count != 0 ||
            info.Postfixes.Any(p => p.PatchMethod != AccessTools.DeclaredMethod(owner, postfix))))
            throw new NotSupportedException($"Conflicting truck patch on {name}: " + string.Join(", ", info.Owners));
    }

    private static IEnumerable<CodeInstruction> Filter(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        if (code.Count != 71 || code[12].operand is not MethodInfo assigned || assigned.Name != "get_AssignedTo" ||
            code[20].operand is not MethodInfo sorter || sorter.Name != "TryGetOreSorterForAssignedTruck" ||
            !code[32].Calls(AccessTools.Method(typeof(Truck), "IsAvailableToBalanceCargo")) ||
            (code[33].opcode != OpCodes.Brfalse_S && code[33].opcode != OpCodes.Brfalse) ||
            code.Skip(11).Take(23).Any(i => i.labels.Count != 0))
            throw new NotSupportedException("Unexpected ATD truck predicate IL.");

        // Keep exclusions and ownership first. Reject busy or unavailable vehicles
        // before AssignedTo and the explicit sorter lookup both take the sorter lock.
        // No results survive a request, even during an immediate reassignment.
        var available = code.GetRange(22, 12);
        available[8].opcode = OpCodes.Brtrue;
        available[11].opcode = OpCodes.Brfalse;
        code.RemoveRange(22, 12);
        code.InsertRange(11, available);
        return code;
    }

    private static IEnumerable<CodeInstruction> Request(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        if (code.Count != 109 || !Linq(code[69], "Where") || !Linq(code[73], "OrderBy") ||
            !Linq(code[83], "ThenBy") || !Linq(code[84], "FirstOrDefault"))
            throw new NotSupportedException("Unexpected ATD truck selection IL.");

        // Keep the original predicate, fixed-point distance and ID delegates on
        // the stack. Everything from pair creation through enqueue is unchanged.
        foreach (int index in new[] { 69, 73, 83 })
        {
            code[index].opcode = OpCodes.Nop;
            code[index].operand = null;
        }
        code[84].operand = AccessTools.DeclaredMethod(typeof(MineOpt), nameof(SelectTruck));
        return code;
    }

    private static bool Linq(CodeInstruction i, string name) => i.opcode == OpCodes.Call &&
        i.operand is MethodInfo method && method.DeclaringType == typeof(Enumerable) && method.Name == name;

    internal static Truck? SelectTruck(IEnumerable<Truck> trucks, Func<Truck, bool> eligible,
        Func<Truck, Fix64> distance, Func<Truck, int> id)
    {
        Truck? best = null;
        Fix64 shortest = default;
        foreach (var truck in trucks)
        {
            if (!eligible(truck)) continue;
            var score = distance(truck);
            if (best != null)
            {
                int order = score.CompareTo(shortest);
                if (order > 0 || (order == 0 && id(truck) >= id(best))) continue;
            }
            shortest = score;
            best = truck;
        }
        return best;
    }
}
