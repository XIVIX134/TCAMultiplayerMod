param(
    [string]$SourceDirectory,
    [string]$SourceArchive,
    [Parameter(Mandatory = $true)][string]$OutputDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$loadedRunner = $MyInvocation.MyCommand.ScriptBlock.Ast.Extent.Text
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if ($SourceDirectory -and $SourceArchive) { throw 'Choose SourceDirectory or SourceArchive.' }
if (!$SourceDirectory -and !$SourceArchive) { $SourceDirectory = Join-Path $repository 'src/Sync' }
if ($SourceDirectory) {
    $SourceDirectory = [IO.Path]::GetFullPath($SourceDirectory)
    $sourceRepository = [IO.Path]::GetFullPath((Join-Path $SourceDirectory '../..'))
    if ($SourceDirectory.TrimEnd('\', '/') -ine (Join-Path $sourceRepository 'src/Sync').TrimEnd('\', '/')) {
        throw 'SourceDirectory must be src/Sync in one source tree.'
    }
} else { $SourceArchive = [IO.Path]::GetFullPath($SourceArchive); $sourceRepository = $SourceArchive }
$fixtureRoot = [IO.Path]::GetFullPath($OutputDirectory)
if ([IO.Path]::GetPathRoot($fixtureRoot) -ine 'C:\') { throw 'Keep isolated fixture artifacts on C:.' }
if (Test-Path -LiteralPath $fixtureRoot) { throw 'Use a fresh evidence directory.' }
New-Item -ItemType Directory -Path $fixtureRoot | Out-Null

function Hash-Bytes([byte[]]$bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') } finally { $sha.Dispose() }
}
# Each member is copied as one unmodified source span. No clock fields, age
# expressions, capture assignments or compatibility helpers are synthesized.
function Read-Member([string]$source, [string]$name, [string]$relative) {
    $pattern = '(?m)^        (?:private|internal|public) (?:static )?(?:sealed class ' + [regex]::Escape($name) + '\b|[^\r\n=]+\b' + [regex]::Escape($name) + '\()'
    $matches = [regex]::Matches($source, $pattern)
    if ($matches.Count -eq 0) {
        if ($name -eq 'BulletAge') { return } # Absent in the genuine baseline.
        throw "Missing production member $relative::$name"
    }
    foreach ($match in $matches) {
        $open = $source.IndexOf('{', $match.Index)
        $arrow = $source.IndexOf('=>', $match.Index)
        if ($arrow -ge 0 -and ($open -lt 0 -or $arrow -lt $open)) {
            $end = $source.IndexOf(';', $arrow) + 1
        } else {
            $depth = 1; $end = $open + 1
            while ($depth -gt 0 -and $end -lt $source.Length) {
                if ($source[$end] -eq '{') { $depth++ }
                if ($source[$end] -eq '}') { $depth-- }
                $end++
            }
            if ($depth -ne 0) { throw "Unclosed production member $name" }
        }
        $span = $source.Substring($match.Index, $end - $match.Index)
        $script:extractions.Add([ordered]@{ Source = $relative; Member = $name; Offset = $match.Index;
            Length = $span.Length; Line = 1 + ([regex]::Matches($source.Substring(0, $match.Index), "`n")).Count;
            SHA256 = Hash-Bytes ([Text.Encoding]::UTF8.GetBytes($span)) })
        $span
    }
}
$members = [ordered]@{
    'NativeWorldBullets.cs' = @('BulletBody', 'CaptureBullet', 'CaptureBulletMotion', 'StepBullet', 'BulletAge',
        'CaptureBulletImpact', 'ApplyBullet', 'AdvanceBallistic', 'RetireBulletView', 'ReleaseReusedBullet',
        'RejectPredictedBullet', 'UpdateBullets', 'TryPlayBulletEffect')
    'NativeWorldMunitions.cs' = @('ResolveTransientTarget', 'FiniteTransient', 'ApplyTransientEffect', 'DestroyTransientAllocation')
    'NativeWorldReplication.cs' = @('View', 'ApplyAndVerify', 'IsCurrentView', 'DeferNativeApplication', 'MarkNativeMismatch')
}
$copies = @('src/Sync/ReplicatedWorld.cs', 'src/Sync/NativeApplicationState.cs', 'src/Protocol/WorldMotionState.cs',
    'src/Protocol/PacketReader.cs', 'src/Protocol/PacketWriter.cs')
$sourcePaths = @($members.Keys | ForEach-Object { 'src/Sync/' + $_ }) + $copies
$localPaths = [ordered]@{
    'tests/BulletLifetimeClockFixture.cs' = Join-Path $PSScriptRoot 'BulletLifetimeClockFixture.cs'
    'tests/BulletLifetimeClockFixture.ps1' = $PSCommandPath
    'reference/TransientConsistencyFixture.cs' = Join-Path $PSScriptRoot 'TransientConsistencyFixture.cs'
    'reference/TransientConsistencyFixture.ps1' = Join-Path $PSScriptRoot 'TransientConsistencyFixture.ps1'
}
$handles = [ordered]@{}; $captured = @{}; $origins = @{}; $hashes = @(); $archiveHash = $null
try {
    foreach ($entry in $localPaths.GetEnumerator()) {
        $handles[$entry.Key] = [IO.File]::Open($entry.Value, 'Open', 'Read', 'Read'); $origins[$entry.Key] = $entry.Value
    }
    if ($SourceArchive) {
        Add-Type -AssemblyName System.IO.Compression
        $handles['archive'] = [IO.File]::Open($SourceArchive, 'Open', 'Read', 'Read')
    } else {
        foreach ($relative in $sourcePaths) {
            $path = Join-Path $sourceRepository $relative
            $handles[$relative] = [IO.File]::Open($path, 'Open', 'Read', 'Read'); $origins[$relative] = $path
        }
    }
    $lockedAt = [DateTime]::UtcNow.ToString('o')
    foreach ($entry in $handles.GetEnumerator()) {
        $buffer = [IO.MemoryStream]::new()
        try { $entry.Value.CopyTo($buffer); $captured[$entry.Key] = $buffer.ToArray() } finally { $buffer.Dispose() }
    }
    if ($SourceArchive) {
        $archiveHash = Hash-Bytes $captured['archive']
        $zipBytes = [IO.MemoryStream]::new($captured['archive'])
        $zip = [IO.Compression.ZipArchive]::new($zipBytes, [IO.Compression.ZipArchiveMode]::Read)
        try {
            foreach ($relative in $sourcePaths) {
                $entry = $zip.GetEntry($relative)
                if (!$entry) { throw "Archive missing $relative" }
                $stream = $entry.Open(); $buffer = [IO.MemoryStream]::new()
                try { $stream.CopyTo($buffer); $captured[$relative] = $buffer.ToArray() }
                finally { $stream.Dispose(); $buffer.Dispose() }
                $origins[$relative] = $SourceArchive + '::' + $relative
            }
        } finally { $zip.Dispose(); $zipBytes.Dispose() }
        [IO.File]::WriteAllBytes((Join-Path $fixtureRoot 'source.zip'), $captured['archive'])
        $captured.Remove('archive')
    }
    foreach ($relative in ($captured.Keys | Sort-Object)) {
        $snapshot = Join-Path $fixtureRoot ('inputs/' + $relative)
        New-Item -ItemType Directory -Path (Split-Path $snapshot) -Force | Out-Null
        [IO.File]::WriteAllBytes($snapshot, $captured[$relative])
        $hashes += [ordered]@{ RelativePath = $relative; Source = $origins[$relative]; Snapshot = $snapshot;
            SHA256 = Hash-Bytes $captured[$relative]; Bytes = $captured[$relative].Length }
    }
} finally { foreach ($handle in $handles.Values) { $handle.Dispose() } }
if ([Text.Encoding]::UTF8.GetString($captured['tests/BulletLifetimeClockFixture.ps1']).TrimStart([char]0xFEFF) -cne $loadedRunner) {
    throw 'Runner changed after loading; retain this failed capture and retry in a fresh directory.'
}
$hashes | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $fixtureRoot 'source-hashes.json')
[ordered]@{ LockedAtUtc = $lockedAt; Source = $sourceRepository; SourceArchiveSHA256 = $archiveHash;
    Policy = 'Concurrent FileShare.Read input handles; compile only captured bytes; identical boundary fixture for baseline and candidate.';
    Boundary = 'Managed instrumented native/session boundaries; exact extracted production step, apply, capture, retirement and receipts. Not Unity proof.' } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixtureRoot 'snapshot.json')
$script:extractions = [Collections.Generic.List[object]]::new()
$usings = "using System; using System.Collections.Generic; using System.Linq; using Falcon; using Falcon.Weapons; using Falcon.Targeting; using TCAMultiplayer.Protocol; using UnityEngine; using Object = UnityEngine.Object;`n"
foreach ($entry in $members.GetEnumerator()) {
    $relative = 'src/Sync/' + $entry.Key
    $source = [Text.Encoding]::UTF8.GetString($captured[$relative]).TrimStart([char]0xFEFF)
    $selected = @($entry.Value | ForEach-Object { Read-Member $source $_ $relative }) -join "`n"
    [IO.File]::WriteAllText((Join-Path $fixtureRoot $entry.Key), $usings + "namespace TCAMultiplayer.Sync { internal sealed partial class NativeWorldReplication {`n" + $selected + "`n} }")
}
$script:extractions | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $fixtureRoot 'extractions.json')
foreach ($relative in ($copies + @('tests/BulletLifetimeClockFixture.cs', 'tests/BulletLifetimeClockFixture.ps1'))) {
    [IO.File]::WriteAllBytes((Join-Path $fixtureRoot (Split-Path $relative -Leaf)), $captured[$relative])
}
$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
$references = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$compilerArgs = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+',
    '/langversion:latest', '/define:BULLET_LIFETIME_CLOCK_FIXTURE', '/target:exe', "/out:$fixtureRoot/BulletLifetimeClockFixture.exe")
