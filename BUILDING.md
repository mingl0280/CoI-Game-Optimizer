# Build and test on Windows x64

The public tree contains the fixed b640 configuration. The game, its assemblies, third-party mod DLLs, save files and private benchmark inputs are excluded. Build against a local installation.

## Requirements

- Captain of Industry 0.8.9 build 640 with its original Managed and MonoBleedingEdge directories
- PowerShell 7.3 or newer, x64 Python 3.10 or newer, .NET 8 runtime and a .NET SDK supporting .NET Framework 4.8 and current C# syntax. The release was built with .NET SDK 10.
- The .NET Framework 4.8 targeting pack, or access to its reference assemblies via NuGet. NuGet restores Lib.Harmony 2.4.3.
- For a native source build, install Visual Studio with Desktop development with C++, a Windows SDK, OpenMP and CMake. The tested toolchain uses Visual Studio 2026 and CMake 4.5. Keep the checkout path short on Windows.

## Build from source

Set `CAPTAIN_INDUSTRY_MANAGED_PATH` to the absolute path of the game's `Captain of Industry_Data\Managed` directory. From the repository root run the following in PowerShell.

```powershell
./Build.ps1
```

The script compiles both native libraries, builds the managed patch assembly, stages the allowlisted files under `build/`, runs the tests, then checks the ZIP inventory and each entry against the staged file. The result is `dist/SimOptimizer-0.1.0-win-x64.zip`. The script does not install the mod or launch the game.

To reuse the exact native libraries from this release, extract the published ZIP into a separate directory and pass the path to its `CoISimProfiler/native` folder. Both hashes are checked before use.

```powershell
./Build.ps1 -NativeDirectory 'D:\release\CoISimProfiler\native'
```

Compiler and linker versions, timestamps and ZIP metadata can change hashes on a local rebuild. Use a release checksum only for the published file.

## Offline compatibility tests

The default tests use a process without third-party mods. To run the optional integration cases, pass a trusted local ATD DLL. If present, the harness also reads Cheat++ and Auto Forestry Designations from sibling mod folders. It loads real managed code into the test process.

```powershell
$mods = Join-Path $env:APPDATA 'Captain of Industry/Mods'
$atd = Join-Path $mods 'AutoTerrainDesignations/AutoTerrainDesignations.dll'
./Build.ps1 -Atd $atd
```

To retest an extracted release separately, run the following command. You can also pass `-Atd $atd` here.

```powershell
./tests/Check.ps1 -Folder 'D:\release\CoISimProfiler'
```

The .NET 8 harness checks assembly identity, package features, native architecture, unwanted entry points and world lifetimes. A second harness runs on the game's Mono runtime. Both check service binding, independent startup, missing files, conflicts, unloading and cleanup. Integration cases also exercise ATD rollback and switching between mod lists.

This harness does not create a Unity scene. Outside Unity, Mono may warn about the unbound `UnityEngine.Bounds::Internal_SqrDistance` internal call and print a runtime mismatch message. Check process exit codes, all expected PASS lines and zero residual hooks. These checks do not test rendering, game saves or in-game performance.

## Source map

| Path | Purpose |
| --- | --- |
| `src/managed/Profiler` | Mod entry point, session lifetime, compatibility checks and scheduling |
| `src/managed` | Fixed production C# code. Some directories retain historical test names because they contain the runtime implementations. |
| `src/native` | Native simulation kernels and their exact build switches |
| `tests` | Offline verification and Unity Mono host |
| `manifest.json`, `Thumbnail.png` | Public metadata and icon |
