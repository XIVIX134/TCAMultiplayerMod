[CmdletBinding()]
param(
    # Optional frozen Plugin.cs + WorldCombatPatch.cs, including the original
    # stacked-attribute candidate or prior helper-only guard. No substitution
    # of production attributes; old guards intentionally fail parent assertions.
    [string]$SourceDirectory,
    [Parameter(Mandatory = $true)][string]$OutputDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dest = [IO.Path]::GetFullPath($OutputDirectory)
if ([IO.Path]::GetPathRoot($dest) -ine 'C:\') { throw 'All fixture artifacts must be on C:.' }
if (Test-Path -LiteralPath $dest) { throw 'Use a fresh evidence directory.' }
New-Item -ItemType Directory -Path $dest | Out-Null
$manifest = [Collections.Generic.List[object]]::new()
function Snapshot([string]$path, [string]$name) {
    $hash = (Get-FileHash -LiteralPath $path).Hash
    $target = Join-Path $dest $name
    Copy-Item -LiteralPath $path -Destination $target
    if ((Get-FileHash -LiteralPath $target).Hash -ne $hash -or (Get-FileHash -LiteralPath $path).Hash -ne $hash) { throw "Input drift during snapshot: $path" }
    $manifest.Add([ordered]@{ Source = [IO.Path]::GetFullPath($path); Snapshot = $name; SHA256 = $hash })
    return $target
}
function Method([string]$source, [string]$name) {
    $found = [regex]::Matches($source, '(?m)^        private [^\r\n=]+\b' + [regex]::Escape($name) + '\(')
    if ($found.Count -ne 1) { throw "Expected exactly one production method $name." }
    $start = $found[0].Index; $open = $source.IndexOf('{', $start); $depth = 1; $end = $open + 1
    while ($depth -gt 0 -and $end -lt $source.Length) {
        if ($source[$end] -eq '{') { $depth++ }
        if ($source[$end] -eq '}') { $depth-- }
        $end++
    }
    if ($depth -ne 0) { throw "Unclosed production method $name" }
    return $source.Substring($start, $end - $start)
}
$pluginPath = if ($SourceDirectory) { Join-Path $SourceDirectory 'Plugin.cs' } else { Join-Path $repo 'src/Plugin.cs' }
$patchPath = if ($SourceDirectory) { Join-Path $SourceDirectory 'WorldCombatPatch.cs' } else { Join-Path $repo 'src/Patches/WorldCombatPatch.cs' }
$plugin = [IO.File]::ReadAllText((Snapshot $pluginPath 'Plugin.cs.source.txt'))
$patch = [IO.File]::ReadAllText((Snapshot $patchPath 'WorldCombatPatch.cs.source.txt'))
# Delimit a contiguous block rather than reconstructing its method attributes.
# This preserves the original bad multi-target composition as well as wrappers.
$start = $patch.IndexOf('        internal static Func<bool> RadarHudReady;')
$end = $patch.IndexOf('        [HarmonyPostfix, HarmonyPatch(typeof(Falcon.UniversalAircraft.UniAircraft), "ApplyGameplaySettings")]', $start)
if ($start -lt 0 -or $end -le $start) { throw 'Cannot locate exact production radar guard block.' }
$block = $patch.Substring($start, $end - $start)
if ($block -notmatch 'RadarHud\(' -or @([regex]::Matches($block, 'HarmonyPatch\(')).Count -ne 3) { throw 'Expected the three production target attributes.' }
$guardSource = "using System;`nusing HarmonyLib;`nnamespace TCAMultiplayer.Patches {`n[HarmonyPatch] internal static class WorldCombatPatch {`n" + $block + "`n} }`n"
[IO.File]::WriteAllText((Join-Path $dest 'ProductionGuard.cs'), $guardSource)
$assignments = @([regex]::Matches($plugin, '(?m)^            WorldCombatPatch\.RadarHudReady\s*=[^;]+;') | ForEach-Object Value)
$wiring = @($assignments | Where-Object { $_ -notmatch '=\s*null\s*;' })
$cleanup = @($assignments | Where-Object { $_ -match '=\s*null\s*;' })
if ($wiring.Count -ne 1 -or $cleanup.Count -ne 1) { throw 'Expected exactly one production callback bind and clear.' }
$teardown = Method $plugin 'TeardownSession'
if (!$teardown.Contains($cleanup[0])) { throw 'Callback clear is not inside production TeardownSession.' }
$predicate = Method $plugin 'CanDrawNativeRadarHud'
$generated = "using System;`nusing Falcon.UniversalAircraft;`nusing TCAMultiplayer.Patches;`ninternal sealed partial class PluginBoundary {`n" +
    "internal void WireProduction() {`n" + $wiring[0] + "`n}`ninternal void DisposeProductionWiring() {`n" + $cleanup[0] + "`n}`n" + $predicate + "`n}`n"
[IO.File]::WriteAllText((Join-Path $dest 'ProductionPlugin.cs'), $generated)
$null = Snapshot (Join-Path $PSScriptRoot 'NativeRadarHudGuardFixture.cs') 'NativeRadarHudGuardFixture.cs'
$null = Snapshot $PSCommandPath 'NativeRadarHudGuardFixture.ps1'
foreach ($name in @('0Harmony.dll', 'Mono.Cecil.dll', 'MonoMod.Utils.dll', 'MonoMod.RuntimeDetour.dll', 'Assembly-CSharp.dll')) {
    $null = Snapshot (Join-Path $repo "libs/$name") $name
}
$nativeHash = (Get-FileHash -LiteralPath (Join-Path $dest 'Assembly-CSharp.dll')).Hash
if ($nativeHash -ne '5DA3CCAAF1E10502EED0812A20BBE255B2C8B2566672D79193661441A80D9D8B') { throw "Wrong native metadata assembly $nativeHash" }
$nativeEvidence = 'C:/Users/Asser/.t3/archives/TinyCombatArenaMP/consistency-repair-2026-10-24'
foreach ($name in @('native-GameHUD.cs', 'native-GameHUDRadar.cs')) {
    $null = Snapshot (Join-Path $nativeEvidence $name) ($name + '.source.txt')
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $dest 'source-hashes.json')
[ordered]@{
    SourceMode = $(if ($SourceDirectory) { 'frozen-source-directory' } else { 'current-main-source-snapshot' })
    Production = 'Exact contiguous RadarHudReady field, predicate and Harmony target attributes/wrappers; exact CanDrawNativeRadarHud body; exact callback bind/clear assignments, clear verified inside TeardownSession.'
    RealLibraries = 'Repository HarmonyX 2.9.0 class processor installs patches; Mono.Cecil reads 5DA3 parent/helper private void signatures, helper call ordering, paused/empty-player IL branches, airborne weapon/gun preconditions and Radar/FireControl reads. No game DLL method is invoked.'
    NativeBoundary = 'Simulated GameHUD Update/FixedUpdate and GameHUDRadar LateUpdate with minimal native dangerous dereferences. Update follows seeker audio, camera visibility, paused helper block and DLZ; FixedUpdate follows navigation, target box, weapon/missile/bomb and gun helpers. NonNAV airborne missile/gun modes and actual parent empty-player exits are exercised. Rendering, audio, instruments, pools, camera math, Unity destruction and complete engine bodies remain excluded.'
    WorldBoundary = 'World Active and LocalAircraftRepairPending are controlled inputs. Does not execute repair scope, world reconstruction, authority, packet handling, rearm menu or scene teardown.'
    Scope = 'No game launch/window/audio/input, shared build, native test copies, bin/obj, network, Steam, gameplay/performance claims. Startup/teardown checks execute exact assignments only, not whole Plugin lifecycle.'
} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $dest 'scope.json')
$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
$refs = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$exe = Join-Path $dest 'NativeRadarHudGuardFixture.exe'
$compiler = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest', '/optimize-',
    '/define:NATIVE_RADAR_HUD_GUARD_FIXTURE', '/target:exe', "/out:$exe")
