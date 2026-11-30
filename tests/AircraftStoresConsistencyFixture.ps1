[CmdletBinding()]
param([string]$StoresSourcePath, [string]$AmmoSourcePath, [string]$CasePattern = '.', [Parameter(Mandatory=$true)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$StoresSourcePath) { $StoresSourcePath = Join-Path $repo 'src/Sync/NativeWorldLoadout.cs' }
if (!$AmmoSourcePath) { $AmmoSourcePath = Join-Path $repo 'src/Sync/NativeWorldAircraftConsistency.cs' }
$dest = [IO.Path]::GetFullPath($OutputDirectory)
if ([IO.Path]::GetPathRoot($dest) -ine 'C:\') { throw 'Fixture output must be on C:.' }
if (Test-Path -LiteralPath $dest) { throw 'Choose a fresh fixture evidence directory.' }
New-Item -ItemType Directory -Path $dest | Out-Null
$hashes = [Collections.Generic.List[object]]::new()
function Snapshot([string]$path, [string]$name) {
    $copy = Join-Path $dest $name
    [IO.File]::WriteAllBytes($copy, [IO.File]::ReadAllBytes($path))
    $hashes.Add([ordered]@{ Source = [IO.Path]::GetFullPath($path); Snapshot = $name; SHA256 = (Get-FileHash -LiteralPath $copy).Hash })
    return [IO.File]::ReadAllText($copy)
}
$stores = Snapshot $StoresSourcePath 'stores-source.txt'
$start = $stores.IndexOf('        private WorldStoreSlot[] CaptureStores(')
$end = $stores.LastIndexOf('    }')
if ($start -lt 0 -or $end -lt $start) { throw 'Cannot extract unchanged production store methods.' }
$methods = $stores.Substring($start, $end - $start)
$guardStart = $stores.IndexOf('        private bool RearmPending =>')
$guardEnd = $stores.IndexOf(';', $guardStart) + 1
if ($guardStart -lt 0 -or $guardEnd -le $guardStart) { throw 'Cannot extract production RearmPending.' }
$guard = $stores.Substring($guardStart, $guardEnd - $guardStart)
$fields = ($stores -split "`n" | Where-Object { $_ -match 'private static readonly System.Reflection.FieldInfo (LauncherWeapons|NativeWeaponGroups|SelectedWeaponGroup)' }) -join "`n"
$prefix = @'
using System;
using System.Collections.Generic;
using System.Linq;
using Falcon;
using Falcon.Stores;
using Falcon.Weapons;
using Falcon.Vehicles;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Protocol;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;
namespace TCAMultiplayer.Sync { internal sealed partial class NativeWorldReplication {
'@
[IO.File]::WriteAllText((Join-Path $dest 'Stores.cs'), $prefix + "`n" + $fields + "`n" + $guard + "`n" + $methods + "`n} }`n")
$ammo = Snapshot $AmmoSourcePath 'ammo-source.txt'
if ($ammo.Contains('EnsureAircraftSystems(')) {
    [IO.File]::WriteAllText((Join-Path $dest 'AircraftConsistency.cs'), $ammo)
} else {
    $start = $ammo.IndexOf('        private void ApplyAmmo(')
    if ($start -lt 0) { throw 'Cannot find baseline ApplyAmmo.' }
    $body = $ammo.IndexOf('{', $start)
    $depth = 1; $end = $body + 1
    while ($depth -gt 0 -and $end -lt $ammo.Length) {
        if ($ammo[$end] -eq '{') { $depth++ }
        if ($ammo[$end] -eq '}') { $depth-- }
        $end++
    }
    [IO.File]::WriteAllText((Join-Path $dest 'AircraftConsistency.cs'), $prefix + "`n" + $ammo.Substring($start, $end - $start) + "`n} }`n")
}
$null = Snapshot (Join-Path $PSScriptRoot 'AircraftStoresConsistencyFixtureTests.cs') 'AircraftStoresConsistencyFixtureTests.cs'
$null = Snapshot $PSCommandPath 'AircraftStoresConsistencyFixture.ps1'
$hashes | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dest 'source-hashes.json')
[ordered]@{
    Extracted = 'Exact RearmPending property, native queue reflection fields, CaptureStores and subsequent loadout adapter methods; whole AircraftConsistency source when present, otherwise exact old ApplyAmmo'
    Doubled = 'Native StoresManagement/launcher/fuel/weapon groups and Unity wrappers; session/time/input coverage; structural recovery, radar and belt leaves'
    NativeContract = 'StoresManagement.LoadLoadout unloads, refills fuel/gun/CM, builds stores, sets LastLoadoutName=loadout.Name then invokes OnLoadoutLoaded; modeled from archived native API'
    DialogBoundary = 'LocalLoadoutEditing is a supplied callback; real dialog/operation lifetime tested separately in NativeRearmEditingFixture'
    HistoricalBoundary = 'Old source without EnsureAircraftSystems uses actual old ApplyStores then ApplyAmmo; no synthesized combined verification, native runtime or full historical build claim'
    CasePattern = $CasePattern
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dest 'boundaries.json')
$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
$refs = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$compiler = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest',
    '/define:AIRCRAFT_STORES_FIXTURE', '/target:exe', "/out:$dest/AircraftStoresConsistencyTests.exe")
foreach ($name in @('mscorlib','System','System.Core')) { $compiler += "/reference:$refs/$name.dll" }
$compiler += @(Get-ChildItem -LiteralPath $dest -Filter '*.cs' | ForEach-Object FullName)
& $dotnet @compiler 2>&1 | Tee-Object -FilePath (Join-Path $dest 'compile.log')
if ($LASTEXITCODE) { throw 'Fixture compilation failed.' }
& (Join-Path $dest 'AircraftStoresConsistencyTests.exe') $CasePattern 2>&1 | Tee-Object -FilePath (Join-Path $dest 'results.log')
$code = $LASTEXITCODE
$lines = @(Get-Content -LiteralPath (Join-Path $dest 'results.log'))
[ordered]@{ ExitCode = $code; Passed = @($lines | Where-Object { $_ -like 'PASS *' }).Count;
    Failed = @($lines | Where-Object { $_ -like 'FAIL *' }).Count;
    ExecutableSHA256 = (Get-FileHash -LiteralPath (Join-Path $dest 'AircraftStoresConsistencyTests.exe')).Hash } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dest 'result.json')
exit $code