$referencePaths = @('mscorlib', 'System', 'System.Core' | ForEach-Object { Join-Path $references ($_.ToString() + '.dll') })
foreach ($path in $referencePaths) { $compilerArgs += "/reference:$path" }
$compilerSources = @(Get-ChildItem -LiteralPath $fixtureRoot -Filter '*.cs' | Sort-Object Name | ForEach-Object FullName)
$compilerArgs += $compilerSources
$compileHandles = @()
try {
    foreach ($path in ($compilerSources + $referencePaths + @($compilerArgs[0]))) {
        $compileHandles += [IO.File]::Open($path, 'Open', 'Read', 'Read')
    }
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
    ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $fixtureRoot 'BulletLifetimeClockFixture.runtimeconfig.json')
& $dotnet (Join-Path $fixtureRoot 'BulletLifetimeClockFixture.exe') 2>&1 | Tee-Object -FilePath (Join-Path $fixtureRoot 'results.log')
$testExitCode = $LASTEXITCODE
[ordered]@{ Stage = 'tests'; ExitCode = $testExitCode; CompileExitCode = $compileExitCode;
    ExecutableSHA256 = (Get-FileHash -LiteralPath (Join-Path $fixtureRoot 'BulletLifetimeClockFixture.exe')).Hash;
    SourceManifestSHA256 = (Get-FileHash -LiteralPath (Join-Path $fixtureRoot 'source-hashes.json')).Hash;
    CompilerInputsSHA256 = (Get-FileHash -LiteralPath (Join-Path $fixtureRoot 'compiler-inputs.json')).Hash;
    ResultsSHA256 = (Get-FileHash -LiteralPath (Join-Path $fixtureRoot 'results.log')).Hash } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixtureRoot 'result.json')
Write-Output "Evidence=$fixtureRoot"
exit $testExitCode
