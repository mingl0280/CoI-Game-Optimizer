using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Mafi.Core.Mods;
using Mafi.Core.Terrain;

namespace CoISimProfiler;

// Mod assemblies can outlive a world. Bind only to unique instances in the
// current resolver and never load a mod by probing its name or disk location.
internal static class ModCompatibility
{
    private const string AtdId="AutoTerrainDesignations";
    private static readonly HashSet<string> active=new HashSet<string>(StringComparer.Ordinal);
    private static readonly Harmony hooks=new Harmony("coisimlab.compat.atd");
    private static bool attached;
    internal static Assembly? Atd {get;private set;}
    internal static string AtdStatus {get;private set;}="inactive";
    internal static bool Tracks {get;private set;}
    internal static bool Active(string id)=>active.Contains(id);

    internal static void Begin(IEnumerable<IMod> mods)
    {
        var ambiguous=new HashSet<string>(StringComparer.Ordinal);
        Type? atd=null;
        foreach(var mod in mods)
        {
            string id=mod.Manifest.Id;
            if(!active.Add(id)) ambiguous.Add(id);
            if(id==AtdId) atd=mod.GetType();
        }
        active.ExceptWith(ambiguous);
        Tracks=FleetPatchGuard.PermitsDisrupt(AccessTools.DeclaredMethod(typeof(TerrainManager),"Disrupt"));
        if(atd==null) return;
        if(!Active(AtdId)) { AtdStatus="duplicate"; return; }
        if(atd.FullName!="AutoTerrainDesignations.AutoTerrainDesignationsMod" ||
           atd.Assembly.GetName().Name!=AtdId || !AtdBuild.Known(atd.Module.ModuleVersionId))
        {
            AtdStatus="unsupported";
            return;
        }
        foreach(var assembly in AppDomain.CurrentDomain.GetAssemblies())
            if(!assembly.IsDynamic && assembly.GetName().Name==AtdId && !ReferenceEquals(assembly,atd.Assembly))
            {
                AtdStatus="ambiguous";
                return;
            }
        Atd=atd.Assembly;
    }

    internal static void InstallAtd()
    {
        if(Atd==null) return;
        attached=true;
        try
        {
            MineOpt.Install(hooks,Atd);
            FleetIndex.Install(hooks,Atd);
            TowerIndex.Install(hooks,Atd);
            MineDispatch.InstallAtd(hooks);
            MineGround.Install(hooks);
            MineRank.Install(hooks);
            AtdStatus="enabled";
        }
        catch(Exception ex)
        {
            // A failed rollback must escape to LiveSession's full cleanup.
            DetachAtd();
            AtdStatus="skipped ("+ex.Message+")";
        }
    }

    private static void DetachAtd()
    {
        Atd=null;
        if(!attached) return;
        hooks.UnpatchAll(hooks.Id);
        MineRank.Reset();
        MineGround.Reset();
        MineDispatch.ResetAtd();
        TowerIndex.Select(false);
        FleetIndex.Reset();
        attached=false;
    }

    internal static void Reset()
    {
        try { DetachAtd(); }
        finally
        {
            Tracks=false;
            active.Clear();
            AtdStatus="inactive";
        }
    }
}
