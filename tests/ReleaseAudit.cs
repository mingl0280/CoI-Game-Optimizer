using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

internal static class ReleaseAudit
{
    // Inspect the actual package image before running any of its code.
    // Build properties alone cannot prove that a lab build was not staged.
    internal static void Verify(string dll,string version,string[] features)
    {
        string path=Path.GetDirectoryName(Path.GetFullPath(dll))!;
        var expected=Version.Parse(version+".0");
        var asm=AssemblyName.GetAssemblyName(dll);
        if(asm.Name!="CoISimProfiler" || asm.Version!=expected) throw new InvalidDataException("Wrong live assembly identity");
        var harmony=AssemblyName.GetAssemblyName(Path.Combine(path,"0Harmony.dll"));
        if(harmony.Name!="0Harmony" || harmony.Version!=new Version(2,4,3,0)) throw new InvalidDataException("Unexpected Harmony");
        foreach(string name in new[]{"CoISimWave","FluxLive"})
        {
            using var binary=File.OpenRead(Path.Combine(path,"native",name+".dll"));
            using var image=new PEReader(binary);
            if(image.HasMetadata || image.PEHeaders.CoffHeader.Machine!=Machine.Amd64 || !image.PEHeaders.IsDll)
                throw new InvalidDataException("Expected a native x64 DLL "+name);
        }
        using var stream=File.OpenRead(dll);
        using var pe=new PEReader(stream);
        var md=pe.GetMetadataReader();
        if(md.ManifestResources.Count!=0 || pe.PEHeaders.CorHeader!.EntryPointTokenOrRelativeVirtualAddress!=0)
            throw new InvalidDataException("Release includes resources or an entry point");
        var types=new HashSet<string>(md.TypeDefinitions.Select(x=>md.GetString(md.GetTypeDefinition(x).Name)),StringComparer.Ordinal);
        foreach(var name in new[]{"LiveSession","ProfilerMod","WaveExperiment","WaveGrid"})
            if(!types.Contains(name)) throw new InvalidDataException("No fixed release class "+name);
        foreach(var name in new[]{"ProfilerCommands","SnapshotCommands","BatchTiming","Trial","CoreExport","CoreExperiment","EntityCore",
            "SweepCheck","UnifiedCapture","UnifiedExperiment","UnifiedTrace","UnifiedInventory","NativeState","UnifiedNative",
            "HeatFrames","HeatProbe","DispatchProbe","FleetProbe","CallbackTimes","Sampler","SimEvents","ParallelPorts","MachineChecks",
            "JobProbe","SimulationProbe"})
            if(types.Contains(name)) throw new InvalidDataException("Laboratory code in package "+name);
        foreach(var def in md.TypeDefinitions.Select(md.GetTypeDefinition))
        {
            var name=md.GetString(def.Name);
            if(name is not ("PulseSurvey" or "WaveExperiment")) continue;
            foreach(var method in def.GetMethods().Select(md.GetMethodDefinition))
                if(md.GetString(method.Name) is "Arm" or "CheckInventory" or "Extended" or "Check")
                    throw new InvalidDataException("Laboratory mode in "+name);
        }
        // FluxInline.Program is a nested route descriptor.
        if(md.TypeDefinitions.Select(md.GetTypeDefinition).Any(t=>!t.IsNested && md.GetString(t.Name)=="Program"))
            throw new InvalidDataException("Standalone runner in package");
        foreach(var (flag,type) in new[]{("--furnace","DeviceSchedule"),("--rock","HeightServices"),("--grid-fold","FoldPlan")})
            if(features.Contains(flag)!=types.Contains(type)) throw new InvalidDataException("Feature mismatch "+flag);
        foreach(var handle in md.TypeReferences)
        {
            var info=md.GetTypeReference(handle);
            var ns=md.GetString(info.Namespace);
            var type=md.GetString(info.Name);
            if(ns.StartsWith("Mafi.Core.SaveGame",StringComparison.Ordinal) || ns.StartsWith("Mafi.Core.Console",StringComparison.Ordinal) ||
               type is "StreamWriter" or "FileStream" or "FileInfo" or "DirectoryInfo" or "Process" or "ProcessStartInfo" or
                       "HttpClient" or "WebClient" or "ISaveManager" or "ConsoleCommandAttribute" or "IGameBuilder")
                throw new InvalidDataException("Unexpected release automation dependency "+ns+"."+type);
        }
        foreach(var handle in md.MemberReferences)
        {
            var info=md.GetMemberReference(handle);
            if(info.Parent.Kind!=HandleKind.TypeReference) continue;
            var type=md.GetTypeReference((TypeReferenceHandle)info.Parent);
            var t=md.GetString(type.Name);
            var member=md.GetString(info.Name);
            if((t is "Directory" or "File") && member!="Exists" ||
                member is "GetManifestResourceStream" or "LoadGame" or "SaveGame" or "StartNewGame" or "SetGameSpeed" or "set_timeScale")
                throw new InvalidDataException("Unexpected release member "+t+"."+member);
        }
        foreach(var handle in md.MethodDefinitions)
        {
            var method=md.GetMethodDefinition(handle);
            if((method.Attributes&MethodAttributes.PinvokeImpl)==0) continue;
            var imp=method.GetImport();
            string native=md.GetString(md.GetModuleReference(imp.Module).Name);
            if(!string.Equals(native,"kernel32.dll",StringComparison.OrdinalIgnoreCase) ||
               md.GetString(imp.Name) is not ("LoadLibraryExW" or "FreeLibrary" or "GetProcAddress"))
                throw new InvalidDataException("Unexpected native entry point "+native+"!"+md.GetString(imp.Name));
        }
        Console.WriteLine("PASS package identity "+asm.Version+", two native x64 libraries, no laboratory resources, automation, save or export entry points");
    }
}
