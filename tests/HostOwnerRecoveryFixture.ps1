[CmdletBinding()]
param(
    [string]$SourceDirectory,
    [string]$SupportDirectory,
    [Parameter(Mandatory = $true)][string]$OutputDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$SourceDirectory) { $SourceDirectory = Join-Path $repo 'src/Sync' }
if (!$SupportDirectory) { $SupportDirectory = Join-Path $repo 'src/Sync' }
$dest = [IO.Path]::GetFullPath($OutputDirectory)
if ([IO.Path]::GetPathRoot($dest) -ine 'C:\') { throw 'All fixture output must be on C:.' }
if (Test-Path -LiteralPath $dest) { throw 'Choose a fresh fixture evidence directory.' }
New-Item -ItemType Directory -Path $dest | Out-Null
$hashes = [Collections.Generic.List[object]]::new()
$extractions = [Collections.Generic.List[object]]::new()
function Snapshot([string]$path, [string]$name, [string]$role = 'production') {
    $copy = Join-Path $dest $name
    [IO.File]::WriteAllBytes($copy, [IO.File]::ReadAllBytes($path))
    $hashes.Add([ordered]@{ Source = [IO.Path]::GetFullPath($path); Snapshot = $name; Role = $role; SHA256 = (Get-FileHash -LiteralPath $copy).Hash })
    return [IO.File]::ReadAllText($copy)
}
function Member([string]$source, [string]$name, [string]$file) {
    $pattern = '(?m)^        (?:private|internal|public) (?:static )?(?:sealed class ' + [regex]::Escape($name) + '\b|[^\r\n=]+\b' + [regex]::Escape($name) + '\()'
    $matches = [regex]::Matches($source, $pattern)
    if ($matches.Count -ne 1) { throw "Expected exactly one production member $file/$name; found $($matches.Count)." }
    $start = $matches[0].Index
    $open = $source.IndexOf('{', $start); $arrow = $source.IndexOf('=>', $start)
    if ($arrow -ge 0 -and ($open -lt 0 -or $arrow -lt $open)) { $end = $source.IndexOf(';', $arrow) + 1 }
    else {
        $depth = 1; $end = $open + 1
        while ($depth -gt 0 -and $end -lt $source.Length) {
            if ($source[$end] -eq '{') { $depth++ }
            if ($source[$end] -eq '}') { $depth-- }
            $end++
        }
        if ($depth -ne 0) { throw "Unbalanced production member $file/$name" }
    }
    $extractions.Add([ordered]@{ File = $file; Member = $name; Start = $start; Length = $end - $start })
    return $source.Substring($start, $end - $start)
}
function Between([string]$source, [string]$first, [string]$last) {
    $start = $source.IndexOf($first, [StringComparison]::Ordinal)
    $end = $source.IndexOf($last, [Math]::Max(0, $start), [StringComparison]::Ordinal)
    if ($start -lt 0 -or $end -le $start) { throw "Cannot extract exact source between $first and $last" }
    return $source.Substring($start, $end - $start)
}
$prefix = @'
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Falcon;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Stores;
using Falcon.Vehicles;
using Falcon.Weapons;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;
namespace TCAMultiplayer.Sync { internal sealed partial class NativeWorldReplication {
'@
$selected = [ordered]@{
    'NativeWorldLocalRepair.cs' = @('IsNativeActorRestoring', 'IsLocalNativeInputBlocked', 'IsCanonicalTargetTerminal', 'CanRepairLocalAircraft', 'GetLocalAircraftRepairDamage', 'InvalidateLocalNativeViewsForRepair', 'InvalidateRepairView')
    'NativeWorldCountermeasures.cs' = @('GetPlayerAircraft', 'CaptureAmmo')
    'NativeWorldInputCoverage.cs' = @('InputSequenceCovered', 'IsAircraftInputCoverageSatisfied', 'PublishAircraftInputCoverage')
    'NativeWorldReplication.cs' = @('View', 'OnCommand', 'ApplyAircraft', 'TryFeedRemoteAircraftMotion', 'RestoreHostAircraft', 'ApplyAndVerify', 'IsCurrentView', 'TryApply', 'RequiresNativeBirth', 'UpdateNativeViews', 'UpdatePlayerWorldLifetimes', 'WithActiveAircraftSelection', 'DeferNativeApplication', 'MarkNativeMismatch', 'ReadNativeFrameCount', 'ReadNativeAuditTime', 'BindTarget')
    'NativeWorldLoadout.cs' = @('CaptureStores', 'ObserveAcceptedNativeRearm', 'HasQueuedNativeRearm', 'LoadedWeapons', 'LiveLoadedWeapon', 'StoresMatch', 'RepairWeaponGroups', 'PrepareStoreRebuild', 'ApplyStores')
    'NativeWorldAmmoBelts.cs' = @('InstallAmmoBelt', 'BeltsAgree', 'AmmoBeltMatches', 'CaptureAmmoBelt', 'ApplyAmmoBelt')
    'NativeWorldCombatRules.cs' = @('ApplyOnlineAmmoLimits')
}
foreach ($file in @('NativeWorldHostRecovery.cs', 'NativeWorldAircraftConsistency.cs') + @($selected.Keys)) {
    $path = Join-Path $SourceDirectory $file
    $role = 'selected-source'
    if (!(Test-Path -LiteralPath $path)) { $path = Join-Path $SupportDirectory $file; $role = 'shared-support' }
    $source = Snapshot $path ($file + '.source.txt') $role
    if (!$selected.Contains($file)) { [IO.File]::WriteAllText((Join-Path $dest $file), $source); continue }
    $methods = @($selected[$file] | ForEach-Object {
        if ($_ -eq 'GetLocalAircraftRepairDamage' -and !$source.Contains('internal WorldRecord GetLocalAircraftRepairDamage(')) {
            $helper = Snapshot (Join-Path $SupportDirectory $file) ($file + '.helper-support.source.txt') 'new-helper-support-for-before'
            Member $helper $_ ($file + '.helper-support')
        } elseif ($_ -eq 'TryFeedRemoteAircraftMotion' -and !$source.Contains('TryFeedRemoteAircraftMotion(')) {
            ''
        } else { Member $source $_ $file }
    }) -join "`n"
    [IO.File]::WriteAllText((Join-Path $dest $file), $prefix + "`n" + $methods + "`n} }`n")
    if ($file -eq 'NativeWorldReplication.cs') {
        $schedule = Between $source '    internal sealed class NativeViewSchedule' '    internal sealed partial class NativeWorldReplication'
        [IO.File]::WriteAllText((Join-Path $dest 'NativeViewSchedule.cs'), "using System; using System.Collections.Generic; namespace TCAMultiplayer.Sync {`n" + $schedule + "`n}")
    }
    if ($file -eq 'NativeWorldLoadout.cs') {
        $rearm = Between $source '        private bool RearmPending =>' '        private void AcceptRearm('
        [IO.File]::WriteAllText((Join-Path $dest 'RearmPending.cs'), $prefix + "`n" + $rearm + "`n} }")
    }
}
foreach ($name in @('ReplicatedWorld.cs', 'WorldInput.cs', 'NativeApplicationState.cs', 'NativeInputCoverage.cs', 'AmmoBeltState.cs')) {
    $null = Snapshot (Join-Path $SupportDirectory $name) $name 'shared-support'
}
foreach ($name in @('WorldActorState.cs', 'WorldDamageState.cs', 'PacketReader.cs', 'PacketWriter.cs', 'PacketType.cs')) {
    $null = Snapshot (Join-Path $repo ('src/Protocol/' + $name)) $name 'shared-support'
}
$serializer = Snapshot (Join-Path $repo 'src/Protocol/PacketSerializer.cs') 'PacketSerializer.source.txt' 'shared-support'
$end = $serializer.IndexOf('        public static byte[] SerializeRadarLock(', [StringComparison]::Ordinal)
if ($end -lt 0) { throw 'Cannot extract aircraft serializer.' }
$codec = $serializer.Substring(0, $end)
$externalCodec = @'
        // Unrelated campaign codec boundaries; never exercised by aircraft cases.
        internal static FixtureCampaignPacket DeserializeCampaignEntityState(byte[] data) => throw new NotSupportedException("campaign boundary");
        internal static object DeserializeCampaignRuntimeSnapshot(byte[] data) => throw new NotSupportedException("campaign boundary");
'@
[IO.File]::WriteAllText((Join-Path $dest 'AircraftSerializer.cs'), $codec + "`n" + $externalCodec + "`n    }`n}`n")
$packets = Snapshot (Join-Path $repo 'src/Protocol/Packets.cs') 'Packets.source.txt' 'shared-support'
$motion = Between $packets '    public struct AircraftStatePacket' '    public struct MissileLaunchPacket'
[IO.File]::WriteAllText((Join-Path $dest 'AircraftStatePacket.cs'), "namespace TCAMultiplayer.Protocol {`n" + $motion + "`n}")
$null = Snapshot (Join-Path $PSScriptRoot 'HostOwnerRecoveryFixtureTests.cs') 'HostOwnerRecoveryFixtureTests.cs' 'fixture-and-doubles'
$null = Snapshot $PSCommandPath 'HostOwnerRecoveryFixture.ps1' 'runner'
$hashes | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $dest 'source-hashes.json')
$extractions | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $dest 'extraction-manifest.json')
@'
Exact extracted production methods are not rewritten. NativeViewSchedule,
NativeApplicationState, input gate/coverage, world records, actor codec, ammo
belt and store adapters execute as production C#. Engine objects, session,
transport, remote factory and unrelated dispatcher handlers are explicit doubles.
Damage binding/application is a boundary double: these tests do not prove damage
admission or native engine behavior. No game process, project build, package
restore, shared output, game copy, settings or personal cache is used.

When SourceDirectory is the frozen host-owner-guards-before directory, its old
IsNativeActorRestoring, EnsureAircraftSystems, dispatcher, scheduler, restore,
CaptureAmmo, CanRepairLocalAircraft, invalidation and PublishAircraftInputCoverage
run unchanged. The newly introduced HostRecovery and damage-lookup helpers and
other absent companion files come from SupportDirectory
and are marked shared-support in source-hashes.json. This is a controlled before/
after method regression, not an assertion that the entire historical project ran.
'@ | Set-Content -LiteralPath (Join-Path $dest 'boundary.txt')
$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
$refs = @(
    (Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'),
    'C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.7.2',
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
) | Where-Object { Test-Path -LiteralPath (Join-Path $_ 'mscorlib.dll') } | Select-Object -First 1
if (!$refs) { throw 'Could not locate .NET Framework 4.7.2 reference assemblies.' }
$exe = Join-Path $dest 'HostOwnerRecoveryFixture.exe'
$compiler = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest',
    '/define:HOST_OWNER_RECOVERY_FIXTURE', '/target:exe', "/out:$exe")
foreach ($name in @('mscorlib', 'System', 'System.Core')) { $compiler += "/reference:$refs/$name.dll" }
$compiler += @(Get-ChildItem -LiteralPath $dest -Filter '*.cs' | ForEach-Object FullName)
Push-Location -LiteralPath $dest
try {
    & $dotnet @compiler 2>&1 | Tee-Object -FilePath (Join-Path $dest 'compile.log')
    if ($LASTEXITCODE -ne 0) { throw "Fixture compilation failed: $LASTEXITCODE" }
    & $exe 2>&1 | Tee-Object -FilePath (Join-Path $dest 'results.log')
    $code = $LASTEXITCODE
    [ordered]@{ ExitCode = $code; Boundary = 'Exact source fixture with explicit engine/session/external adapter doubles; no native execution'; ExecutableSHA256 = (Get-FileHash -LiteralPath $exe).Hash } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dest 'result.json')
} finally { Pop-Location }
Write-Output "Evidence=$dest"
exit $code
