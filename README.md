<img align="right" src="Thumbnail.png" width="104" height="104" alt="">

# Sim Optimizer

**0.1.0 beta** · Windows x64 · Captain of Industry 0.8.9 build 640

[简体中文](README.zh-CN.md) · [Build and test](BUILDING.md) · [Release notes](CHANGELOG.md)

Sim Optimizer reduces repeated simulation work in large factories. It batches machine updates, coordinates power and product transfers, and reuses transport state across ticks. The vehicle optimizations keep the game's pathfinding order and search budget. At 3× speed the mod still refreshes vehicle positions and factory animations on each display update.

The effect depends on the factory and the hardware. The mod targets simulation time. It cannot guarantee a specific frame rate or tick time.

## Install

1. Back up your save and exit the game completely.
2. Download **SimOptimizer-0.1.0-win-x64.zip** from Releases. The automatically generated source archives are for developers.
3. Extract the ZIP into `%APPDATA%\Captain of Industry\Mods\`. You should have `Mods\CoISimProfiler\manifest.json`. Keep only one copy, including any installation managed by the in-game browser.
4. Open **Load → Mods & DLCs**, enable **Sim Optimizer**, and test on a copy of your save. Keep the other mods your save uses.

To disable, uncheck the mod on the load screen. It adds no saved entities. Fully exit before updating or removing files because Windows can keep the native libraries loaded until the game closes.

## Compatibility

| Component | Behavior |
| --- | --- |
| Base game | The optimizer checks the exact game assemblies at startup. Other builds can leave it inactive. |
| Windows runtime | The native libraries require Windows x64 with the [Microsoft Visual C++ v14 x64 runtime](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist). |
| Auto Terrain Designations | Optional. Recognizes specific 0.15.6, 0.15.7 and 0.15.8 builds. Unsupported or conflicting ATD hooks are skipped. |
| Cheat++ and Auto Forestry Designations | Optional. Integration depends on the exact patches found in the current world. |
| Other mods | Conflicts on core game methods can disable the optimizer. Check the log after changing the mod list. |

Open the latest file under `%APPDATA%\Captain of Industry\Logs`. Look for `[CSL] Live optimizer enabled for b640`. An `ATD=inactive` suffix is expected without ATD. If startup fails, look for `[CSL] Live optimizer unavailable`.

For a bug report, include the exact game build, mod versions, simulation speed, reproduction steps and relevant log lines with personal paths removed. For a slowdown, compare the same save, camera position and simulation speed with the mod on and off.

## What runs

The managed module uses Harmony 2.4.3, reflection and runtime-generated code to patch game methods. It loads the bundled `native/FluxLive.dll` and `native/CoISimWave.dll` for simulation work. The release has no telemetry, save exporter or automated game controls. The offline tests run separately and do not load a save.

## Rights and attribution

This is an unofficial, free mod. [MITNC-1.0](LICENSE) applies only to CoISimLab's original contributions. All MaFi Games materials are expressly excluded. Harmony retains its [MIT license](Harmony-LICENSE.txt). See [NOTICE.txt](NOTICE.txt) and the [official modding policy](https://coigame.com/Legal/Modding-Policy).

This Mod includes short excerpts or references to Captain of Industry Game Code. Any such Game Code is © MaFi Games and is used only under the Captain of Industry Modding Policy.
