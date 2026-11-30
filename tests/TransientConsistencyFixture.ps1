param(
    [string]$SourceDirectory,
    [Parameter(Mandatory = $true)][string]$OutputDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$loadedRunner = $MyInvocation.MyCommand.ScriptBlock.Ast.Extent.Text
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$SourceDirectory) { $SourceDirectory = Join-Path $repository 'src/Sync' }
$SourceDirectory = [IO.Path]::GetFullPath($SourceDirectory)
$sourceRepository = [IO.Path]::GetFullPath((Join-Path $SourceDirectory '../..'))
if ($SourceDirectory.TrimEnd('\', '/') -ine (Join-Path $sourceRepository 'src/Sync').TrimEnd('\', '/')) {
    throw 'SourceDirectory must be the src/Sync directory of one complete source tree.'
}
$fixtureRoot = [IO.Path]::GetFullPath($OutputDirectory)
if ([IO.Path]::GetPathRoot($fixtureRoot) -ine 'C:\') { throw 'All fixture artifacts must be on C:.' }
if (Test-Path -LiteralPath $fixtureRoot) { throw 'Use a fresh evidence directory.' }
New-Item -ItemType Directory -Path $fixtureRoot | Out-Null

# Exact production adapter methods, with only Unity/native/session boundaries
# doubled. This deliberately excludes unrelated firing admission and host capture.
function Read-Member([string]$source, [string]$name) {
    $pattern = '(?m)^        (?:private|internal|public) (?:static )?(?:sealed class ' + [regex]::Escape($name) + '\b|[^\r\n=]+\b' + [regex]::Escape($name) + '\()'
    $matches = [regex]::Matches($source, $pattern)
    if ($matches.Count -eq 0) { throw "Missing production member $name" }
    foreach ($match in $matches) {
        $open = $source.IndexOf('{', $match.Index)
        $arrow = $source.IndexOf('=>', $match.Index)
        if ($arrow -ge 0 -and $arrow -lt $open) {
            $end = $source.IndexOf(';', $arrow) + 1
        } else {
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
$members = [ordered]@{
    'NativeWorldMunitions.cs' = @('MunitionBody', 'ApplyMunition', 'AttachMunitionPresentation', 'TrackMunitionView', 'RetireMunitionView', 'DestroyTransientAllocation', 'ResolveTransientTarget', 'ResolveTransientNativeTarget', 'FiniteTransient', 'ApplyTransientEffect', 'RejectPredictedMunition', 'UpdateMunitions')
    'NativeWorldBullets.cs' = @('BulletBody', 'ApplyBullet', 'AdvanceBallistic', 'RetireBulletView', 'ReleaseReusedBullet', 'RejectPredictedBullet', 'UpdateBullets', 'TryPlayBulletEffect')
    'NativeWorldCountermeasures.cs' = @('CountermeasureBody', 'ApplyCountermeasure', 'CreateCountermeasure', 'CountermeasureMatches', 'RetireCountermeasureView', 'RemoveCountermeasurePrediction', 'UpdateCombat')
    'NativeWorldReplication.cs' = @('ApplyAndVerify', 'IsCurrentView', 'DeferNativeApplication', 'MarkNativeMismatch')
}
$copies = @('src/Sync/RemoteCampaignMissile.cs', 'src/Sync/InterpolationBuffer.cs', 'src/Sync/ReplicatedWorld.cs',
    'src/Sync/NativeApplicationState.cs', 'src/Protocol/WorldMotionState.cs', 'src/Protocol/PacketReader.cs',
    'src/Protocol/PacketWriter.cs', 'tests/TransientConsistencyFixture.cs')
$inputPaths = [ordered]@{}
foreach ($name in $members.Keys) { $inputPaths['src/Sync/' + $name] = Join-Path $SourceDirectory $name }
foreach ($relative in $copies) {
    $inputPaths[$relative] = Join-Path $(if ($relative.StartsWith('tests/')) { $repository } else { $sourceRepository }) $relative
}
$inputPaths['tests/TransientConsistencyFixture.ps1'] = $PSCommandPath
$captured = @{}
$handles = [ordered]@{}
$hashes = @()
try {
    # Keep all input handles open together, denying writes/deletes. This captures
    # one consistent set even when other workers are editing the source tree.
    foreach ($entry in $inputPaths.GetEnumerator()) {
        $handles[$entry.Key] = [IO.File]::Open($entry.Value, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    }
    $lockedAt = [DateTime]::UtcNow.ToString('o')
    foreach ($entry in $handles.GetEnumerator()) {
        $buffer = [IO.MemoryStream]::new()
        try { $entry.Value.CopyTo($buffer); $captured[$entry.Key] = $buffer.ToArray() }
        finally { $buffer.Dispose() }
        $snapshot = Join-Path $fixtureRoot ('inputs/' + $entry.Key)
        New-Item -ItemType Directory -Path (Split-Path $snapshot) -Force | Out-Null
        [IO.File]::WriteAllBytes($snapshot, $captured[$entry.Key])
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $hash = [BitConverter]::ToString($sha.ComputeHash($captured[$entry.Key])).Replace('-', '') }
        finally { $sha.Dispose() }
        $hashes += [ordered]@{ RelativePath = $entry.Key; Source = $inputPaths[$entry.Key]; Snapshot = $snapshot; SHA256 = $hash; Bytes = $captured[$entry.Key].Length }
    }
} finally { foreach ($handle in $handles.Values) { $handle.Dispose() } }
if ([Text.Encoding]::UTF8.GetString($captured['tests/TransientConsistencyFixture.ps1']).TrimStart([char]0xFEFF) -cne $loadedRunner) {
    throw 'Runner changed after PowerShell loaded it; discard this incomplete capture and retry from a fresh snapshot.'
}
$hashes | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $fixtureRoot 'source-hashes.json')
[ordered]@{ LockedAtUtc = $lockedAt; SourceRepository = $sourceRepository; FixtureRepository = $repository;
    Policy = 'All inputs held concurrently with FileShare.Read; extraction and copies use those captured bytes only.';
    Boundary = 'Extracted production adapters and verification receipts with managed native/session doubles; no native runtime proof.' } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixtureRoot 'snapshot.json')
foreach ($entry in $members.GetEnumerator()) {
    $bytes = $captured['src/Sync/' + $entry.Key]
    $source = [Text.Encoding]::UTF8.GetString($bytes).TrimStart([char]0xFEFF)
    [IO.File]::WriteAllBytes((Join-Path $fixtureRoot ($entry.Key + '.source.txt')), $bytes)
    $selected = @($entry.Value | ForEach-Object { Read-Member $source $_ }) -join "`n"
    if ($entry.Key -eq 'NativeWorldBullets.cs' -and $source -match '\bBulletAge\(') {
        $selected += "`n" + (Read-Member $source 'BulletAge')
    }
    $usings = $source.Substring(0, $source.IndexOf('namespace TCAMultiplayer.Sync'))
    [IO.File]::WriteAllText((Join-Path $fixtureRoot $entry.Key), $usings + "namespace TCAMultiplayer.Sync { internal sealed partial class NativeWorldReplication {`n" + $selected + "`n} }")
}
foreach ($relative in $copies) {
    [IO.File]::WriteAllBytes((Join-Path $fixtureRoot (Split-Path $relative -Leaf)), $captured[$relative])
}
[IO.File]::WriteAllBytes((Join-Path $fixtureRoot 'TransientConsistencyFixture.ps1'), $captured['tests/TransientConsistencyFixture.ps1'])
$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
$references = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$compilerArgs = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+',
    '/langversion:latest', '/define:TRANSIENT_CONSISTENCY_FIXTURE', '/target:exe', "/out:$fixtureRoot/TransientConsistencyFixture.exe")
$referencePaths = @('mscorlib', 'System', 'System.Core' | ForEach-Object { Join-Path $references ($_.ToString() + '.dll') })
foreach ($path in $referencePaths) { $compilerArgs += "/reference:$path" }
$compilerSources = @(Get-ChildItem -LiteralPath $fixtureRoot -Filter '*.cs' | Sort-Object Name | ForEach-Object FullName)
$compilerArgs += $compilerSources
$compileHandles = @()
try {
    foreach ($path in $compilerSources) { $compileHandles += [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read) }
    @($compilerSources | ForEach-Object { [ordered]@{ Path = $_; SHA256 = (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash } }) |
        ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $fixtureRoot 'compiler-inputs.json')
    [ordered]@{ Dotnet = $dotnet; SDK = $sdk.Name; Arguments = $compilerArgs;
        CompilerSHA256 = (Get-FileHash -LiteralPath $compilerArgs[0] -Algorithm SHA256).Hash;
        References = @($referencePaths | ForEach-Object { [ordered]@{ Path = $_; SHA256 = (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash } }) } |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $fixtureRoot 'compiler.json')
    & $dotnet @compilerArgs 2>&1 | Tee-Object -FilePath (Join-Path $fixtureRoot 'compile.log')
    $compileExitCode = $LASTEXITCODE
} finally { foreach ($handle in $compileHandles) { $handle.Dispose() } }
if ($compileExitCode -ne 0) {
    [ordered]@{ Stage = 'compile'; ExitCode = $compileExitCode } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixtureRoot 'result.json')
    throw "Fixture compilation failed: $compileExitCode"
}
$runtime = (& $dotnet --list-runtimes | Where-Object { $_ -like 'Microsoft.NETCore.App *' } | Select-Object -Last 1) -split ' '
@{ runtimeOptions = @{ framework = @{ name = 'Microsoft.NETCore.App'; version = $runtime[1] } } } |
    ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $fixtureRoot 'TransientConsistencyFixture.runtimeconfig.json')
& $dotnet (Join-Path $fixtureRoot 'TransientConsistencyFixture.exe') 2>&1 | Tee-Object -FilePath (Join-Path $fixtureRoot 'results.log')
$testExitCode = $LASTEXITCODE
[ordered]@{ Stage = 'tests'; ExitCode = $testExitCode; CompileExitCode = $compileExitCode;
    ExecutableSHA256 = (Get-FileHash -LiteralPath (Join-Path $fixtureRoot 'TransientConsistencyFixture.exe')).Hash;
    SourceManifestSHA256 = (Get-FileHash -LiteralPath (Join-Path $fixtureRoot 'source-hashes.json')).Hash;
    CompilerInputsSHA256 = (Get-FileHash -LiteralPath (Join-Path $fixtureRoot 'compiler-inputs.json')).Hash;
    ResultsSHA256 = (Get-FileHash -LiteralPath (Join-Path $fixtureRoot 'results.log')).Hash } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixtureRoot 'result.json')
Write-Output "Evidence=$fixtureRoot"
exit $testExitCode
