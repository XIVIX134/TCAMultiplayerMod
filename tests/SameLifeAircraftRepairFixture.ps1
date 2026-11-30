[CmdletBinding()]
param(
    [string]$SpawnSourcePath,
    [string]$PluginSourcePath,
    [string]$OutputDirectory = 'C:/Users/Asser/.t3/archives/TinyCombatArenaMP/consistency-repair-2026-10-24/owner-reconstruction/factory-fixture'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$SpawnSourcePath) { $SpawnSourcePath = Join-Path $repo 'src/Game/SpawnManager.cs' }
if (!$PluginSourcePath) { $PluginSourcePath = Join-Path $repo 'src/Plugin.NativeConsistency.cs' }
$allowed = [IO.Path]::GetFullPath('C:/Users/Asser/.t3/archives/TinyCombatArenaMP/consistency-repair-2026-10-24/owner-reconstruction/factory-fixture')
$dest = [IO.Path]::GetFullPath($OutputDirectory).TrimEnd([IO.Path]::DirectorySeparatorChar)
if ($dest -ine $allowed -and !$dest.StartsWith($allowed + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Fixture output must stay under $allowed"
}
if (Test-Path -LiteralPath $dest) { throw 'Choose a fresh fixture evidence directory.' }
New-Item -ItemType Directory -Path $dest | Out-Null

# Snapshot once: a concurrent edit cannot make hashes describe a different build.
$hashes = [Collections.Generic.List[object]]::new()
function Snapshot([string]$path, [string]$name) {
    $copy = Join-Path $dest $name
    [IO.File]::WriteAllBytes($copy, [IO.File]::ReadAllBytes($path))
    $hashes.Add([ordered]@{ Source = [IO.Path]::GetFullPath($path); Snapshot = $name; SHA256 = (Get-FileHash -LiteralPath $copy).Hash })
    return [IO.File]::ReadAllText($copy)
}
function Between([string]$source, [string]$first, [string]$last) {
    $start = $source.IndexOf($first, [StringComparison]::Ordinal)
    $end = $source.IndexOf($last, [Math]::Max(0, $start), [StringComparison]::Ordinal)
    if ($start -lt 0 -or $end -le $start) { throw "Cannot extract exact source between '$first' and '$last'." }
    return $source.Substring($start, $end - $start)
}
$spawn = Snapshot $SpawnSourcePath 'SpawnManager.source.txt'
$repair = Between $spawn '        internal Func<WorldRecord> ReturningAircraftRecord' '        public SpawnManager('
# Include the real helpers: doubling ApplyLoadout would hide its caught failures.
$loadoutStart = [regex]::Match($spawn, '(?m)^        private static (?:bool|void) ApplyLoadout\(').Value
if (!$loadoutStart) { throw 'Cannot find the exact production ApplyLoadout declaration.' }
$loadout = Between $spawn $loadoutStart '        /// <summary>'
$prefix = @'
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Falcon;
using Falcon.UniversalAircraft;
using Falcon.Factions;
using Falcon.Utilities;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
namespace TCAMultiplayer.Game { public partial class SpawnManager {
'@
# Nothing inside the production text is rewritten.
[IO.File]::WriteAllText((Join-Path $dest 'SpawnRepair.cs'), $prefix + "`n" + $repair + "`n" + $loadout + "`n} }`n")
$null = Snapshot $PluginSourcePath 'Plugin.NativeConsistency.cs'
$serializer = Snapshot (Join-Path $repo 'src/Protocol/PacketSerializer.cs') 'PacketSerializer.source.txt'
$codec = $serializer.Substring(0, $serializer.IndexOf('        public static byte[] SerializeRadarLock(', [StringComparison]::Ordinal))
[IO.File]::WriteAllText((Join-Path $dest 'AircraftSerializer.cs'), $codec + "`n    }`n}`n")
$packets = Snapshot (Join-Path $repo 'src/Protocol/Packets.cs') 'Packets.source.txt'
$motion = Between $packets '    public struct AircraftStatePacket' '    public struct MissileLaunchPacket'
[IO.File]::WriteAllText((Join-Path $dest 'AircraftStatePacket.cs'), "namespace TCAMultiplayer.Protocol {`n" + $motion + "`n}`n")
foreach ($path in @('src/Sync/ReplicatedWorld.cs', 'src/Protocol/WorldActorState.cs', 'src/Protocol/PacketReader.cs', 'src/Protocol/PacketWriter.cs', 'src/Protocol/PacketType.cs', 'tests/SameLifeAircraftRepairFixture.cs')) {
    $null = Snapshot (Join-Path $repo $path) ([IO.Path]::GetFileName($path))
}
$null = Snapshot $PSCommandPath 'SameLifeAircraftRepairFixture.ps1'
$hashes | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $dest 'source-hashes.json')

$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
$refs = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$exe = Join-Path $dest 'SameLifeAircraftRepairFixture.exe'
$compiler = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest',
    '/define:SAME_LIFE_AIRCRAFT_REPAIR_FIXTURE', '/target:exe', "/out:$exe")
foreach ($name in @('mscorlib', 'System', 'System.Core')) { $compiler += "/reference:$refs/$name.dll" }
$compiler += @(Get-ChildItem -LiteralPath $dest -Filter '*.cs' | ForEach-Object FullName)
[IO.File]::WriteAllText((Join-Path $dest 'compile.log'), '')
& $dotnet @compiler 2>&1 | Tee-Object -FilePath (Join-Path $dest 'compile.log')
if ($LASTEXITCODE -ne 0) { throw "Fixture compilation failed: $LASTEXITCODE" }
& $exe 2>&1 | Tee-Object -FilePath (Join-Path $dest 'results.log')
$code = $LASTEXITCODE
[ordered]@{ ExitCode = $code; Boundary = 'Exact production repair/factory/runner/codec with explicit engine, session, and world-readback doubles; no native game run'; ExecutableSHA256 = (Get-FileHash -LiteralPath $exe).Hash } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dest 'result.json')
Write-Output "Evidence=$dest"
exit $code
