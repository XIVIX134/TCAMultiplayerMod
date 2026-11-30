[CmdletBinding()]
param(
    [string]$EvidenceDirectory = 'C:/Users/Asser/.t3/archives/TinyCombatArenaMP/consistency-repair-2026-10-24/terminal-campaign',
    # Optional flat snapshot containing the three saved campaign/dispatcher files.
    [string]$SourceDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$allowedRoot = [IO.Path]::GetFullPath('C:/Users/Asser/.t3/archives/TinyCombatArenaMP/consistency-repair-2026-10-24/terminal-campaign')
$evidenceRoot = [IO.Path]::GetFullPath($EvidenceDirectory).TrimEnd('\')
if ($evidenceRoot -ine $allowedRoot -and !$evidenceRoot.StartsWith($allowedRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw "Fixture outputs must remain under $allowedRoot"
}
$fixtureRoot = Join-Path $evidenceRoot ('fixture-' + [Guid]::NewGuid().ToString('N'))
$snapshotRoot = Join-Path $fixtureRoot 'sources'
New-Item -ItemType Directory -Path $snapshotRoot -Force | Out-Null

# Hold every source input open together before copying any bytes. FileShare.Read
# prevents concurrent writers/deleters from mixing revisions within this snapshot.
# Include the runner and managed boundaries in the same immutable input receipt.
$inputs = @(
    'src/Game/CampaignEntityStateManager.cs', 'src/Game/CampaignEntityStateManager.Consistency.cs',
    'src/Game/CampaignReplicaLifetime.cs', 'src/Sync/NativeWorldReplication.cs',
    'src/Sync/NativeWorldJoining.cs', 'src/Sync/NativeApplicationState.cs', 'src/Sync/ReplicatedWorld.cs',
    'src/Protocol/Packets.cs', 'src/Protocol/PacketSerializer.cs',
    'src/Protocol/PacketReader.cs', 'src/Protocol/PacketWriter.cs',
    'tests/TerminalCampaignConsistencyFixture.ps1', 'tests/Fixtures/TerminalCampaignConsistencyFixture.cs.txt'
)
$openInputs = [Collections.Generic.List[object]]::new()
$snapshotStarted = [DateTime]::UtcNow.ToString('o')
try {
    foreach ($relative in $inputs) {
        $source = Join-Path $repository $relative
        if ($SourceDirectory -and (Split-Path $relative -Leaf) -in @('CampaignEntityStateManager.cs', 'CampaignEntityStateManager.Consistency.cs', 'NativeWorldReplication.cs')) {
            $source = Join-Path $SourceDirectory (Split-Path $relative -Leaf)
        }
        $stream = [IO.File]::Open($source, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        $openInputs.Add([pscustomobject]@{ Relative = $relative; Source = $source; Stream = $stream })
    }
    $allInputsLocked = [DateTime]::UtcNow.ToString('o')
    $origins = @(foreach ($inputFile in $openInputs) {
        $destination = Join-Path $snapshotRoot (Split-Path $inputFile.Relative -Leaf)
        $output = [IO.File]::Open($destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $inputFile.Stream.CopyTo($output) } finally { $output.Dispose() }
        $inputFile.Stream.Position = 0
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $lockedHash = [BitConverter]::ToString($sha.ComputeHash($inputFile.Stream)).Replace('-', '') }
        finally { $sha.Dispose() }
        $copiedHash = (Get-FileHash -LiteralPath $destination).Hash
        if ($lockedHash -cne $copiedHash) { throw "Snapshot hash mismatch: $($inputFile.Relative)" }
        (Get-Item -LiteralPath $destination).IsReadOnly = $true
        [ordered]@{ RepositoryPath = $inputFile.Relative; ReadFrom = $inputFile.Source; Snapshot = $destination; Bytes = $inputFile.Stream.Length; SHA256 = $copiedHash }
    })
    $snapshotCompleted = [DateTime]::UtcNow.ToString('o')
} finally {
    foreach ($inputFile in $openInputs) { $inputFile.Stream.Dispose() }
}
$inputReceiptPath = Join-Path $fixtureRoot 'input-snapshot.json'
[IO.File]::WriteAllText($inputReceiptPath, ([ordered]@{
    SnapshotStartedUtc = $snapshotStarted; AllInputsLockedUtc = $allInputsLocked; SnapshotCompletedUtc = $snapshotCompleted
    FileShare = 'Read'; ConcurrentlyHeldSourceHandles = $openInputs.Count; Inputs = $origins
} | ConvertTo-Json -Depth 6))
(Get-Item -LiteralPath $inputReceiptPath).IsReadOnly = $true

# Copy exact bodies, including the complete dispatch switch and scheduler. The
# declarations/Unity boundaries live in the fixture, not rewritten algorithms.
function Get-MemberSource([string]$source, [string]$signature) {
    $start = $source.IndexOf($signature, [StringComparison]::Ordinal)
    if ($start -lt 0) { throw "Missing production member: $signature" }
    $brace = $source.IndexOf('{', $start)
    $arrow = $source.IndexOf('=>', $start)
    if ($arrow -ge 0 -and ($brace -lt 0 -or $arrow -lt $brace)) {
        $end = $source.IndexOf(';', $arrow) + 1
    } else {
        $depth = 1; $end = $brace + 1
        while ($depth -gt 0 -and $end -lt $source.Length) {
            if ($source[$end] -eq '{') { $depth++ }
            if ($source[$end] -eq '}') { $depth-- }
            $end++
        }
        if ($depth -ne 0) { throw "Unbalanced production member: $signature" }
    }
    $source.Substring($start, $end - $start)
}
function Read-Source([string]$file) { [IO.File]::ReadAllText((Join-Path $snapshotRoot $file)) }
$entity = Read-Source 'CampaignEntityStateManager.cs'
$native = Read-Source 'NativeWorldReplication.cs'
$joining = Read-Source 'NativeWorldJoining.cs'
$codec = Read-Source 'PacketSerializer.cs'
$packets = Read-Source 'Packets.cs'
$entitySignatures = @(
    'private bool TrySpendSpawnBudget(', 'public UniAircraft GetAircraft(', 'public JVehicle2 GetVehicle(', 'public Target GetTarget(',
    'public void HandleStatePacket(', 'private void HandleVehicleStatePacket(', 'private void ApplyVehicleState(',
    'private void QueueClientEntitySpawn(', 'private void ProcessPendingAircraftSpawns(', 'private void SpawnClientEntity(',
    'private static void ApplyNavLights(', 'private JVehicle2 FindMatchingClientVehicle(', 'private void RefreshBindScanCache(',
    'private JVehicle2 SpawnClientVehicle(', 'private void MakeVehiclePuppet(', 'private static void ConfigureClientVehiclePuppet(',
    'private static void DisableVehicleAutonomy(', 'private static void TrySetMember(', 'private void BindClientVehicle(',
    'private static bool ShouldTrackClientVehicle(', 'private static bool HasUsableVehiclePose(', 'private void MarkClientVehicleDestroyed(',
    'private void CleanupTimedOutClientEntities(', 'private void DespawnClientEntity(', 'private void DespawnClientVehicle(',
    'internal bool EnsureClientReplica(', 'internal void RemoveClientReplica(', 'private static JFaction ResolveFaction(',
    'private static InterpolationSample ToInterpolationSample(', 'private static InterpolationBuffer CreateInterpolationBuffer(',
    'private sealed class ClientEntityState :', 'private sealed class ClientVehicleState :'
)
$nativeSignatures = @(
    'private sealed class View', 'private void OnRecord(', 'private void UpdateNativeViews(', 'private static bool RequiresNativeBirth(',
    'private bool ApplyAndVerify(', 'private bool IsCurrentView(', 'private static bool DeferNativeApplication(',
    'private static void MarkNativeMismatch(', 'private bool TryApply(', 'private void BindTarget(',
    'internal ulong ResolveTargetId(', 'internal Target ResolveTarget('
)
$entityMembers = @($entitySignatures | ForEach-Object { Get-MemberSource $entity $_ })
if ($entity.Contains('private bool TryFindMatchingClientVehicle(')) {
    $entityMembers += Get-MemberSource $entity 'private bool TryFindMatchingClientVehicle('
}
foreach ($constant in @('Tag', 'DestroyedVehicleRetentionSeconds')) {
    $match = [regex]::Match($entity, '(?m)^\s*private const (?:string|float) ' + $constant + ' = [^;]+;')
    if (!$match.Success) { throw "Missing production constant $constant" }
    $entityMembers += $match.Value
}
$nativeMembers = @($nativeSignatures | ForEach-Object { Get-MemberSource $native $_ })
$nativeMembers += Get-MemberSource $joining 'internal bool JoinBaselineApplied('
$nativeMembers += Get-MemberSource $joining 'private bool IsLocalAircraftRecord('
$using = 'using System; using System.IO; using System.Linq; using System.Collections.Generic; using System.Reflection; using Falcon; using Falcon.Damage; using Falcon.Factions; using Falcon.Targeting; using Falcon.UniversalAircraft; using Falcon.Vehicles; using TCAMultiplayer.Core; using TCAMultiplayer.Game; using TCAMultiplayer.Protocol; using TCAMultiplayer.Sync; using UnityEngine;'
$extracted = $using + "`nnamespace TCAMultiplayer.Game { public sealed partial class CampaignEntityStateManager {`n" + ($entityMembers -join "`n") + "`n} }`nnamespace TCAMultiplayer.Sync {`n" + (Get-MemberSource $native 'internal sealed class NativeViewSchedule') + "`ninternal sealed partial class NativeWorldReplication {`n" + ($nativeMembers -join "`n") + "`n} }"
[IO.File]::WriteAllText((Join-Path $fixtureRoot 'ExtractedAdapters.cs'), $extracted)
$codecSignatures = @('private static T SafeRead<T>(', 'public static byte[] SerializeCampaignEntityState(', 'private static void WriteCampaignEntityStateFields(', 'public static CampaignEntityStatePacket DeserializeCampaignEntityState(', 'private static TurretAimState[] ReadTurretAimStates(', 'private static string ReadOptionalString(')
$protocol = $using + "`nnamespace TCAMultiplayer.Protocol {`n" + (Get-MemberSource $packets 'public struct CampaignEntityStatePacket') + "`n" + (Get-MemberSource $packets 'public struct TurretAimState') + "`npublic static partial class PacketSerializer {`n" + (($codecSignatures | ForEach-Object { Get-MemberSource $codec $_ }) -join "`n") + "`n} }"
[IO.File]::WriteAllText((Join-Path $fixtureRoot 'ExtractedProtocol.cs'), $protocol)
foreach ($file in @('CampaignEntityStateManager.Consistency.cs', 'CampaignReplicaLifetime.cs', 'NativeApplicationState.cs', 'ReplicatedWorld.cs', 'PacketReader.cs', 'PacketWriter.cs')) {
    Copy-Item -LiteralPath (Join-Path $snapshotRoot $file) -Destination $fixtureRoot
}
Copy-Item -LiteralPath (Join-Path $snapshotRoot 'TerminalCampaignConsistencyFixture.cs.txt') -Destination (Join-Path $fixtureRoot 'Fixture.cs')
$missingTerminalApi = !(Read-Source 'CampaignEntityStateManager.Consistency.cs').Contains('EnsureTerminalClientReplica(')
$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } | Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
$references = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$compilerArgs = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest', '/nowarn:0649,0067', '/target:exe', "/out:$fixtureRoot/TerminalCampaignFixture.exe")
if ($missingTerminalApi) { $compilerArgs += '/define:BEFORE_TERMINAL_API' }
foreach ($assembly in @('mscorlib', 'System', 'System.Core')) { $compilerArgs += "/reference:$references/$assembly.dll" }
$compilerArgs += @(Get-ChildItem -LiteralPath $fixtureRoot -Filter '*.cs' | ForEach-Object FullName)
$receipt = [ordered]@{
    Boundary = 'Exact production campaign adapters, packet codec, world store, dispatcher, scheduler, application receipts and join readback; managed Unity/native/controller/AircraftSpawner doubles only. Spawner root ownership is a double, not production spawner execution. No game, network, or performance proof.'
    FixtureRoot = $fixtureRoot; MissingTerminalApi = $missingTerminalApi; Inputs = @($origins)
    InputSnapshotReceipt = $inputReceiptPath; InputSnapshotReceiptSHA256 = (Get-FileHash -LiteralPath $inputReceiptPath).Hash
    Sources = @(Get-ChildItem -LiteralPath $fixtureRoot -Filter '*.cs' | Get-FileHash | Select-Object Path,Hash)
    ExtractedEntityMembers = $entitySignatures; ExtractedDispatcherMembers = $nativeSignatures
    Compiler = @(); Results = @(); ExitCode = $null; Passed = 0; Failed = 0; ExecutableSHA256 = $null; SourceIntegrityAfterRun = @()
}
Get-ChildItem -LiteralPath $fixtureRoot -Filter '*.cs' | ForEach-Object { $_.IsReadOnly = $true }
$receipt.Compiler = @(& $dotnet @compilerArgs 2>&1 | ForEach-Object { "$_" })
$compileExit = $LASTEXITCODE; $receipt.Compiler | Write-Output
if ($compileExit -eq 0) {
    $receipt.ExecutableSHA256 = (Get-FileHash -LiteralPath (Join-Path $fixtureRoot 'TerminalCampaignFixture.exe')).Hash
    $receipt.Results = @(& (Join-Path $fixtureRoot 'TerminalCampaignFixture.exe') 2>&1 | ForEach-Object { "$_" })
    $receipt.ExitCode = $LASTEXITCODE; $receipt.Results | Write-Output
} else { $receipt.ExitCode = $compileExit }
$receipt.Passed = @($receipt.Results | Where-Object { $_ -cmatch '^PASS ' }).Count
$receipt.Failed = @($receipt.Results | Where-Object { $_ -cmatch '^FAIL ' }).Count
$receipt.SourceIntegrityAfterRun = @(foreach ($source in $receipt.Sources) {
    $hash = (Get-FileHash -LiteralPath $source.Path).Hash
    [ordered]@{ Path = $source.Path; SHA256 = $hash; Unchanged = $hash -ceq $source.Hash }
})
if (@($receipt.SourceIntegrityAfterRun | Where-Object { !$_.Unchanged }).Count -gt 0) { $receipt.ExitCode = 2 }
[IO.File]::WriteAllText((Join-Path $fixtureRoot 'receipt.json'), ($receipt | ConvertTo-Json -Depth 7))
Write-Output "Evidence: $fixtureRoot"
if ($receipt.ExitCode -ne 0) { throw "Terminal campaign fixture failed ($($receipt.ExitCode)); evidence: $fixtureRoot" }
