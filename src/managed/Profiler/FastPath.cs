using System;
using HarmonyLib;

namespace CoISimProfiler;

// The installed set is always owned by a single, dedicated Harmony id.
// Do not layer a new set on top of the earlier planning experiments.
internal static class FastPath
{
    internal static void Install(Harmony owner,int mask)
    {
        if ((uint)mask>15u) throw new ArgumentOutOfRangeException(nameof(mask));
        try
        {
            if ((mask&1)!=0) FleetFast.Install(owner);
            if ((mask&2)!=0) BeltFast.Install(owner);
            if ((mask&4)!=0) PortFast.Install(owner);
            if ((mask&8)!=0)
            {
                RouteFast.InstallGrid(owner);
                TrackFast.Install(owner);
            }
        }
        catch
        {
            try { owner.UnpatchAll(owner.Id); }
            finally { Reset(); }
            throw;
        }
    }

    internal static void Reset()
    {
        FleetFast.Reset();
        BeltFast.Reset();
        PortFast.Reset();
    }
}
