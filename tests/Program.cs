using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities;
using Mafi.Core.GameLoop;
using Mafi.Core.Mods;

internal static class Program
{
    private static Assembly mod=null!;
    private static Type Part(string name)=>mod.GetType("CoISimProfiler."+name,true)!;
    private static object? Get(string type,string field,object? instance=null)=>
        AccessTools.Field(Part(type),field).GetValue(instance);
    private static object? Call(string cls,string name,object? instance,params object[] values)=>
        AccessTools.DeclaredMethod(Part(cls),name).Invoke(instance,values);
    private static void Other() { }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern IntPtr GetModuleHandleW(string name);
    private static string root=AppContext.BaseDirectory;
    private static string[] features=Array.Empty<string>();
    private static bool cheatLoaded,forestryLoaded;
    private static PropertyInfo? atdBinding;
    private static void AssertStandalone()
    {
        foreach(var dependency in mod.GetReferencedAssemblies())
            if(dependency.Name is "AutoTerrainDesignations" or "AutoForestryDesignations" or "Cheat++")
                throw new Exception("Hard dependency on optional assembly "+dependency.Name);
        foreach(var a in AppDomain.CurrentDomain.GetAssemblies())
            if(a.GetName().Name is "AutoTerrainDesignations" or "AutoForestryDesignations" or "Cheat++")
                throw new Exception("Optional assembly loaded in standalone process "+a.GetName().Name);
    }
    private static void AttachCheatPrefixes(Harmony cheat,string atd)
    {
        var file=Path.Combine(Path.GetDirectoryName(atd)!,"..","cheat-plus-plus","Cheat++.dll");
        if(!File.Exists(file)) return;
        var a=Assembly.LoadFrom(file);
        var hooks=a.GetType("CheatPP.CheatPPPatches",true)!;
        var day=AccessTools.DeclaredMethod(typeof(Mafi.Core.Maintenance.MaintenanceManager),"onNewDay");
        cheat.Patch(day,prefix:new HarmonyMethod(hooks,"MaintenancePrefix"));
        var targets=typeof(Mafi.Core.Terrain.TerrainManager).GetMethods(BindingFlags.Instance|BindingFlags.Public)
            .Where(m=>m.Name.StartsWith("Disrupt",StringComparison.Ordinal)).ToArray();
        if(!targets.Any(m=>m.Name=="Disrupt")) throw new Exception("Missing terrain targets");
        foreach(var target in targets)
            cheat.Patch(target,prefix:new HarmonyMethod(hooks,"DisruptExactlyPrefix"));
        cheatLoaded=true;
        Console.WriteLine("Attached maintenance and "+targets.Length+" terrain prefixes "+a.ManifestModule.ModuleVersionId);
    }
    private static IMod[] World(IMod[] mods,IMod profiler,bool reverse)
    {
        var world=mods.Concat(new[]{profiler});
        if(cheatLoaded) world=world.Append(Instance(Part("ProfilerMod"),"cheat-plus-plus"));
        if(forestryLoaded) world=world.Append(Instance(Part("ProfilerMod"),"AutoForestryDesignations"));
        return (reverse?world.Reverse():world).ToArray();
    }
    private static IGameLoopEvents NewGame()=>(IGameLoopEvents)Activator.CreateInstance(
        typeof(IGameLoopEvents).Assembly.GetType("Mafi.Core.GameLoop.GameLoopEvents",true)!,true)!;
    private static IMod Instance(Type t,string id)
    {
        // Deliberately do not initialize ATD, read JSON, build a map or
        // construct a Unity scene. Only its actual module and id are needed.
#if NETFRAMEWORK
        var m=(IMod)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(t);
#else
        var m=(IMod)RuntimeHelpers.GetUninitializedObject(t);
#endif
        var manifest=ModManifest.CreateEmpty(id);
        AccessTools.Field(typeof(ModManifest),"RootDirectoryPath").SetValue(manifest,root);
        AccessTools.Field(t,"<Manifest>k__BackingField").SetValue(m,manifest);
        return m;
    }
    private static int Patches()=>Harmony.GetAllPatchedMethods().Count(m=>
        Harmony.GetPatchInfo(m)?.Owners.Any(x=>x.StartsWith("coisimlab.",StringComparison.OrdinalIgnoreCase))==true);
    private static void Empty()
    {
        if(atdBinding?.GetValue(null)!=null || Get("LiveSession","active")!=null || (bool)Get("LiveSession","cleanupFailed")! || Patches()!=0 ||
           GetModuleHandleW("CoISimWave.dll")!=IntPtr.Zero ||
           !string.IsNullOrEmpty((string?)Get("UnifiedDispatch","ModPath")) ||
           !string.IsNullOrEmpty((string?)Get("ResidentPlan","ModPath")))
            throw new Exception("Leaked world state. Patches remaining "+Patches());
    }
    private static void Reject(IGameLoopEvents game,string path,IMod[] mods,Type expected,string reason)
    {
        try { Call("LiveSession","Start",null,game,path,mods); throw new Exception("Accepted "+reason); }
        catch(TargetInvocationException e) when(e.InnerException?.GetType()==expected)
        {
            Console.WriteLine("PASS rejected "+reason+" "+e.InnerException!.Message);
        }
    }
    private static void Stop(IGameLoopEvents game)=>
        AccessTools.DeclaredMethod(game.GetType(),"InvokeTerminate").Invoke(game,null);
    private static void Case(IMod[] mods,bool load,string scenario,Assembly? expected=null,bool conflict=false)
    {
        var game=NewGame();
        var profiler=Instance(Part("ProfilerMod"),"CoISimProfiler");
        // A complete game resolver and JSON configuration require the
        // running game. Exercise the release entry immediately after DI.
        var loaded=AccessTools.Constructor(typeof(AllImplementationsOf<IMod>),new[]{typeof(IMod[])})
            .Invoke(new object[]{World(mods,profiler,load)});
        Call("ProfilerMod","InitializeLive",profiler,game,loaded);
        try
        {
            var current=Get("LiveSession","active")??throw new Exception("Live session did not start");
            if(Patches()<12) throw new Exception("Incomplete installation");
            Reject(game,root,mods,typeof(InvalidOperationException),"overlapping world");
            if(!ReferenceEquals(current,Get("LiveSession","active"))) throw new Exception("World replaced");
            if(atdBinding!=null)
            {
                if(!ReferenceEquals(expected,atdBinding.GetValue(null))) throw new Exception("ATD binding mismatch "+scenario);
                var mine=Harmony.GetAllPatchedMethods().Where(m=>m.Module.Assembly.GetName().Name=="AutoTerrainDesignations" &&
                    Harmony.GetPatchInfo(m)?.Owners.Any(x=>x.StartsWith("coisimlab.",StringComparison.OrdinalIgnoreCase))==true).ToArray();
                if(expected==null && mine.Length!=0) throw new Exception("Patched inactive ATD "+scenario);
                if(expected!=null && !(mine.Any(m=>m.Name=="SyncActiveDumpingDemand") && mine.Any(m=>m.Name=="RequestTruck")))
                    throw new Exception("Incomplete ATD adapter "+scenario);
            }
            var wave=Get("LiveSession","wave",current)!;
            if((string?)Get("WaveExperiment","Order",wave)!="A") throw new Exception("Wrong fixed mode");
            Exception? error=null;
            Call("WaveExperiment","BindServices",null);
            var worker=new Thread(()=>{
                try
                {
                    Call("WaveExperiment","BindServices",null);
                    Call("WaveExperiment","BindServices",null);
                    if(!(bool)Get("WaveExperiment","bound")!) throw new Exception("No service binding");
                    if((int)Get("WaveExperiment","boundThread")! != Environment.CurrentManagedThreadId)
                        throw new Exception("Service binding did not follow the simulation thread");
                    if(mod.GetType("CoISimProfiler.PathRun")!=null &&
                        (int)Get("PathRun","thread")! != Environment.CurrentManagedThreadId)
                        throw new Exception("PathRun did not follow the simulation thread");
                }
                catch(Exception ex){ error=ex; }
            });
            worker.Start(); worker.Join();
            if(error!=null) throw error;
            var report=(string)Call("WaveExperiment","Report",wave)!;
            foreach(var key in new[]{"wave=0","build=640","fixed=1","bound=1","control=0","slv_mode=7",
                "dd_period=1","dd_visuals=0","fc_flags=0","ct_mode=0","sr_mode=0"})
                if(!report.Split(' ').Contains(key)) throw new Exception("Missing "+key);
            if(Harmony.GetAllPatchedMethods().Any(m=>Harmony.GetPatchInfo(m)?.Owners.Contains("coisimlab.pulse.boundary")==true))
                throw new Exception("Display snapshot throttling installed");
            if(features.Contains("--package"))
            {
                string[] fields=report.Split(' ');
                if(atdBinding!=null)
                {
                    string[] mining=expected==null
                        ? new[]{"mine=0","tower=0","md_mode=12","mg_mode=0","mr_mode=0","mf_mode=3"}
                        : new[]{"mine=1","tower=1","md_mode=15","mg_mode=1","mr_mode=2","mf_mode=3"};
                    foreach(var key in mining)
                        if(!fields.Contains(key)) throw new Exception("Missing "+key+" in "+scenario);
                }
                if(cheatLoaded && !fields.Contains("dl_cheat=1")) throw new Exception("Missing maintenance prefix");
                if(features.Contains("--grid-fold") && !fields.Contains("gf_mode=1")) throw new Exception("GridFold inactive");
                if(features.Contains("--furnace") && !fields.Any(s=>s.StartsWith("dev_mode="))) throw new Exception("No device schedule");
                if(features.Contains("--rock") && !fields.Any(s=>s.StartsWith("hs_mode="))) throw new Exception("No height services");
                if(conflict)
                {
                    foreach(var key in new[]{"dl_on=0","dl_cheat=0","fm_mode=2","ridge_mode=0"})
                        if(!fields.Contains(key)) throw new Exception("Third-party fallback missing "+key);
                }
                else foreach(var want in features.Where(f=>f.StartsWith("--require=")))
                    foreach(var field in want.Substring(10).Split(','))
                    {
                        var required=field=="af_mode=3" && !forestryLoaded && atdBinding!=null ? "af_mode=0" : field;
                        if(!fields.Contains(required)) throw new Exception("Wrong live selection "+required+" in "+scenario);
                    }
            }
            int count=Patches();
            if(!load) ((IDisposable)profiler).Dispose();
            Stop(game);
            ((IDisposable)profiler).Dispose();
            ((IDisposable)profiler).Dispose();
            Empty();
            Reject(game,root,mods,typeof(InvalidOperationException),"terminated game");
            Console.WriteLine($"PASS terminateFirst={load} patched={count} remaining={Patches()} scenario={scenario}");
        }
        finally { ((IDisposable)profiler).Dispose(); }
        Empty();
    }

