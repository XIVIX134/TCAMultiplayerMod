[CmdletBinding()]
param(
    [string]$MunitionsSourcePath,
    [string]$CoverageSourcePath,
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

# Freeze each input once; hashes describe the exact bytes used, even while the
# coordinator is editing production. Optional paths overlay only the named
# method for a controlled historical comparison, not an old full-build claim.
function Snapshot([string]$path, [string]$name) {
    $copy = Join-Path $dest $name
    [IO.File]::WriteAllBytes($copy, [IO.File]::ReadAllBytes($path))
    $manifest.Add([ordered]@{ Source = [IO.Path]::GetFullPath($path); Snapshot = $name; SHA256 = (Get-FileHash -LiteralPath $copy).Hash })
    return [IO.File]::ReadAllText($copy)
}
function Member([string]$source, [string]$name) {
    $pattern = '(?m)^        (?:private|internal|public) (?:static )?[^\r\n=]+\b' + [regex]::Escape($name) + '\('
    $found = [regex]::Matches($source, $pattern)
    if ($found.Count -ne 1) { throw "Expected exactly one production member $name; got $($found.Count)." }
    $start = $found[0].Index
    $open = $source.IndexOf('{', $start)
    $arrow = $source.IndexOf('=>', $start)
    if ($arrow -ge 0 -and ($open -lt 0 -or $arrow -lt $open)) { $end = $source.IndexOf(';', $arrow) + 1 }
    else {
        $depth = 1; $end = $open + 1
        while ($depth -gt 0 -and $end -lt $source.Length) {
            if ($source[$end] -eq '{') { $depth++ }
            if ($source[$end] -eq '}') { $depth-- }
            $end++
        }
        if ($depth -ne 0) { throw "Unclosed production member $name." }
    }
    return $source.Substring($start, $end - $start)
}
if (!$MunitionsSourcePath) { $MunitionsSourcePath = Join-Path $repo 'src/Sync/NativeWorldMunitions.cs' }
if (!$CoverageSourcePath) { $CoverageSourcePath = Join-Path $repo 'src/Sync/NativeWorldInputCoverage.cs' }
$munition = Snapshot $MunitionsSourcePath 'NativeWorldMunitions.source.txt'
$coverage = Snapshot $CoverageSourcePath 'NativeWorldInputCoverage.source.txt'
$loadout = Snapshot (Join-Path $repo 'src/Sync/NativeWorldLoadout.cs') 'NativeWorldLoadout.source.txt'
$joining = Snapshot (Join-Path $repo 'src/Sync/NativeWorldJoining.cs') 'NativeWorldJoining.source.txt'
$null = Snapshot (Join-Path $repo 'src/Sync/NativeWorldReplication.cs') 'NativeWorldReplication.source.txt'
$members = @(
    (Member $munition 'AcceptRelease'),
    (Member $loadout 'RepairWeaponGroups'),
    (Member $loadout 'LoadedWeapons'),
    (Member $loadout 'LiveLoadedWeapon'),
    (Member $loadout 'StoresMatch'),
    (Member $joining 'GetLocalAircraftRecord'),
    (Member $joining 'LocalAircraftRestored'),
    (Member $joining 'LocalAircraftNativeMatches'),
    (Member $coverage 'IsAircraftInputCoverageSatisfied')
)
$fields = @($loadout -split "`n" | Where-Object { $_ -match 'private static readonly System.Reflection.FieldInfo (LauncherWeapons|NativeWeaponGroups) =' })
if ($fields.Count -ne 2) { throw 'Missing native queue reflection fields.' }
$prefix = @'
using System;
using System.Collections.Generic;
using System.Linq;
using Falcon.Stores;
using Falcon.Vehicles;
using Falcon.UniversalAircraft;
using HarmonyLib;
using TCAMultiplayer.Protocol;
using UnityEngine;
namespace TCAMultiplayer.Sync { internal sealed partial class NativeWorldReplication {
'@
[IO.File]::WriteAllText((Join-Path $dest 'ProductionMethods.cs'), $prefix + "`n" + ($fields -join "`n") + "`n" + ($members -join "`n") + "`n} }`n")
foreach ($relative in @('src/Sync/NativeInputCoverage.cs', 'src/Sync/NativeApplicationState.cs', 'src/Sync/ReplicatedWorld.cs',
    'src/Protocol/WorldReleaseRequest.cs', 'src/Protocol/WorldMotionState.cs', 'src/Protocol/PacketReader.cs', 'src/Protocol/PacketWriter.cs')) {
    $null = Snapshot (Join-Path $repo $relative) ([IO.Path]::GetFileName($relative))
}
$null = Snapshot (Join-Path $PSScriptRoot 'AcceptedReleaseConsistencyFixture.cs') 'AcceptedReleaseConsistencyFixture.cs'
$null = Snapshot $PSCommandPath 'AcceptedReleaseConsistencyFixture.ps1'
$manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $dest 'source-hashes.json')
[ordered]@{
    Extracted = 'AcceptRelease; RepairWeaponGroups; LoadedWeapons; LiveLoadedWeapon; StoresMatch; GetLocalAircraftRecord; LocalAircraftRestored; LocalAircraftNativeMatches; IsAircraftInputCoverageSatisfied'
    WholeSources = 'ReplicatedWorld; NativeInputCoverage; NativeApplicationState; release/motion codecs; PacketReader/PacketWriter'
    Doubled = 'Unity/native objects, launcher and store mutation, session/input channel, actor/damage codecs, structure/ammo/belt/damage comparison leaves'
    Limits = 'No shared build or bin/obj; no game DLL/runtime; no native launch/physics; no transport admission/duplicate gate, stale-life or rearm end-to-end claim. Repeat-on-exhausted case checks handler NoAmmo only.'
    HistoricalOverlay = [bool]($MunitionsSourcePath -ne (Join-Path $repo 'src/Sync/NativeWorldMunitions.cs') -or $CoverageSourcePath -ne (Join-Path $repo 'src/Sync/NativeWorldInputCoverage.cs'))
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dest 'boundaries.json')

$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
$refs = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$exe = Join-Path $dest 'AcceptedReleaseConsistencyFixture.exe'
$compiler = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest',
    '/define:ACCEPTED_RELEASE_CONSISTENCY_FIXTURE', '/target:exe', "/out:$exe")
foreach ($name in @('mscorlib', 'System', 'System.Core')) { $compiler += "/reference:$refs/$name.dll" }
$compiler += @(Get-ChildItem -LiteralPath $dest -Filter '*.cs' | ForEach-Object FullName)
& $dotnet @compiler 2>&1 | Tee-Object -FilePath (Join-Path $dest 'compile.log')
if ($LASTEXITCODE) { throw 'Fixture compilation failed.' }
& $exe 2>&1 | Tee-Object -FilePath (Join-Path $dest 'results.log')
$code = $LASTEXITCODE
$lines = @(Get-Content -LiteralPath (Join-Path $dest 'results.log'))
[ordered]@{
    ExitCode = $code
    Passed = @($lines | Where-Object { $_ -like 'PASS *' }).Count
    Failed = @($lines | Where-Object { $_ -like 'FAIL *' }).Count
    ExecutableSHA256 = (Get-FileHash -LiteralPath $exe).Hash
    FinishedUTC = [DateTime]::UtcNow.ToString('o')
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dest 'result.json')
exit $code
