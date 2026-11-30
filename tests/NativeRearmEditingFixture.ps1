[CmdletBinding()]
param(
    # A directory containing frozen SortieEndPatch.cs and Plugin.cs, if desired.
    [string]$SourceDirectory,
    # Historical baseline. Read only the requested entries; never modify them.
    [string]$BeforeArchivePath,
    [Parameter(Mandatory = $true)][string]$OutputDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($SourceDirectory -and $BeforeArchivePath) { throw 'Choose a source directory OR before archive.' }
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dest = [IO.Path]::GetFullPath($OutputDirectory)
if ([IO.Path]::GetPathRoot($dest) -ine 'C:\') { throw 'All fixture artifacts must be on C:.' }
if (Test-Path -LiteralPath $dest) { throw 'Use a fresh evidence directory.' }
New-Item -ItemType Directory -Path $dest | Out-Null
$manifest = [Collections.Generic.List[object]]::new()
$mode = if ($BeforeArchivePath) { 'historical-before-source-zip' } elseif ($SourceDirectory) { 'frozen-source-directory' } else { 'current-main-source-snapshot' }

function Snapshot([string]$relative) {
    $leaf = Split-Path $relative -Leaf
    $target = Join-Path $dest ($leaf + '.source.txt')
    if ($BeforeArchivePath) {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = [IO.Compression.ZipFile]::OpenRead([IO.Path]::GetFullPath($BeforeArchivePath))
        try {
            $entry = $zip.GetEntry($relative)
            if (!$entry) { throw "Missing archive entry $relative" }
            $stream = $entry.Open()
            try {
                $output = [IO.File]::Create($target)
                try { $stream.CopyTo($output) } finally { $output.Dispose() }
            } finally { $stream.Dispose() }
            $origin = "$BeforeArchivePath!$relative"
        } finally { $zip.Dispose() }
    } else {
        $origin = if ($SourceDirectory) { Join-Path $SourceDirectory $leaf } else { Join-Path $repo $relative }
        $sourceHash = (Get-FileHash -LiteralPath $origin).Hash
        Copy-Item -LiteralPath $origin -Destination $target
        if ((Get-FileHash -LiteralPath $target).Hash -ne $sourceHash -or (Get-FileHash -LiteralPath $origin).Hash -ne $sourceHash) {
            throw "Source drifted during snapshot: $origin"
        }
    }
    $manifest.Add([ordered]@{ Source = $origin; Snapshot = $target; SHA256 = (Get-FileHash -LiteralPath $target).Hash })
    return [IO.File]::ReadAllText($target)
}
function Read-Method([string]$source, [string]$name) {
    $matches = @([regex]::Matches($source, '(?m)^        private [^\r\n=]+\b' + [regex]::Escape($name) + '\('))
    if ($matches.Count -ne 1) { throw "Expected exactly one production $name method, got $($matches.Count)." }
    $start = $matches[0].Index
    $open = $source.IndexOf('{', $start)
    $depth = 1; $end = $open + 1
    while ($depth -gt 0 -and $end -lt $source.Length) {
        if ($source[$end] -eq '{') { $depth++ }
        if ($source[$end] -eq '}') { $depth-- }
        $end++
    }
    if ($depth -ne 0) { throw "Unclosed production method $name" }
    return $source.Substring($start, $end - $start)
}

$patch = Snapshot 'src/Patches/SortieEndPatch.cs'
$plugin = Snapshot 'src/Plugin.cs'
# Compile the entire original patch, including original fields, postfix, async
# wrapper, helpers and operation type. No method/field substitutions whatsoever.
Copy-Item -LiteralPath (Join-Path $dest 'SortieEndPatch.cs.source.txt') -Destination (Join-Path $dest 'SortieEndPatch.cs')
$assignments = @([regex]::Matches($plugin, '(?m)^            SortieEndPatch\.\w+\s*=[^;]+;') | ForEach-Object Value)
$wiring = @($assignments | Where-Object { $_ -notmatch '=\s*null\s*;' })
$cleanup = @($assignments | Where-Object { $_ -match '=\s*null\s*;' })
if ($wiring.Count -lt 7) { throw 'Cannot locate production SortieEndPatch initialization wiring.' }
$editing = @([regex]::Matches($plugin, '(?m)^            _world\.LocalLoadoutEditing\s*=[^;]+;') | ForEach-Object Value)
$compatibility = [Collections.Generic.List[string]]::new()
if ($patch.Contains('IsRearmOpenFor(')) {
    if ($editing.Count -ne 1) { throw 'Guard exists without exactly one production LocalLoadoutEditing assignment.' }
} else {
    if ($editing.Count) { throw 'Historical guard API absent but editing wiring unexpectedly present.' }
    # Explicit historical compatibility: absent API reports no protection.
    # This lives only in the fixture boundary, never in production patch source.
    $editing = @('            _world.LocalLoadoutEditing = () => false;')
    $compatibility.Add('Historical IsRearmOpenFor and LocalLoadoutEditing APIs absent: fixture observer returns false and wiring boundary returns false. Guard assertions fail; production patch is unchanged.')
}
$continuation = ''
if ($plugin -match '(?m)^        private [^\r\n=]+\bCaptureNativeRearmContinuation\(') {
    $continuation = Read-Method $plugin 'CaptureNativeRearmContinuation'
} else {
    $compatibility.Add('Production Plugin CaptureNativeRearmContinuation absent in this source set. No substitute continuation or scope checks injected; stale-completion assertions exercise the old behavior.')
}
$prefix = @'
using System;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Core;
using TCAMultiplayer.Patches;
internal sealed partial class PluginBoundary {
    internal void WireProduction() {
        var session = _activeSession;
'@
$generated = $prefix + "`n" + ($wiring -join "`n") + "`n" + ($editing -join "`n") + "`n    }`n" +
    "    internal void DisposeProductionWiring() {`n" + ($cleanup -join "`n") + "`n    }`n" + $continuation + "`n}`n"
[IO.File]::WriteAllText((Join-Path $dest 'PluginWiring.cs'), $generated)

# The archived engine source is evidence for the declared native-load boundary,
# not a replacement implementation or a native-runtime verification claim.
$nativePath = 'C:/Users/Asser/.t3/archives/TinyCombatArenaMP/consistency-repair-2026-10-24/owner-reconstruction/review-native-api/Falcon.Stores.StoresManagement.cs'
if (Test-Path -LiteralPath $nativePath) {
    $target = Join-Path $dest 'native-StoresManagement.cs.source.txt'
    Copy-Item -LiteralPath $nativePath -Destination $target
    $manifest.Add([ordered]@{ Source = $nativePath; Snapshot = $target; SHA256 = (Get-FileHash -LiteralPath $target).Hash })
}
foreach ($path in @((Join-Path $PSScriptRoot 'NativeRearmEditingFixture.cs'), $PSCommandPath)) {
    $target = Join-Path $dest (Split-Path $path -Leaf)
    Copy-Item -LiteralPath $path -Destination $target
    $manifest.Add([ordered]@{ Source = $path; Snapshot = $target; SHA256 = (Get-FileHash -LiteralPath $target).Hash })
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $dest 'source-hashes.json')
[ordered]@{
    Mode = $mode
    Production = 'Entire unchanged SortieEndPatch.cs; exact Plugin initialization/cleanup assignments and CaptureNativeRearmContinuation when present.'
    NativeBoundary = 'TaskCompletionSource menu completion; Task-backed UniTask builder; stub Unity null/object semantics and button listeners; controlled one-frame yield; native load only records name and call count.'
    SessionBoundary = 'Mutable session/world/player/root data; extracted Plugin continuation owns scope policy. Notification endpoint records calls; it does not execute SubmitRearm or host authority.'
    Excluded = 'No game launch, Harmony installation, Unity/UniTask native player loop, stores/ammo/fuel repair, native picker widgets, network, Steam, shared tests, build projects, restore, or bin/obj writes.'
    HistoricalCompatibility = @($compatibility)
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $dest 'scope.json')

$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
$refs = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$compiler = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest',
    '/define:NATIVE_REARM_EDITING_FIXTURE', '/target:exe', "/out:$dest/NativeRearmEditingFixture.exe")
foreach ($name in @('mscorlib', 'System', 'System.Core')) { $compiler += "/reference:$refs/$name.dll" }
$compiler += @(Get-ChildItem -LiteralPath $dest -Filter '*.cs' | ForEach-Object FullName)
& $dotnet @compiler 2>&1 | Tee-Object -FilePath (Join-Path $dest 'compile.log')
if ($LASTEXITCODE -ne 0) { throw "Fixture compilation failed: $LASTEXITCODE" }
$runtime = (& $dotnet --list-runtimes | Where-Object { $_ -like 'Microsoft.NETCore.App *' } | Select-Object -Last 1) -split ' '
@{ runtimeOptions = @{ framework = @{ name = 'Microsoft.NETCore.App'; version = $runtime[1] } } } |
    ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $dest 'NativeRearmEditingFixture.runtimeconfig.json')
& $dotnet (Join-Path $dest 'NativeRearmEditingFixture.exe') 2>&1 | Tee-Object -FilePath (Join-Path $dest 'results.log')
$code = $LASTEXITCODE
$summary = Select-String -LiteralPath (Join-Path $dest 'results.log') -Pattern '^TOTAL passed=(\d+) failed=(\d+)$'
if (!$summary) { throw 'Fixture exited without its case summary.' }
[ordered]@{
    Mode = $mode; ExitCode = $code
    Passed = [int]$summary.Matches[0].Groups[1].Value; Failed = [int]$summary.Matches[0].Groups[2].Value
    ExecutableSHA256 = (Get-FileHash -LiteralPath (Join-Path $dest 'NativeRearmEditingFixture.exe')).Hash
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dest 'result.json')
Write-Output "Evidence=$dest"
exit $code