    public static int Main(string[] args)
    {
        string managed=Environment.GetEnvironmentVariable("CAPTAIN_INDUSTRY_MANAGED_PATH")!;
        AppDomain.CurrentDomain.AssemblyResolve+=(_,e)=>{
            string file=Path.Combine(managed,new AssemblyName(e.Name).Name+".dll");
            return File.Exists(file)?Assembly.LoadFrom(file):null;
        };
        try
        {
            features=args.Skip(2).ToArray();
            if(features.Contains("--package"))
            {
                root=Path.GetDirectoryName(Path.GetFullPath(args[0]))!;
#if !NETFRAMEWORK
                ReleaseAudit.Verify(args[0],args[3],features);
#endif
            }
            Assembly.Load("Mafi.Unity");
            Assembly.LoadFrom(Path.Combine(managed,"Mafi.Base.dll"));
            mod=Assembly.LoadFrom(args[0]);
            atdBinding=mod.GetType("CoISimProfiler.ModCompatibility")?.GetProperty("Atd",
                BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic);
            bool standalone=args[1]=="--standalone";
            if(standalone && atdBinding==null) throw new Exception("Missing optional compatibility layer");
            if(standalone) AssertStandalone();
            var assembly=standalone ? null : Assembly.LoadFrom(args[1]);
            var world=assembly==null ? Array.Empty<IMod>() : new[]{
                Instance(assembly.GetType("AutoTerrainDesignations.AutoTerrainDesignationsMod",true)!,"AutoTerrainDesignations")};
            bool known=assembly!=null && (atdBinding==null ||
                (bool)Call("AtdBuild","Known",null,assembly.ManifestModule.ModuleVersionId)!);
            if(known && mod.GetType("CoISimProfiler.AtdBuild")?.GetMethod("TowerToken",BindingFlags.Static|BindingFlags.NonPublic)!=null)
            {
                var module=assembly!.ManifestModule;
                if((bool)Call("AtdBuild","Known",null,Guid.Empty)!) throw new Exception("Accepted unknown ATD");
                foreach(var (field,method,length) in new[]{
                    ("TowerToken","SyncActiveDumpingDemand",842),
                    ("InputToken","InputIsTruckAllowedPostfix",14),
                    ("SorterToken","CompareOreSorterMatchingEntity",342)})
                {
                    int token=(int)Call("AtdBuild",field,null,module.ModuleVersionId)!;
                    var target=module.ResolveMethod(token);
                    if(target?.Name!=method || target.GetMethodBody()?.GetILAsByteArray()?.Length!=length)
                        throw new Exception("Wrong ATD binding "+method);
                }
                Console.WriteLine("PASS ATD tower, input and sorter "+module.ModuleVersionId);
            }
            if(mod.GetType("CoISimProfiler.ProfilerCommands")!=null || mod.GetType("CoISimProfiler.SnapshotCommands")!=null)
                throw new Exception("Console commands present");
            var game=NewGame();
            if(atdBinding==null)
            {
                Reject(game,root,Array.Empty<IMod>(),typeof(NotSupportedException),"inactive ATD despite assembly");
                Reject(game,root,world.Concat(world).ToArray(),typeof(NotSupportedException),"duplicate ATD");
            }
            Reject(game,Path.Combine(root,"missing"),world,typeof(FileNotFoundException),"incomplete package");
            Empty();
            var outside=new Harmony("third.party.fixture");
            try
            {
                var target=AccessTools.Method("Mafi.Unity.Factory.Transports.InstancedChunkBasedTransportsRenderer:updateSimEnd");
                outside.Patch(target,prefix:new HarmonyMethod(typeof(Program),nameof(Other)));
                Reject(game,root,world,typeof(NotSupportedException),"cell conflict");
                Empty();
                if(!outside.GetPatchedMethods().Contains(target)) throw new Exception("Foreign patch removed");
                Stop(game);
                Empty();
            }
            finally { outside.UnpatchAll(outside.Id); }
            try
            {
                var target=AccessTools.Method("Mafi.Core.PathFinding.VehiclePathFindingManager:startTask");
                outside.Patch(target,prefix:new HarmonyMethod(typeof(Program),nameof(Other)));
                var partialGame=NewGame();
                Reject(partialGame,root,world,typeof(NotSupportedException),"partially installed graph");
                Empty();
                if(!outside.GetPatchedMethods().Contains(target)) throw new Exception("Graph observer removed");
                Stop(partialGame);
                Empty();
            }
            finally { outside.UnpatchAll(outside.Id); }
            if(assembly==null)
            {
                Case(world,true,"standalone");
                Case(world,false,"standalone");
                var unknown=Instance(Part("ProfilerMod"),"AutoTerrainDesignations");
                Case(new[]{unknown},false,"unsupported-atd");
                if(mod.GetType("CoISimProfiler.PathRun")!=null)
                {
                    var hooks=new[]{
                        AccessTools.DeclaredMethod(typeof(Mafi.Core.Vehicles.Excavators.Excavator),"SkipNoMovementMonitoring"),
                        AccessTools.DeclaredMethod(typeof(Mafi.Core.Terrain.TerrainManager),"Disrupt"),
                        AccessTools.DeclaredMethod(typeof(Mafi.Core.Maintenance.MaintenanceManager),"onNewDay")};
                    try
                    {
                        foreach(var hook in hooks)
                            outside.Patch(hook,prefix:new HarmonyMethod(typeof(Program),nameof(Other)));
                        Case(new[]{unknown},true,"foreign-prefixes",conflict:true);
                        if(!hooks.All(m=>outside.GetPatchedMethods().Contains(m)))
                            throw new Exception("Lost foreign prefix");
                    }
                    finally { outside.UnpatchAll(outside.Id); }
                }
                AssertStandalone();
                Console.WriteLine("PASS standalone process loaded no ATD, AFD or Cheat++");
                return 0;
            }
            if(atdBinding!=null)
            {
                Case(Array.Empty<IMod>(),true,"loaded-inactive-atd");
                Case(world.Concat(world).ToArray(),false,"duplicate-atd");
                if(!known)
                {
                    Case(world,true,"unrecognized-installed-atd");
                    return 0;
                }
                var tower=AccessTools.DeclaredMethod(assembly.GetType("AutoTerrainDesignations.AutoDepthDesignation",true)!,
                    "SyncActiveDumpingDemand");
                try
                {
                    outside.Patch(tower,prefix:new HarmonyMethod(typeof(Program),nameof(Other)));
                    Case(world,true,"atd-rollback");
                    if(!outside.GetPatchedMethods().Contains(tower)) throw new Exception("Lost tower prefix");
                }
                finally { outside.UnpatchAll(outside.Id); }
            }
            if(mod.GetType("CoISimProfiler.ForestClaims")!=null)
            {
                string afd=Path.Combine(Path.GetDirectoryName(args[1])!,"..","AutoForestryDesignations","AutoForestryDesignations.dll");
                if(File.Exists(afd)) Assembly.LoadFrom(afd);
            }
            var cheat=new Harmony("com.cheat-plus-plus.mod");
            try
            {
                if(mod.GetType("CoISimProfiler.AtdBuild")?.GetMethod("TowerToken",BindingFlags.Static|BindingFlags.NonPublic)!=null)
                    AttachCheatPrefixes(cheat,args[1]);
                if(atdBinding!=null && cheatLoaded)
                    Case(Array.Empty<IMod>(),false,"cheat-without-atd");
                var mine=assembly.GetType("AutoTerrainDesignations.AutoDepthDesignation+DefaultMinePatches",true)!;
                var target=AccessTools.DeclaredMethod(typeof(Mafi.Core.Vehicles.Excavators.Excavator),"SkipNoMovementMonitoring");
                outside.Patch(target,postfix:new HarmonyMethod(mine,"WaitingMonitoringPostfix"));
                if(mod.GetType("CoISimProfiler.ForestClaims")!=null &&
                    AccessTools.TypeByName("AutoForestryDesignations.AutoForestryDesignation") is Type forestry &&
                    forestry.Module.ModuleVersionId==new Guid("8c2c8a25-e587-4e12-8cf5-2a764dde3c06"))
                {
                    forestryLoaded=true;
                    outside.Patch(AccessTools.DeclaredMethod(typeof(Mafi.Core.Buildings.Forestry.ForestryTower),"FindClosestTreeForHarvestFor"),
                        postfix:new HarmonyMethod(forestry,"FilterGloballyClaimedHarvestPostfix"));
                }
                Case(world,true,"supported-atd",assembly);
                Case(world,false,"supported-atd",assembly);
                if(!outside.GetPatchedMethods().Contains(target)) throw new Exception("ATD monitor removed");
                if(cheatLoaded && !cheat.GetPatchedMethods().Any(m=>m.Name=="onNewDay"))
                    throw new Exception("Maintenance prefix removed");
            }
            finally { cheat.UnpatchAll(cheat.Id); outside.UnpatchAll(outside.Id); }
            if(atdBinding!=null)
            {
                cheatLoaded=forestryLoaded=false;
                Case(world,false,"atd-only",assembly);
                Case(Array.Empty<IMod>(),true,"standalone-after-atd");
            }
            return 0;
        }
        catch(Exception e){ Console.Error.WriteLine(e); return 1; }
    }
}
