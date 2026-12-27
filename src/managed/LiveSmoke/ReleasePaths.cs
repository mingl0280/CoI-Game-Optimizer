global using JobProbe=CoISimProfiler.NoJobHooks;

namespace CoISimProfiler;

// The mine patch guards only allow a prefix/finalizer declared on their
// own probe type. An empty type cannot own a hook, so production rejects
// every foreign observer without linking the sampling implementation.
internal static class NoJobHooks { }

// Only these two directory slots are shared with the retired planning
// backends. LiveSession owns and restores them when switching worlds.
internal static class UnifiedDispatch { internal static string ModPath=""; }
internal static class ResidentPlan { internal static string ModPath=""; }

// Shared transport hot paths can never arm a survey in production.
// Forward the original dispatches without an entity timer or event hook.
internal static class PulseSurvey
{
    internal static bool Active=>false;
    internal static bool Dock(Mafi.Core.Entities.IEntityWithSimUpdate item)=>FluxDocks.Step(item);
    internal static void Track(Mafi.Core.Entities.IEntityWithSimUpdate item)=>item.SimUpdate();
    internal static void Output(long start) { }
}
