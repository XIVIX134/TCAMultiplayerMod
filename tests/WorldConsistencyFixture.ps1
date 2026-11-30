[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$EvidenceDirectory, [string]$MapSource)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$evidenceRoot = [IO.Path]::GetFullPath($EvidenceDirectory)
if ([IO.Path]::GetPathRoot($evidenceRoot) -ine 'C:\') { throw 'Fixture output must be isolated on C:.' }
$fixtureRoot = Join-Path $evidenceRoot ('world-fixture-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixtureRoot -Force | Out-Null
$snapshotRoot = Join-Path $fixtureRoot 'sources'
New-Item -ItemType Directory -Path $snapshotRoot | Out-Null
$inputFiles = @('src/Sync/NativeWorldMap.cs','src/Game/CampaignPvEManager.Consistency.cs',
    'src/Game/CampaignEntityStateManager.Consistency.cs','src/Game/CampaignReplicaLifetime.cs',
    'src/Game/CampaignEntityStateManager.cs','src/Game/CampaignPvEManager.cs','src/Protocol/Packets.cs','src/Sync/NativeWorldDamage.cs',
    'tests/Fixtures/WorldConsistencyFixture.cs.txt','tests/WorldConsistencyFixture.ps1')
# Hold every source open against concurrent writers/deletes before copying any
# bytes. Extraction, compilation and hashing then use only this C: snapshot.
$handles = @(); $origins = @()
try {
    foreach ($relative in $inputFiles) {
        $source = Join-Path $repository $relative
        if ($MapSource -and $relative -eq 'src/Sync/NativeWorldMap.cs') { $source = [IO.Path]::GetFullPath($MapSource) }
        $handles += [pscustomobject]@{ Relative = $relative; Source = $source
            Stream = [IO.File]::Open($source, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read) }
    }
    foreach ($input in $handles) {
        $destination = Join-Path $snapshotRoot (Split-Path $input.Relative -Leaf)
        $output = [IO.File]::Create($destination)
        try { $input.Stream.CopyTo($output) } finally { $output.Dispose() }
        $origins += [ordered]@{ RepositoryPath = $input.Relative; ReadFrom = $input.Source
            SHA256 = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash }
    }
} finally { foreach ($input in $handles) { $input.Stream.Dispose() } }
$origins | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $fixtureRoot 'input-snapshot.json')
foreach ($file in @('NativeWorldMap.cs','CampaignPvEManager.Consistency.cs','CampaignEntityStateManager.Consistency.cs','CampaignReplicaLifetime.cs')) {
    Copy-Item -LiteralPath (Join-Path $snapshotRoot $file) -Destination $fixtureRoot
}
Copy-Item -LiteralPath (Join-Path $snapshotRoot 'WorldConsistencyFixture.cs.txt') -Destination (Join-Path $fixtureRoot 'Fixture.cs')
# Link real production methods from the large managers too. The surrounding
# Unity/runtime dependencies are explicit doubles, not executed game code.
function Get-MethodSource([string]$source, [string]$signature) {
    $start = $source.IndexOf($signature, [StringComparison]::Ordinal)
    if ($start -lt 0) { throw "Missing production method: $signature" }
    $brace = $source.IndexOf('{', $start); $depth = 1; $end = $brace + 1
    while ($depth -gt 0 -and $end -lt $source.Length) {
        if ($source[$end] -eq '{') { $depth++ }
        if ($source[$end] -eq '}') { $depth-- }
        $end++
    }
    if ($depth -ne 0) { throw "Unbalanced production method: $signature" }
    return $source.Substring($start, $end - $start)
}
$entity = [IO.File]::ReadAllText((Join-Path $snapshotRoot 'CampaignEntityStateManager.cs'))
$runtime = [IO.File]::ReadAllText((Join-Path $snapshotRoot 'CampaignPvEManager.cs'))
$entitySignatures = @('private JVehicle2 FindMatchingClientVehicle(', 'private bool TryFindMatchingClientVehicle(',
    'private void BindClientVehicle(', 'internal bool EnsureClientReplica(', 'private void CleanupTimedOutClientEntities(',
    'private void DespawnClientEntity(', 'private void DespawnClientVehicle(', 'private static bool HasUsableVehiclePose(',
    'private void MarkClientVehicleDestroyed(', 'private static void DisableVehicleAutonomy(', 'private static void TrySetMember(')
$methods = $entitySignatures | ForEach-Object { Get-MethodSource $entity $_ }
$runtimeMethods = @('private void ApplyStrategicTargetState(') | ForEach-Object { Get-MethodSource $runtime $_ }
$extracted = 'using System; using System.Reflection; using Falcon.Targeting; using Falcon.Vehicles; using Falcon.Game2.Arena2; using TCAMultiplayer.Sync; using TCAMultiplayer.Protocol; using UnityEngine; namespace TCAMultiplayer.Game { public sealed partial class CampaignEntityStateManager { ' + ($methods -join "`n") + ' } public sealed partial class CampaignPvEManager { ' + ($runtimeMethods -join "`n") + ' } }'
[IO.File]::WriteAllText((Join-Path $fixtureRoot 'Extracted.cs'), $extracted)
$packets = [IO.File]::ReadAllText((Join-Path $snapshotRoot 'Packets.cs'))
$protocol = 'namespace TCAMultiplayer.Protocol { ' + (Get-MethodSource $packets 'public struct CampaignEntityStatePacket') + (Get-MethodSource $packets 'public struct TurretAimState') + ' }'
[IO.File]::WriteAllText((Join-Path $fixtureRoot 'ExtractedProtocol.cs'), $protocol)
$damage = [IO.File]::ReadAllText((Join-Path $snapshotRoot 'NativeWorldDamage.cs'))
$identity = 'using System.Collections.Generic; using UnityEngine; namespace TCAMultiplayer.Sync { internal sealed partial class NativeWorldReplication { ' + (Get-MethodSource $damage 'private static string PartKey(') + ' } }'
[IO.File]::WriteAllText((Join-Path $fixtureRoot 'ExtractedHierarchyIdentity.cs'), $identity)
$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } | Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
$references = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$compilerArgs = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest', '/nowarn:0649,0067', '/target:exe', "/out:$fixtureRoot/WorldFixture.exe")
if ($MapSource -and !([IO.File]::ReadAllText((Join-Path $snapshotRoot 'NativeWorldMap.cs')).Contains('AuditExtraCraterSlots'))) { $compilerArgs += '/define:BEFORE_MAP' }
foreach ($assembly in @('mscorlib','System','System.Core')) { $compilerArgs += "/reference:$references/$assembly.dll" }
$compilerArgs += @(Get-ChildItem -LiteralPath $fixtureRoot -Filter '*.cs' | ForEach-Object FullName)
$receipt = [ordered]@{
    Boundary = 'Exact production map and campaign adapters with managed Unity/native, map payload, world store and session doubles. No Unity execution, native gameplay, network or performance proof.'
    FixtureRoot = $fixtureRoot; Inputs = $origins; ExtractedEntityMembers = $entitySignatures
    Sources = @(Get-ChildItem -LiteralPath $fixtureRoot -Filter '*.cs' | Get-FileHash | Select-Object Path,Hash)
    CompilerPath = Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'; CompilerArguments = $compilerArgs
    CompilerSHA256 = (Get-FileHash -LiteralPath (Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll')).Hash
    References = @('mscorlib','System','System.Core' | ForEach-Object { Get-FileHash -LiteralPath (Join-Path $references ($_.ToString() + '.dll')) } | Select-Object Path,Hash)
    Compiler = @(); CompileExitCode = $null; Results = @(); ExitCode = $null; ExecutableSHA256 = $null
}
$receipt.Compiler = @(& $dotnet @compilerArgs 2>&1 | ForEach-Object { "$_" })
$compileExit = $LASTEXITCODE; $receipt.CompileExitCode = $compileExit; $receipt.Compiler | Write-Output
$receipt.Compiler | Set-Content -LiteralPath (Join-Path $fixtureRoot 'compile.log')
if ($compileExit -eq 0) {
    $receipt.ExecutableSHA256 = (Get-FileHash -LiteralPath (Join-Path $fixtureRoot 'WorldFixture.exe')).Hash
    $receipt.Results = @(& (Join-Path $fixtureRoot 'WorldFixture.exe') 2>&1 | ForEach-Object { "$_" })
    $receipt.ExitCode = $LASTEXITCODE; $receipt.Results | Write-Output
} else { $receipt.ExitCode = $compileExit }
$receipt.Results | Set-Content -LiteralPath (Join-Path $fixtureRoot 'results.log')
[IO.File]::WriteAllText((Join-Path $fixtureRoot 'receipt.json'), ($receipt | ConvertTo-Json -Depth 6))
Write-Output "Evidence: $fixtureRoot"
if ($receipt.ExitCode -ne 0) { throw "World fixture failed ($($receipt.ExitCode)); evidence: $fixtureRoot" }