foreach ($name in @('mscorlib', 'System', 'System.Core')) { $compiler += "/reference:$refs/$name.dll" }
foreach ($name in @('0Harmony.dll', 'Mono.Cecil.dll')) { $compiler += "/reference:$dest/$name" }
$compiler += @(Get-ChildItem -LiteralPath $dest -Filter '*.cs' | ForEach-Object FullName)
& $dotnet @compiler 2>&1 | Tee-Object -FilePath (Join-Path $dest 'compile.log')
if ($LASTEXITCODE) { throw "Fixture compilation failed: $LASTEXITCODE" }
# Real HarmonyX/MonoMod here use the CLR/framework runtime, as the existing
# managed patch fixtures do; no Unity host or native game process is launched.
& $exe (Join-Path $dest 'Assembly-CSharp.dll') 2>&1 | Tee-Object -FilePath (Join-Path $dest 'results.log')
$code = $LASTEXITCODE
$summary = Select-String -LiteralPath (Join-Path $dest 'results.log') -Pattern '^TOTAL passed=(\d+) failed=(\d+)$'
if (!$summary) { throw 'Fixture exited without a case summary.' }
$buildHashes = @('NativeRadarHudGuardFixture.exe', 'ProductionGuard.cs', 'ProductionPlugin.cs') | ForEach-Object {
    [ordered]@{ File = $_; SHA256 = (Get-FileHash -LiteralPath (Join-Path $dest $_)).Hash }
}
[ordered]@{
    ExitCode = $code
    Passed = [int]$summary.Matches[0].Groups[1].Value
    Failed = [int]$summary.Matches[0].Groups[2].Value
    NativeAssemblySHA256 = $nativeHash
    Built = @($buildHashes)
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $dest 'result.json')
Write-Output "Evidence=$dest"
exit $code
