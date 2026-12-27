using System;
using System.Threading;
using CoISimProfiler;
using HarmonyLib;

internal sealed partial class FleetBridge
{
    private int routeOwnerAtSetup,routeBound,routeRejections;
    internal static string OwnerReport()
    {
        var b=timeline;
        return b==null?"own_mode=0":$"own_mode={(b.routeOwnerAtSetup==0?0:1)} own_init={b.routeOwnerAtSetup} own_bound={b.routeBound} own_moved={b.routeRejections}";
    }
    internal static void InstallRouteOwner(Harmony h)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline before RouteOwner");
        if(b.runner!=0 || b.Frames!=0 || b.routeOwnerAtSetup!=0)
            throw new InvalidOperationException("Bind before the first update");
        h.Patch(RouteMethod(RouteB,nameof(Gather)),prefix:new HarmonyMethod(RouteB,nameof(EnterRoutes)));
        b.routeOwnerAtSetup=WaveMotion.ReserveOwner();
    }
    private static void EnterRoutes(FleetBridge __instance)
    {
        var b=__instance;
        if(!ReferenceEquals(b,timeline) || b.routeOwnerAtSetup==0 || b.runner!=1)return;
        int id=Thread.CurrentThread.ManagedThreadId;
        if(b.routeBound==0)b.routeBound=WaveMotion.BindCurrentOwner(id);
        if(id!=b.routeBound)++b.routeRejections;
    }
}

namespace CoISimProfiler
{
    internal static partial class WaveMotion
    {
        // Owner zero keeps every query on the game implementation during
        // setup. Admit a single simulation thread at the first Gather,
        // never transfer a live cache after the first accepted update.
        internal static int ReserveOwner()
        {
            if(plans==null || (mode&Routes)==0 || routeSeen!=0 || owner!=Thread.CurrentThread.ManagedThreadId)
                throw new InvalidOperationException("Bind an unused route plan on its setup thread");
            return Interlocked.Exchange(ref owner,0);
        }
        internal static int BindCurrentOwner(int id)
        {
            int prior=Interlocked.CompareExchange(ref owner,id,0);
            return prior==0?id:prior;
        }
    }
}
