#requires -Version 7.0
[CmdletBinding()]
param(
    # Read the exact historical entry without extracting/modifying the archive.
    [string]$BeforeArchivePath,
    # Optional frozen full CampaignEntityStateManager.cs; otherwise current main.
    [string]$SourceFilePath,
    [Parameter(Mandatory = $true)][string]$OutputDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($BeforeArchivePath -and $SourceFilePath) { throw 'Choose archive OR source file.' }
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dest = [IO.Path]::GetFullPath($OutputDirectory)
if ([IO.Path]::GetPathRoot($dest) -ine 'C:\') { throw 'All fixture artifacts must be on C:.' }
if (Test-Path -LiteralPath $dest) { throw 'Use a fresh evidence directory; earlier failures must be retained.' }
New-Item -ItemType Directory -Path $dest | Out-Null
$sourceSnapshot = Join-Path $dest 'CampaignEntityStateManager.cs.source.txt'
$manifest = [Collections.Generic.List[object]]::new()
$archiveHash = $null
$relative = 'src/Game/CampaignEntityStateManager.cs'
if ($BeforeArchivePath) {
    $BeforeArchivePath = [IO.Path]::GetFullPath($BeforeArchivePath)
    $archiveHash = (Get-FileHash -LiteralPath $BeforeArchivePath -Algorithm SHA256).Hash
    $zip = [IO.Compression.ZipFile]::OpenRead($BeforeArchivePath)
    try {
        $entry = $zip.GetEntry($relative)
        if (!$entry) { throw "Missing historical entry: $relative" }
        $inputStream = $entry.Open()
        try {
            $outputStream = [IO.File]::Create($sourceSnapshot)
            try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
        } finally { $inputStream.Dispose() }
    } finally { $zip.Dispose() }
    if ((Get-FileHash -LiteralPath $BeforeArchivePath).Hash -ne $archiveHash) { throw 'Archive drifted during snapshot.' }
    $origin = "$BeforeArchivePath!$relative"
    $mode = 'historical-before-source-zip'
} else {
    $origin = if ($SourceFilePath) { [IO.Path]::GetFullPath($SourceFilePath) } else { Join-Path $repo $relative }
    $sourceHash = (Get-FileHash -LiteralPath $origin).Hash
    Copy-Item -LiteralPath $origin -Destination $sourceSnapshot
    if ((Get-FileHash -LiteralPath $sourceSnapshot).Hash -ne $sourceHash -or (Get-FileHash -LiteralPath $origin).Hash -ne $sourceHash) {
        throw 'Source drifted during snapshot.'
    }
    $mode = if ($SourceFilePath) { 'frozen-source-file' } else { 'current-main-source-snapshot' }
}
$manifest.Add([ordered]@{ Source = $origin; Snapshot = $sourceSnapshot; SHA256 = (Get-FileHash -LiteralPath $sourceSnapshot).Hash })
$source = [IO.File]::ReadAllText($sourceSnapshot)

# Use PowerShell's own Roslyn dependency to select syntax nodes, not predicate
# regexes or hand-written substitutes. Span substrings preserve method tokens,
# comments and interior whitespace exactly. SDK compiler runs out-of-process.
Add-Type -AssemblyName Microsoft.CodeAnalysis.CSharp
$tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($source)
$syntaxErrors = @($tree.GetDiagnostics() | Where-Object Severity -eq Error)
if ($syntaxErrors.Count) { throw "Source has syntax errors: $($syntaxErrors -join '; ')" }
$classNodes = @($tree.GetRoot().DescendantNodes() | Where-Object {
    $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax] -and $_.Identifier.ValueText -eq 'CampaignEntityStateManager'
})
if ($classNodes.Count -ne 1) { throw 'Expected exactly one CampaignEntityStateManager declaration.' }
$members = $classNodes[0].Members
$extracts = [Collections.Generic.List[object]]::new()
$fragments = [Collections.Generic.List[string]]::new()
foreach ($name in @('Tag', 'DisableVehicleAutonomy', 'TrySetMember')) {
    $nodes = @(if ($name -eq 'Tag') {
        @($members | Where-Object {
            $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.FieldDeclarationSyntax] -and
            @($_.Declaration.Variables | Where-Object { $_.Identifier.ValueText -eq 'Tag' }).Count -eq 1
        })
    } else {
        @($members | Where-Object {
            $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax] -and $_.Identifier.ValueText -eq $name
        })
    })
    if ($nodes.Count -ne 1) { throw "Expected exactly one production member: $name" }
    $node = $nodes[0]
    $fragment = $source.Substring($node.Span.Start, $node.Span.Length)
    $fragmentPath = Join-Path $dest ($name + '.extracted.cs.txt')
    [IO.File]::WriteAllText($fragmentPath, $fragment)
    $fragments.Add($fragment)
    $extracts.Add([ordered]@{
        Member = $name; Source = $sourceSnapshot; CharacterStart = $node.Span.Start; CharacterLength = $node.Span.Length
        StartLine = 1 + ([regex]::Matches($source.Substring(0, $node.Span.Start), "`n")).Count
        SHA256 = (Get-FileHash -LiteralPath $fragmentPath).Hash; Snapshot = $fragmentPath
    })
}
$generatedPath = Join-Path $dest 'ExtractedCampaignAutonomy.cs'
$prefix = @'
using System;
using System.Reflection;
using Falcon.Vehicles;
using UnityEngine;
using TCAMultiplayer.Core;
namespace TCAMultiplayer.Game {
    public sealed partial class CampaignEntityStateManager {
'@
[IO.File]::WriteAllText($generatedPath, $prefix + "`n" + ($fragments -join "`n`n") + "`n    }`n}`n")
foreach ($path in @((Join-Path $PSScriptRoot 'NavigationAutonomyFixture.cs'), $PSCommandPath)) {
    $target = Join-Path $dest (Split-Path $path -Leaf)
    $hash = (Get-FileHash -LiteralPath $path).Hash
    Copy-Item -LiteralPath $path -Destination $target
    if ((Get-FileHash -LiteralPath $target).Hash -ne $hash -or (Get-FileHash -LiteralPath $path).Hash -ne $hash) { throw "Fixture drift: $path" }
    $manifest.Add([ordered]@{ Source = $path; Snapshot = $target; SHA256 = $hash })
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $dest 'source-hashes.json')
$extracts | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $dest 'extracted-members.json')
[ordered]@{
    Mode = $mode; SourceArchiveSHA256 = $archiveHash
    Production = 'Exact syntax-node spans: DisableVehicleAutonomy, TrySetMember and Tag. No method substitutions or source predicate assertions.'
    NativeBoundary = 'Instrumented public Behaviour/NavMeshAgent Boolean properties; independent enabled/hierarchy/placement state; reflected Stop logs and rejects invalid calls, with separate log-only and throwing cases.'
    OtherBoundaries = 'JVehicle2 child enumeration and component identity, CLR-null components, recording Log.Warning. Setter/query/enumeration/disable failures are controlled injections.'
    Excluded = 'No Unity assembly execution, game launch, native scene/NavMesh, destroyed-object fake-null, whole MakeVehiclePuppet caller, networking, native error-suppression claim, shared build/test project, package restore, or repository bin/obj output.'
    FailureSemantics = 'The original TrySetMember catch remains silent. The original outer catch logs once and aborts enumeration. A finally disable attempt can still fail if the native enabled setter itself throws.'
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $dest 'scope.json')

$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
if (!$sdk) { throw 'No installed Roslyn compiler.' }
$csc = Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'
$refs = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$compiler = @($csc, '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest', '/utf8output',
    '/define:NAVIGATION_AUTONOMY_FIXTURE', '/target:exe', "/out:$dest/NavigationAutonomyFixture.exe")
foreach ($name in @('mscorlib', 'System', 'System.Core')) {
    $reference = Join-Path $refs ($name + '.dll')
    if (!(Test-Path -LiteralPath $reference)) { throw "Missing installed reference: $reference" }
    $compiler += "/reference:$reference"
}
$compiler += @($generatedPath, (Join-Path $dest 'NavigationAutonomyFixture.cs'))
$runtime = (& $dotnet --list-runtimes | Where-Object { $_ -like 'Microsoft.NETCore.App *' } |
    Sort-Object { [version](($_ -split ' ')[1] -split '-')[0] } | Select-Object -Last 1) -split ' '
[ordered]@{
    Dotnet = $dotnet; Sdk = $sdk.Name; CompilerSHA256 = (Get-FileHash -LiteralPath $csc).Hash
    Arguments = $compiler; Runtime = $runtime[1]; PowerShell = $PSVersionTable.PSVersion.ToString()
    ExtractionRoslyn = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree].Assembly.FullName
    GeneratedSHA256 = (Get-FileHash -LiteralPath $generatedPath).Hash
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $dest 'toolchain.json')
Push-Location -LiteralPath $dest
try {
    & $dotnet @compiler 2>&1 | Tee-Object -FilePath (Join-Path $dest 'compile.log')
    if ($LASTEXITCODE -ne 0) { throw "Fixture compilation failed: $LASTEXITCODE" }
    @{ runtimeOptions = @{ framework = @{ name = 'Microsoft.NETCore.App'; version = $runtime[1] } } } |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $dest 'NavigationAutonomyFixture.runtimeconfig.json')
    & $dotnet (Join-Path $dest 'NavigationAutonomyFixture.exe') 2>&1 | Tee-Object -FilePath (Join-Path $dest 'results.log')
    $code = $LASTEXITCODE
} finally { Pop-Location }
$summary = Select-String -LiteralPath (Join-Path $dest 'results.log') -Pattern '^TOTAL passed=(\d+) failed=(\d+)$'
$assertions = Select-String -LiteralPath (Join-Path $dest 'results.log') -Pattern '^ASSERTIONS total=(\d+) failed=(\d+)$'
if (!$summary -or !$assertions) { throw 'Fixture exited without case/assertion totals.' }
[ordered]@{
    Mode = $mode; ExitCode = $code
    Passed = [int]$summary.Matches[0].Groups[1].Value; Failed = [int]$summary.Matches[0].Groups[2].Value
    Assertions = [int]$assertions.Matches[0].Groups[1].Value; FailedAssertions = [int]$assertions.Matches[0].Groups[2].Value
    ExecutableSHA256 = (Get-FileHash -LiteralPath (Join-Path $dest 'NavigationAutonomyFixture.exe')).Hash
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dest 'result.json')
Write-Output "Evidence=$dest"
exit $code
