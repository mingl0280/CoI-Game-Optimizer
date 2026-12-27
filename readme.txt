SIM OPTIMIZER 0.1.0  /  BETA  /  WINDOWS x64
For Captain of Industry 0.8.9 build 640 only

1. Back up your save and fully exit the game.
2. Extract the CoISimProfiler folder to
   %APPDATA%\Captain of Industry\Mods\
   Check that Mods\CoISimProfiler\manifest.json exists. Keep only one
   copy of the mod installed.
3. Enable Sim Optimizer in Mods & DLCs on the load screen. Load a copy
   of your save. Keep the other mods your save normally uses enabled.
4. In the latest log under %APPDATA%\Captain of Industry\Logs look for
   "[CSL] Live optimizer enabled for b640". "ATD=inactive" is normal
   when Auto Terrain Designations is disabled.

If you see "Live optimizer unavailable", check the game build, other
patches and the Windows x64 Microsoft Visual C++ v14 runtime. Include
the relevant [CSL] log lines in bug reports. Remove personal paths first.

This mod uses Harmony, reflection, generated code and two native DLLs.
It does not promise a specific frame rate. For display stutter or a
simulation problem, disable the mod and compare the same save and speed.
Fully exit before replacing or removing files, including after an update
through the game browser. Native libraries can remain loaded until exit.

The technical mod ID is CoISimProfiler. This mod adds no saved content.
See NOTICE.txt, LICENSE.txt and Harmony-LICENSE.txt for licensing.
