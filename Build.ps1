#Requires -Version 7.3
[CmdletBinding()]
param(
    [string]$ManagedPath=$env:CAPTAIN_INDUSTRY_MANAGED_PATH,
    [string]$NativeDirectory,
    [string]$Atd
)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Use Windows x64 PowerShell.' }
if (!$ManagedPath) { throw 'Pass -ManagedPath pointing to Captain of Industry_Data/Managed.' }
$managed=(Resolve-Path -LiteralPath $ManagedPath).Path
foreach ($lib in 'Mafi','Mafi.Core','Mafi.Base','Mafi.Unity','UnityEngine.CoreModule') {
    if (!(Test-Path -LiteralPath "$managed/$lib.dll" -PathType Leaf)) { throw "Missing $lib.dll" }
}
$root=$PSScriptRoot
$build=Join-Path $root build
$work=Join-Path $build ([guid]::NewGuid().ToString('N'))
$stage=Join-Path $work CoISimProfiler
$dist=Join-Path $root dist
$files=@('0Harmony.dll','CoISimProfiler.dll','manifest.json','Thumbnail.png','NOTICE.txt',
    'LICENSE.txt','Harmony-LICENSE.txt','readme.txt','native/CoISimWave.dll','native/FluxLive.dll')
$release=@{
    'CoISimWave.dll'='0AD4328A6CE60F212680860ECF93C5F0471DCF36C7EBF5ED6E2C4BC753C004C2'
    'FluxLive.dll'='CC5C985C103D57DCA98DA2FF6FCA74F0269FC4C955E1D3F8F301536B1BB37ABD'
}
$null=New-Item -ItemType Directory -Path "$stage/native",$dist -Force
if ($NativeDirectory) {
    # For reproducing the public package with the exact tested pair.
    foreach ($name in $release.Keys) {
        Copy-Item -LiteralPath "$NativeDirectory/$name" -Destination "$stage/native"
        if ((Get-FileHash -LiteralPath "$stage/native/$name").Hash -ne $release[$name]) {
            throw "Unexpected release library $name"
        }
    }
} else {
    cmake -S "$root/src/native" -B "$build/native" -A x64
    cmake --build "$build/native" --config Release --parallel 1
    foreach ($name in $release.Keys) {
        Copy-Item -LiteralPath "$build/native/Release/$name" -Destination "$stage/native"
    }
}
$before=$env:CAPTAIN_INDUSTRY_MANAGED_PATH
try {
    $env:CAPTAIN_INDUSTRY_MANAGED_PATH=$managed
    dotnet build "$root/src/managed/CoISimProfiler.csproj" -c Release -m:1 -v:q -p:AssemblySearchPath_UseCandidateAssemblyFiles=false
    $bin="$root/src/managed/bin/Release/net48"
    foreach ($name in 'CoISimProfiler.dll','0Harmony.dll') { Copy-Item -LiteralPath "$bin/$name" -Destination $stage }
    if ((Get-FileHash -LiteralPath "$stage/0Harmony.dll").Hash -ne 'DDC070B57F695ECE6F92C43CF82CF4D863C69685DE96A99EBD9D2FA1D8FA7A19') {
        throw 'Unexpected Lib.Harmony binary'
    }
    foreach ($name in 'manifest.json','Thumbnail.png','NOTICE.txt','Harmony-LICENSE.txt','readme.txt') {
        Copy-Item -LiteralPath "$root/$name" -Destination $stage
    }
    Copy-Item -LiteralPath "$root/LICENSE" -Destination "$stage/LICENSE.txt"
    & "$root/tests/Check.ps1" -Folder $stage -Atd $Atd
    $version=(Get-Content -LiteralPath "$stage/manifest.json" -Raw | ConvertFrom-Json).version
    $archive="$work/SimOptimizer-$version-win-x64.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($stage,$archive,[IO.Compression.CompressionLevel]::Optimal,$true)
    $zip=[IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $expected=@($files | ForEach-Object { "CoISimProfiler/$_" })
        if (Compare-Object $expected $zip.Entries.FullName -CaseSensitive) { throw 'Wrong ZIP layout.' }
        foreach ($entry in $zip.Entries) {
            $stream=$entry.Open()
            try { $hash=(Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
            if ($hash -ne (Get-FileHash -LiteralPath "$work/$($entry.FullName)").Hash) { throw "Corrupt $($entry.FullName)" }
        }
    } finally { $zip.Dispose() }
    $published=Copy-Item -LiteralPath $archive -Destination $dist -PassThru -Force
    Get-FileHash -LiteralPath $published.FullName
} finally { $env:CAPTAIN_INDUSTRY_MANAGED_PATH=$before }
