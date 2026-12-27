#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Folder,
    [string]$Atd,
    [string]$ManagedPath=$env:CAPTAIN_INDUSTRY_MANAGED_PATH
)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$module=(Resolve-Path -LiteralPath "$Folder/CoISimProfiler.dll").Path
$project=[xml](Get-Content -LiteralPath "$PSScriptRoot/../src/managed/CoISimProfiler.csproj" -Raw)
$manifest=Get-Content -LiteralPath "$Folder/manifest.json" -Raw | ConvertFrom-Json
if ($manifest.id -cne 'CoISimProfiler' -or $manifest.display_name -cne 'Sim Optimizer' -or
    $manifest.version -cne $project.Project.PropertyGroup.Version -or $manifest.min_game_version -cne '0.8.9' -or
    $manifest.primary_mod_class_name -cne 'ProfilerMod' -or $manifest.description_short.Length -gt 180 -or
    ($manifest.primary_dlls -join ',') -cne '0Harmony.dll,CoISimProfiler.dll' -or
    !$manifest.can_add_to_saved_game -or !$manifest.can_remove_from_saved_game -or
    !$manifest.non_locking_dll_load -or $manifest.mod_dependencies.Count -ne 0) {
    throw 'Check the public manifest.'
}
$cases=@('--standalone')
if ($Atd) { $cases+=(Resolve-Path -LiteralPath $Atd).Path }
$options=@('--package',$manifest.version,'--furnace','--rock','--grid-fold')
$checks=@('fm_mode=4','hold_mode=3','sc_mode=0','receipt_mode=1','du_mode=0','ob_mode=81',
    'at_mode=31','rd_mode=1','rc_mode=1','cls_mode=31','lc_mode=13','ln_mode=7','pair_mode=0',
    'af_mode=3','ridge_mode=2','vl_mode=1','an_mode=0','furnace=59','mbk_mode=31','mbk_err=0',
    'va_mode=98787','va_error=0','vo_mode=1','vj_mode=3','dur_mode=1','flw_mode=1','pfr_mode=1',
    'ta_mode=1','uph_mode=1','shl_mode=1','ap_mode=0')
$old=$env:CAPTAIN_INDUSTRY_MANAGED_PATH
try {
    $env:CAPTAIN_INDUSTRY_MANAGED_PATH=(Resolve-Path -LiteralPath $ManagedPath).Path
    dotnet build "$PSScriptRoot/LiveSmoke.csproj" -c Release -m:1 -v:q -p:AssemblySearchPath_UseCandidateAssemblyFiles=false
    foreach($case in $cases) { dotnet "$PSScriptRoot/bin/Release/net8.0/LiveSmoke.dll" $module $case @options }
    dotnet build "$PSScriptRoot/LiveSmoke.csproj" -c Release -m:1 -v:q -p:UnityTest=true -p:AssemblySearchPath_UseCandidateAssemblyFiles=false
    $options+=('--require='+($checks -join ','))
    foreach($case in $cases) { python "$PSScriptRoot/RunMono.py" $module $case @options }
} finally { $env:CAPTAIN_INDUSTRY_MANAGED_PATH=$old }
