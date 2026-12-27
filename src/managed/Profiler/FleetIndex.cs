using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi.Collections;
using Mafi.Core.Entities;
using Mafi.Core.Vehicles.Trucks;

namespace CoISimProfiler;

// Only changes the enumeration at the ATD RequestTruck call site.
// GetAllEntitiesOfType walks *every* entity. Retain the original order, not a
// hash-set iteration order. Recheck each truck's eligibility at each request.
internal static class FleetIndex
{
    private static readonly FieldInfo SetField = AccessTools.Field(typeof(EntitiesManager), "m_entities");
    private static readonly FieldInfo VersionField = AccessTools.Field(typeof(Set<IEntity>), "m_version");
    private static readonly Roster<Truck> fleet = new Roster<Truck>();
    internal static long Hits => fleet.Hits;
    internal static long Builds => fleet.Builds;
    internal static long Bypasses => fleet.Bypasses;
    internal static long Checks => fleet.Checks;
    internal static long Mismatches => fleet.Mismatches;
    internal static void Reset() => fleet.Reset();
    internal static IEnumerable<Truck> Read(IEntitiesManager manager) => fleet.Read(manager);

    internal static void Install(Harmony harmony,Assembly atd)
    {
        var mine = atd.GetType("AutoTerrainDesignations.AutoDepthDesignation+DefaultMine", true)!;
        var request = AccessTools.DeclaredMethod(mine, "RequestTruck");
        var source = typeof(EntitiesManager).GetMethods().Single(m =>
            m.Name == "GetAllEntitiesOfType" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
        if (!MineOpt.Supported(mine.Module.ModuleVersionId,typeof(EntitiesManager).Module.ModuleVersionId) ||
            (typeof(Set<IEntity>).Module.ModuleVersionId != new Guid("2c132948-f4e2-4192-b4d6-d42c4bb52b19") &&
             typeof(Set<IEntity>).Module.ModuleVersionId != new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) ||
            SetField?.FieldType != typeof(Set<IEntity>) || VersionField?.FieldType != typeof(int) ||
            Harmony.GetPatchInfo(source.MakeGenericMethod(typeof(Truck)))?.Owners.Count > 0 ||
            Harmony.GetPatchInfo(request)?.Transpilers.Count != 1)
            throw new NotSupportedException("Fleet index requires the tested entity collections and ATD request.");
        Reset();
        harmony.Patch(request, transpiler: new HarmonyMethod(typeof(FleetIndex), nameof(Rewrite)) { priority = Priority.Last });
    }

    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var call = code.Single(c => c.opcode == OpCodes.Callvirt && c.operand is MethodInfo m &&
            m.DeclaringType == typeof(IEntitiesManager) && m.Name == "GetAllEntitiesOfType" &&
            m.GetParameters().Length == 0 && m.ReturnType == typeof(IEnumerable<Truck>));
        call.opcode = OpCodes.Call;
        call.operand = AccessTools.DeclaredMethod(typeof(FleetIndex), nameof(Read));
        return code;
    }

    // Every call site owns its sampler and lifetime, even across world changes.
    internal sealed class Roster<T> where T : class, IEntity
    {
        private View? view;
        internal long Hits, Builds, Bypasses, Checks, Mismatches;
        private bool disabled;

        private sealed class View
        {
            internal readonly IEntitiesManager World;
            internal readonly Set<IEntity> Members;
            internal readonly object Linear;
            internal readonly int Version;
            internal readonly T[] Rows;

            internal View(IEntitiesManager world, Set<IEntity> members, object linear, int version, T[] rows)
            {
                World = world;
                Members = members;
                Linear = linear;
                Version = version;
                Rows = rows;
            }
        }

        internal void Reset()
        {
            view = null;
            Hits = Builds = Bypasses = Checks = Mismatches = 0;
            disabled = false;
        }

        internal IEnumerable<T> Read(IEntitiesManager manager)
        {
            if (disabled || manager.GetType() != typeof(EntitiesManager) || !(SetField.GetValue(manager) is Set<IEntity> members))
                return manager.GetAllEntitiesOfType<T>();

            // Core changes the set before the linear list. During RemovedFromWorld
            // a nested dispatch can observe different sizes. Never publish that view.
            var linear = manager.Entities;
            if (members.Count != linear.Count)
            {
                Bypasses++;
                view = null;
                return manager.GetAllEntitiesOfType<T>();
            }
            int version = (int)VersionField.GetValue(members)!;
            var current = view;
            if (current != null && ReferenceEquals(current.World, manager) &&
                ReferenceEquals(current.Members, members) && ReferenceEquals(current.Linear, linear) &&
                current.Version == version)
            {
                Hits++;
                // Validate a sample of real hits in traversal order against the game.
                // Discard the cache for the rest of this arm on any disagreement.
                if ((Hits & 255) == 1)
                {
                    Checks++;
                    int i = 0;
                    foreach (var item in manager.GetAllEntitiesOfType<T>())
                    {
                        if (i == current.Rows.Length || !ReferenceEquals(current.Rows[i++], item))
                        { i = -1; break; }
                    }
                    if (i != current.Rows.Length)
                    {
                        Mismatches++;
                        disabled = true;
                        view = null;
                        return manager.GetAllEntitiesOfType<T>();
                    }
                }
                return current.Rows;
            }

            Builds++;
            var rows = manager.GetAllEntitiesOfType<T>().ToArray();
            if ((int)VersionField.GetValue(members)! == version && members.Count == linear.Count)
                view = new View(manager, members, linear, version, rows);
            return rows;
        }
    }
}
