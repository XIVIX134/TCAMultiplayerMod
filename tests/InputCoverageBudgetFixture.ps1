[CmdletBinding()]
param(
    # Optional revision-11 pre-fix snapshot, not the historical rev-10 build.
    [string]$BeforeDirectory,
    [Parameter(Mandatory = $true)][string]$OutputDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dest = [IO.Path]::GetFullPath($OutputDirectory)
if ([IO.Path]::GetPathRoot($dest) -ine 'C:\') { throw 'All fixture artifacts must be on C:.' }
if (Test-Path -LiteralPath $dest) { throw 'Use a fresh fixture evidence directory.' }
New-Item -ItemType Directory -Path $dest | Out-Null
$manifest = [Collections.Generic.List[object]]::new()

# Same bounded source-extraction approach as the stores/transient fixtures.
# Every requested member must exist; no silent fallback to a test implementation.
function Read-Member([string]$source, [string]$name) {
    $pattern = '(?m)^        (?:private|internal|public) (?:static )?(?:sealed class ' + [regex]::Escape($name) + '\b|[^\r\n=]+\b' + [regex]::Escape($name) + '\()'
    $matches = @([regex]::Matches($source, $pattern))
    if (!$matches.Count) { throw "Missing production member $name" }
    foreach ($match in $matches) {
        $open = $source.IndexOf('{', $match.Index)
        $arrow = $source.IndexOf('=>', $match.Index)
        if ($arrow -ge 0 -and $arrow -lt $open) { $end = $source.IndexOf(';', $arrow) + 1 }
        else {
            $depth = 1; $end = $open + 1
            while ($depth -gt 0 -and $end -lt $source.Length) {
                if ($source[$end] -eq '{') { $depth++ }
                if ($source[$end] -eq '}') { $depth-- }
                $end++
            }
            if ($depth -ne 0) { throw "Unclosed member $name" }
        }
        $source.Substring($match.Index, $end - $match.Index)
    }
}
function Snapshot([string]$relative, [string[]]$members = @()) {
    $path = Join-Path $repo $relative
    $leaf = Split-Path $path -Leaf
    if ($BeforeDirectory -and $leaf -in @('WorldInput.cs','WorldInputChannel.cs','NativeInputCoverage.cs','NativeWorldInputCoverage.cs','WorldActorState.cs','NativeWorldLoadout.cs') -and ($leaf -ne 'NativeWorldLoadout.cs' -or (Test-Path -LiteralPath (Join-Path $BeforeDirectory $leaf)))) {
        $path = Join-Path $BeforeDirectory $leaf
    }
    $source = [IO.File]::ReadAllText($path)
    $snapshot = Join-Path $dest ($leaf + '.source.txt')
    [IO.File]::WriteAllText($snapshot, $source)
    $manifest.Add([ordered]@{ Source = $path; Snapshot = $snapshot; SHA256 = (Get-FileHash -LiteralPath $snapshot).Hash; Members = $members })
    if (!$members.Count) { [IO.File]::WriteAllText((Join-Path $dest $leaf), $source); return }
    $selected = @($members | ForEach-Object { Read-Member $source $_ }) -join "`n"
    $usings = @'
using System;
using System.Collections.Generic;
using System.Linq;
using Falcon;
using Falcon.Stores;
using Falcon.Targeting;
using Falcon.Vehicles;
using Falcon.Weapons;
using Falcon.UniversalAircraft;
using HarmonyLib;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using UnityEngine;
using Object = UnityEngine.Object;
'@
    [IO.File]::WriteAllText((Join-Path $dest $leaf), $usings + "`nnamespace TCAMultiplayer.Sync { internal sealed partial class NativeWorldReplication {`n" + $selected + "`n} }")
}
foreach ($relative in @('src/Sync/WorldInput.cs','src/Sync/WorldInputChannel.cs','src/Sync/NativeInputCoverage.cs',
    'src/Sync/NativeWorldInputCoverage.cs','src/Sync/NativeWorldAircraftConsistency.cs','src/Sync/ReplicatedWorld.cs',
    'src/Protocol/WorldActorState.cs','src/Protocol/WorldMotionState.cs','src/Protocol/WorldCodec.cs',
    'src/Protocol/PacketType.cs','src/Protocol/PacketReader.cs','src/Protocol/PacketWriter.cs')) { Snapshot $relative }
Snapshot 'src/Sync/NativeWorldLoadout.cs' @('ApplyAcceptedRearmSelection','UpdateRearmDefault','CaptureStores',
    'ObserveAcceptedNativeRearm','HasQueuedNativeRearm','LoadedWeapons','LiveLoadedWeapon','StoresMatch',
    'RepairWeaponGroups','PrepareStoreRebuild','ApplyStores')
Snapshot 'src/Sync/NativeWorldCountermeasures.cs' @('CaptureAmmo')
Snapshot 'src/Sync/NativeWorldMunitions.cs' @('MunitionBody','ApplyMunition')
Snapshot 'src/Sync/NativeWorldReplication.cs' @('OnCommand')
$replication = [IO.File]::ReadAllText((Join-Path $dest 'NativeWorldReplication.cs.source.txt'))
$channel = [IO.File]::ReadAllText((Join-Path $dest 'WorldInputChannel.cs'))
if ($channel.Contains('event Action<ulong, WorldInput> CoverageChanged')) {
    $wiring = @($replication -split "`n" | Where-Object { $_ -match '^\s*_inputs\.(Command|CoverageChanged) \+=' }) -join "`n"
    if (!$wiring.Contains('_inputs.CoverageChanged += PublishAircraftInputCoverage;')) { throw 'Production completion publication is not wired.' }
    $mode = 'current'; $define = 'INPUT_COVERAGE_BUDGET_FIXTURE'
} else {
    # The saved pre-fix set has no dispatcher file. Restore its documented
    # handler-finally publication boundary explicitly; never alter its sources.
    $wiring = '_inputs.Command += (peer, input) => { try { OnCommand(peer, input); } finally { PublishAircraftInputCoverage(peer, input); } };'
    $mode = 'revision11-pre-fix-source-overlay'; $define = 'INPUT_COVERAGE_BUDGET_FIXTURE'
}
[IO.File]::WriteAllText((Join-Path $dest 'ProductionWiring.cs'), "namespace TCAMultiplayer.Sync { internal sealed partial class NativeWorldReplication { private void WireProduction() {`n$wiring`n} } }")
foreach ($path in @((Join-Path $PSScriptRoot 'InputCoverageBudgetFixture.cs'), $PSCommandPath)) {
    Copy-Item -LiteralPath $path -Destination $dest
    $manifest.Add([ordered]@{ Source = $path; SHA256 = (Get-FileHash -LiteralPath $path).Hash; Members = @() })
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $dest 'source-hashes.json')
[ordered]@{
    Mode = $mode
    WholeSources = 'Gate, channel, coverage, native coverage, aircraft consistency, world, actor/motion codecs and wire codec'
    Boundaries = 'Native consume/rearm/loadout/objects; session/router/transport; actor pose codec; radar/belts/structure readiness; state-send queue'
    MunitionLimit = 'Whole ApplyMunition compiled; prediction adoption runs before explicit absent-catalog native boundary. No flight/spawn claim.'
    BeforeLimit = 'Saved candidate revision-11 coverage sources, with archived loadout source when supplied, over current shared budget methods; explicit old handler-finally publication wiring. Not historical revision 10 or a complete frozen build.'
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dest 'scope.json')
$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
$refs = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$compiler = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest',
    "/define:$define", '/target:exe', "/out:$dest/InputCoverageBudgetFixture.exe")
foreach ($name in @('mscorlib','System','System.Core')) { $compiler += "/reference:$refs/$name.dll" }
$compiler += @(Get-ChildItem -LiteralPath $dest -Filter '*.cs' | ForEach-Object FullName)
& $dotnet @compiler 2>&1 | Tee-Object -FilePath (Join-Path $dest 'compile.log')
if ($LASTEXITCODE -ne 0) { throw "Fixture compilation failed: $LASTEXITCODE" }
$runtime = (& $dotnet --list-runtimes | Where-Object { $_ -like 'Microsoft.NETCore.App *' } | Select-Object -Last 1) -split ' '
@{ runtimeOptions = @{ framework = @{ name = 'Microsoft.NETCore.App'; version = $runtime[1] } } } |
    ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $dest 'InputCoverageBudgetFixture.runtimeconfig.json')
& $dotnet (Join-Path $dest 'InputCoverageBudgetFixture.exe') 2>&1 | Tee-Object -FilePath (Join-Path $dest 'results.log')
$code = $LASTEXITCODE
$summary = Select-String -LiteralPath (Join-Path $dest 'results.log') -Pattern '^TOTAL passed=(\d+) failed=(\d+)$'
if (!$summary) { throw 'Fixture exited without its assertion summary.' }
[ordered]@{ Mode = $mode; ExitCode = $code; Passed = [int]$summary.Matches[0].Groups[1].Value;
    Failed = [int]$summary.Matches[0].Groups[2].Value; ExecutableSHA256 = (Get-FileHash -LiteralPath (Join-Path $dest 'InputCoverageBudgetFixture.exe')).Hash } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dest 'result.json')
Write-Output "Evidence=$dest"
exit $code
