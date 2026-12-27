using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Mafi;
using Mafi.Core.GameLoop;
using Mafi.Core.Mods;
using Mafi.Core.Simulation;
using Mafi.Unity;

namespace CoISimProfiler;

// The game can keep assemblies loaded while switching worlds. Check the
// active world's mod instances and hold no world state beyond Terminate.
// GameRunner joins its background runner before emitting this event.
internal sealed class LiveSession : IDisposable
{
    private static readonly object gate=new object();
    private static LiveSession? active;
    private static bool cleanupFailed;
    private readonly Harmony batches=new Harmony("coisimlab.live.batches");
    private readonly Harmony cells=new Harmony("coisimlab.live.cells");
    private IGameLoopEvents? events;
    private WaveExperiment? wave;
    private bool subscribed;
    private string savedPath="",savedResident="";
    private LiveSession() { }

    private static void RequireVersion()
    {
        if(IntPtr.Size!=8 || Environment.OSVersion.Platform!=PlatformID.Win32NT ||
           typeof(SimLoopEvents).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           !CellOpt.Supported(typeof(IMain).Module.ModuleVersionId,typeof(SimLoopEvents).Module.ModuleVersionId,
               typeof(Fix32).Module.ModuleVersionId))
            throw new NotSupportedException("Requires b640 on Windows x64");
        bool foundBase=false;
        foreach(var a in AppDomain.CurrentDomain.GetAssemblies())
        {
            if(a.IsDynamic) continue;
            switch(a.GetName().Name)
            {
                case "Mafi.Base":
                    if(foundBase || a.ManifestModule.ModuleVersionId!=new Guid("937064c5-cd18-4a6c-a614-ea9432417bbb"))
                        throw new NotSupportedException("Unknown base game module");
                    foundBase=true;
                    break;
            }
        }
        if(!foundBase) throw new NotSupportedException("Missing Mafi.Base");
    }

    internal static LiveSession Start(IGameLoopEvents game,string root,IEnumerable<IMod> mods)
    {
        lock(gate)
        {
            if(active!=null || cleanupFailed || game.IsTerminated)
                throw new InvalidOperationException("A previous session has not terminated cleanly");
            RequireVersion();
            if(string.IsNullOrWhiteSpace(root) || !Path.IsPathRooted(root))
                throw new ArgumentException("Missing mod directory");
            root=Path.GetFullPath(root);
            foreach(string name in new[]{"FluxLive.dll","CoISimWave.dll"})
                if(!File.Exists(Path.Combine(root,"native",name))) throw new FileNotFoundException("Missing native module",name);
            var session=new LiveSession
            {
                events=game,
                savedPath=UnifiedDispatch.ModPath,
                savedResident=ResidentPlan.ModPath
            };
            active=session;
            try
            {
                ModCompatibility.Begin(mods);
                game.Terminate.AddNonSaveable(session,session.Dispose);
                session.subscribed=true;
                UnifiedDispatch.ModPath=root;
                ResidentPlan.ModPath=root;
                BatchOpt.Install(session.batches);
                CellOpt.Install(session.cells);
                session.wave=new WaveExperiment();
                session.wave.StartLive();
                return session;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }
    }

    private static void Release(Action cleanup)
    {
        try { cleanup(); }
        catch(Exception ex)
        {
            cleanupFailed=true;
            try { Log.Info("[CSL] Live cleanup failed, restart required. "+ex); }
            catch { }
        }
    }
    public void Dispose()
    {
        lock(gate)
        {
            if(!ReferenceEquals(active,this)) return;
            active=null;
            var source=events;
            events=null;
            if(subscribed && source!=null) Release(()=>source.Terminate.RemoveNonSaveable(this,Dispose));
            subscribed=false;
            var instance=wave;
            wave=null;
            Release(ModCompatibility.Reset);
            if(instance!=null) Release(instance.StopLive);
            Release(()=>cells.UnpatchAll(cells.Id));
            Release(()=>batches.UnpatchAll(batches.Id));
            UnifiedDispatch.ModPath=savedPath;
            ResidentPlan.ModPath=savedResident;
        }
    }
}
