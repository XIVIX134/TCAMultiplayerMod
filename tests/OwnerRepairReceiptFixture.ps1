[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    # A frozen candidate source.zip. Leave empty for the current checkout.
    [string]$SourceZip
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$fixtureRoot = [IO.Path]::GetFullPath($OutputDirectory)
if ([IO.Path]::GetPathRoot($fixtureRoot) -ine 'C:\') { throw 'Every fixture/build output must be on C:.' }
if (Test-Path -LiteralPath $fixtureRoot) { throw 'Choose a fresh evidence directory.' }
$snapshotRoot = Join-Path $fixtureRoot 'inputs'
New-Item -ItemType Directory -Path $snapshotRoot -Force | Out-Null

$inputs = @(
    'src/Sync/NativeWorldReplication.cs', 'src/Sync/NativeWorldDamage.cs',
    'src/Sync/NativeWorldLocalRepair.cs', 'src/Sync/NativeApplicationState.cs',
    'src/Sync/ReplicatedWorld.cs', 'src/Sync/WorldSyncChannel.cs', 'src/Sync/WorldInput.cs',
    'src/Protocol/WorldDamageState.cs', 'src/Protocol/WorldScoreState.cs', 'src/Protocol/WorldCodec.cs',
    'src/Protocol/Packets.cs', 'src/Protocol/PacketSerializer.cs',
    'src/Protocol/PacketReader.cs', 'src/Protocol/PacketWriter.cs', 'src/Protocol/PacketType.cs',
    'src/Combat/ExplosionSyncSystem.cs', 'tests/TerminalDamageCaptureTests.cs',
    'tests/CanonicalExplosionPresentationTests.cs',
    'tests/CampaignTerminalCaptureFixture.cs', 'tests/CampaignTerminalCaptureFixture.ps1',
    'tests/OwnerRepairReceiptFixture.cs', 'tests/OwnerRepairReceiptFixture.ps1'
)
# Lock all checkout inputs together; frozen production bytes come directly from
# the zip. Never build the repository or edit the reused fixtures.
$handles = [Collections.Generic.List[object]]::new()
$zip = $null
$receipts = @()
try {
    if ($SourceZip) {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = [IO.Compression.ZipFile]::OpenRead([IO.Path]::GetFullPath($SourceZip))
    }
    foreach ($relative in $inputs) {
        if ($zip -and $relative.StartsWith('src/')) {
            $entry = @($zip.Entries | Where-Object { $_.FullName.Replace('\', '/') -eq $relative })
            if ($entry.Count -ne 1) { throw "Expected one zip entry for $relative" }
            $stream = $entry[0].Open()
            $origin = "$SourceZip!$relative"
        } else {
            $origin = Join-Path $repository $relative
            $stream = [IO.File]::Open($origin, 'Open', 'Read', 'Read')
        }
        $handles.Add([pscustomobject]@{ Relative = $relative; Origin = $origin; Stream = $stream })
    }
    foreach ($input in $handles) {
        $destination = Join-Path $snapshotRoot (Split-Path $input.Relative -Leaf)
        $output = [IO.File]::Open($destination, 'CreateNew', 'Write', 'None')
        try { $input.Stream.CopyTo($output) } finally { $output.Dispose() }
        $receipts += [ordered]@{ Relative = $input.Relative; Origin = $input.Origin; SHA256 = (Get-FileHash -LiteralPath $destination).Hash }
        (Get-Item -LiteralPath $destination).IsReadOnly = $true
    }
} finally {
    foreach ($handle in $handles) { $handle.Stream.Dispose() }
    if ($zip) { $zip.Dispose() }
}
$receipts | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $fixtureRoot 'source-hashes.json')
function Read-Input([string]$name) { [IO.File]::ReadAllText((Join-Path $snapshotRoot $name)) }
function Extract-Member([string]$source, [string]$signature) {
    $start = $source.IndexOf($signature, [StringComparison]::Ordinal)
    if ($start -lt 0) { throw "Missing production member: $signature" }
    $brace = $source.IndexOf('{', $start)
    $arrow = $source.IndexOf('=>', $start)
    if ($arrow -ge 0 -and $arrow -lt $brace) { $end = $source.IndexOf(';', $arrow) + 1 }
    else {
        $depth = 1; $end = $brace + 1
        while ($depth -gt 0 -and $end -lt $source.Length) {
            if ($source[$end] -eq '{') { $depth++ }
            if ($source[$end] -eq '}') { $depth-- }
            $end++
        }
        if ($depth -ne 0) { throw "Unbalanced member: $signature" }
    }
    $source.Substring($start, $end - $start)
}
function Write-Source([string]$name, [string]$content) { [IO.File]::WriteAllText((Join-Path $fixtureRoot $name), $content) }
function Replace-Once([string]$source, [string]$old, [string]$new) {
    if (($source.Split(@($old), [StringSplitOptions]::None)).Count -ne 2) { throw "Boundary changed: $old" }
    $source.Replace($old, $new)
}

# Reuse the existing fake-null/throwing-hierarchy doubles and player regressions.
# These replacements extend ONLY the boundary doubles in the isolated copy.
$native = Read-Input 'NativeWorldReplication.cs'
$support = Read-Input 'TerminalDamageCaptureTests.cs'
$support = Replace-Once $support 'private sealed class View { internal WorldRecord Record; internal Component Native; internal uint AppliedVersion; }' (Extract-Member $native 'private sealed class View')
$support = Replace-Once $support 'internal double HostTime = 0;' 'internal double HostTime = 0; internal bool HasClock = true;'
$support = Replace-Once $support 'internal ulong ResolveTargetId(Target target) => ReferenceEquals(target, null) ? 0UL : 90UL;' 'internal ulong ResolveTargetId(Target target) => ReferenceEquals(target, null) ? 0UL : _receiptTargetIds.TryGetValue(target, out var id) ? id : 90UL;'
$support = Replace-Once $support 'public UniAircraft Aircraft;' 'public UniAircraft Aircraft; public JVehicle2 Vehicle;'
$support = Replace-Once $support 'return Aircraft as T;' 'return (Aircraft as T) ?? (Vehicle as T);'
$support = Replace-Once $support 'public class JVehicle2 : Component { }' 'public class JVehicle2 : Component { public Damageable Damage; }'
$support = Replace-Once $support 'public enum GameState { InGame, Spawning, Respawning }' 'public enum GameState { InGame, Spawning, Respawning, CatchingUp, Lobby }'
$support = Replace-Once $support 'public static class PacketSerializer' 'public static partial class PacketSerializer'
$support = Replace-Once $support 'public static CampaignEntity DeserializeCampaignEntityState(byte[] bytes) => new CampaignEntity();' ''
Write-Source 'BoundaryAndPlayerTests.cs' $support

$capture = Extract-Member $native 'private void CaptureCampaignState('
$flight = Extract-Member $native 'private static bool IsFlightPhase('
Write-Source 'CampaignCapture.extracted.cs' @"
using System;
using Falcon.Targeting;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
namespace TCAMultiplayer.Sync { internal sealed partial class NativeWorldReplication {
$capture
$flight
} }
"@
# Execute the real receipt with the full damage adapter. Only the dispatcher
# is narrowed to Damage by the fixture; these production members are unchanged.
$repair = Read-Input 'NativeWorldLocalRepair.cs'
$receiptMembers = @(
    (Extract-Member $native 'private bool ApplyAndVerify('),
    (Extract-Member $native 'private bool IsCurrentView('),
    (Extract-Member $native 'private static void MarkNativeMismatch('),
    (Extract-Member $repair 'private void InvalidateRepairView('),
    (Extract-Member $repair 'private bool FinishLocalNativeRepair(')
) -join "`n"
Write-Source 'OwnerReceipt.extracted.cs' @"
using System;
using System.Collections.Generic;
using System.Linq;
using TCAMultiplayer.Protocol;
using UnityEngine;
namespace TCAMultiplayer.Sync {
$(Extract-Member $native 'internal sealed class NativeViewSchedule')
internal sealed partial class NativeWorldReplication {
$receiptMembers
} }
"@
$campaign = Replace-Once (Read-Input 'CampaignTerminalCaptureFixture.cs') 'private static void MarkNativeMismatch(View view) { }' ''
Write-Source 'CampaignTerminalCaptureFixture.cs' $campaign
$packets = Read-Input 'Packets.cs'
Write-Source 'CampaignPackets.extracted.cs' ("namespace TCAMultiplayer.Protocol {`n" +
    (Extract-Member $packets 'public struct TurretAimState') + "`n" +
    (Extract-Member $packets 'public struct CampaignEntityStatePacket') + "`n}")
$serializer = Read-Input 'PacketSerializer.cs'
$members = @(
    'public static byte[] SerializeCampaignEntityState(',
    'private static void WriteCampaignEntityStateFields(',
    'public static CampaignEntityStatePacket DeserializeCampaignEntityState(',
    'private static TurretAimState[] ReadTurretAimStates(',
    'private static string ReadOptionalString(',
    'private static T SafeRead<T>('
) | ForEach-Object { Extract-Member $serializer $_ }
Write-Source 'CampaignCodec.extracted.cs' ("using System; using System.IO;`nnamespace TCAMultiplayer.Protocol { public static partial class PacketSerializer {`n" +
    'private const string Tag = "[PacketSerializer]"; private static void LogWarning(string message) { }' + "`n" + ($members -join "`n") + "`n} }")
$vfx = Extract-Member (Read-Input 'ExplosionSyncSystem.cs') 'private void HandleAircraftDestructionVfxRaw('
Write-Source 'ExplosionHandler.extracted.cs' @"
using TCAMultiplayer.Core; using TCAMultiplayer.Protocol; using TCAMultiplayer.Sync; using UnityEngine;
namespace TCAMultiplayer.Combat { internal sealed partial class ExplosionSyncSystem {
$vfx
} }
"@
foreach ($name in @('NativeWorldDamage.cs', 'ReplicatedWorld.cs', 'WorldSyncChannel.cs', 'WorldInput.cs',
    'WorldDamageState.cs', 'WorldScoreState.cs', 'WorldCodec.cs', 'PacketReader.cs', 'PacketWriter.cs', 'PacketType.cs',
    'CanonicalExplosionPresentationTests.cs', 'NativeApplicationState.cs', 'OwnerRepairReceiptFixture.cs')) {
    Copy-Item -LiteralPath (Join-Path $snapshotRoot $name) -Destination $fixtureRoot
}
$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
$references = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$exe = Join-Path $fixtureRoot 'OwnerRepairReceiptFixture.exe'
$compilerArgs = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+',
    '/langversion:latest', '/define:TERMINAL_DAMAGE_FIXTURE,OWNER_REPAIR_RECEIPT_FIXTURE', '/target:exe', '/main:OwnerRepairReceiptFixture', "/out:$exe")
foreach ($assembly in @('mscorlib', 'System', 'System.Core')) { $compilerArgs += "/reference:$references/$assembly.dll" }
$compilerArgs += @(Get-ChildItem -LiteralPath $fixtureRoot -Filter '*.cs' | ForEach-Object { $_.FullName })
$compilerArgs | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixtureRoot 'compiler-arguments.json')
Get-ChildItem -LiteralPath $fixtureRoot -Filter '*.cs' | Get-FileHash -Algorithm SHA256 | Select-Object Path, Hash |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixtureRoot 'compiled-source-hashes.json')
& $dotnet @compilerArgs 2>&1 | Tee-Object -FilePath (Join-Path $fixtureRoot 'compile.log')
if ($LASTEXITCODE -ne 0) { throw "Fixture compilation failed: $LASTEXITCODE" }
& $exe 2>&1 | Tee-Object -FilePath (Join-Path $fixtureRoot 'results.log')
$testExitCode = $LASTEXITCODE
$lines = Get-Content -LiteralPath (Join-Path $fixtureRoot 'results.log')
[ordered]@{
    ExitCode = $testExitCode; Passed = @($lines | Where-Object { $_ -like 'PASS *' }).Count
    Failed = @($lines | Where-Object { $_ -like 'FAIL *' }).Count
    ExecutableSHA256 = (Get-FileHash -LiteralPath $exe).Hash
    SourceZip = $SourceZip; SourceZipSHA256 = $(if ($SourceZip) { (Get-FileHash -LiteralPath $SourceZip).Hash } else { $null })
    NativeExecution = $false; SharedBuildMutated = $false
    FocusedCounts = @($lines | Where-Object { $_ -like 'Owner repair receipt:*' })
    RetainedCounts = @($lines | Where-Object { $_ -like 'Campaign:*' -or $_ -match '^\d+ passed;' })
    Failures = @($lines | Where-Object { $_ -like 'FAIL *' })
    Boundaries = 'Actual full damage adapter, shared application receipt and exact View/ApplyAndVerify/IsCurrentView/InvalidateRepairView/FinishLocalNativeRepair extracts; full world/channel/input plus retained campaign/player suites. Unity fake-null/hierarchy, native impacts, aircraft factory, session/connection, actor projection and owner admission/scheduler are doubles. Dispatcher narrows to actual ApplyDamageState. No native game or complete owner scheduler execution.'
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixtureRoot 'result.json')
Write-Output "Evidence=$fixtureRoot"
exit $testExitCode
