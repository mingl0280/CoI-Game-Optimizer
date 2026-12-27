using System;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Console;
using Mafi.Core.Game;
using Mafi.Core.GameLoop;
using Mafi.Core.Mods;
using Mafi.Core.Prototypes;
using Mafi.Core.Simulation;

namespace CoISimProfiler;

public sealed class ProfilerMod : IMod, IDisposable
{
    public ModManifest Manifest { get; }
    public string Name => "Sim Optimizer";
    public bool IsUiOnly => false;
    public Option<IConfig> ModConfig { get; set; }
    public ModJsonConfig JsonConfig { get; }

    public ProfilerMod(ModManifest manifest)
    {
        Manifest = manifest;
        JsonConfig = new ModJsonConfig(this);
    }

    public void RegisterPrototypes(ProtoRegistrator registrator) { }
    public void RegisterDependencies(DependencyResolverBuilder builder, ProtosDb protos, bool gameWasLoaded) { }
    public void EarlyInit(DependencyResolver resolver) { }
    public void MigrateJsonConfig(VersionSlim version, Dict<string, object> values) { }

    // The live build has no console commands, sampler hooks, export
    // callbacks, file-backed experiment schedule or saved event handlers.
    private LiveSession? live;
    public void Initialize(DependencyResolver resolver,bool gameWasLoaded)
    {
        try
        {
            InitializeLive(resolver.Resolve<IGameLoopEvents>(),resolver.ResolveAll<IMod>());
            Log.Info("[CSL] Live optimizer enabled for b640, ATD="+ModCompatibility.AtdStatus);
        }
        catch(Exception ex) { Log.Info("[CSL] Live optimizer unavailable. "+ex); }
    }
    private void InitializeLive(IGameLoopEvents game,AllImplementationsOf<IMod> loaded)
    {
        var mods=new System.Collections.Generic.List<IMod>();
        foreach(var entry in loaded.Implementations) mods.Add(entry);
        live=LiveSession.Start(game,Manifest.RootDirectoryPath,mods);
    }
    public void Dispose()
    {
        live?.Dispose();
        live=null;
    }
}
