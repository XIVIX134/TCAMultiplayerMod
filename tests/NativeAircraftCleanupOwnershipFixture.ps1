[CmdletBinding()]
param(
    [string]$OutputRoot = 'C:/Users/Asser/.t3/archives/TinyCombatArenaMP/consistency-repair-2026-10-24/owner-repair-receipt-r8/cleanup',
    [string]$RepositoryRoot = (Join-Path $PSScriptRoot '..'),
    [string]$ProductionSource
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath($RepositoryRoot)
$output = [IO.Path]::GetFullPath($OutputRoot)
if ([IO.Path]::GetPathRoot($output) -ine 'C:\') { throw 'All cleanup fixture output must stay on C:.' }
$run = Join-Path $output ('run-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $run | Out-Null
$evidence = [ordered]@{
    RunRoot = $run; NativeGameExecuted = $false; SharedBuildMutated = $false
    RepositoryRoot = $repository; ProductionSource = $null; ProductionSourceSha256 = $null
    Sources = @(); References = @(); CompilerReferences = @(); Artifacts = @()
    FixtureCompiler = @(); NativeCompiler = @(); FixtureResults = @(); NativeResults = @(); ManagedWarningResults = @()
    FixtureExit = $null; NativeExit = $null; ManagedWarningExit = $null; Counts = @(); Cases = @()
}

# Snapshot only our two C# files and the real reference DLLs. Roslyn writes into
# this unique C: directory; no project/restore or shared bin/obj work is needed.
if (!$ProductionSource) { $ProductionSource = Join-Path $repository 'src/Patches/NativeAircraftCleanupPatch.cs' }
Copy-Item -LiteralPath $ProductionSource -Destination (Join-Path $run 'NativeAircraftCleanupPatch.cs')
$evidence.ProductionSource = [IO.Path]::GetFullPath($ProductionSource)
$evidence.ProductionSourceSha256 = (Get-FileHash -LiteralPath (Join-Path $run 'NativeAircraftCleanupPatch.cs') -Algorithm SHA256).Hash
Copy-Item -LiteralPath (Join-Path $repository 'tests/NativeAircraftCleanupOwnershipFixtureTests.cs') -Destination $run
Copy-Item -LiteralPath $PSCommandPath -Destination (Join-Path $run 'run.ps1')
Get-ChildItem -LiteralPath (Join-Path $repository 'libs') -Filter '*.dll' | Copy-Item -Destination $run
$evidence.Sources = @(Get-ChildItem -LiteralPath $run -File | Where-Object Extension -in '.cs','.ps1' | Get-FileHash -Algorithm SHA256 | Select-Object Path, Hash)
$evidence.References = @(Get-ChildItem -LiteralPath $run -Filter '*.dll' | Get-FileHash -Algorithm SHA256 | Select-Object Path, Hash)

$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
if (!$sdk) { throw 'A local .NET SDK Roslyn compiler is required.' }
$framework = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
Copy-Item -LiteralPath (Join-Path $framework 'Facades/netstandard.dll') -Destination $run
# Unity's reference metadata asks for netstandard 2.1. The same redirect used by
# the repository's net472 tests permits metadata-only loading on this CLR.
$nativeConfig = @'
<?xml version="1.0" encoding="utf-8"?>
<configuration><runtime><assemblyBinding xmlns="urn:schemas-microsoft-com:asm.v1">
<dependentAssembly><assemblyIdentity name="netstandard" publicKeyToken="cc7b13ffcd2ddd51" culture="neutral" />
<bindingRedirect oldVersion="0.0.0.0-2.1.0.0" newVersion="2.0.0.0" /></dependentAssembly>
</assemblyBinding></runtime></configuration>
'@
[IO.File]::WriteAllText((Join-Path $run 'CleanupOwnershipNativeCheck.exe.config'), $nativeConfig)
$evidence.References += @(Get-FileHash -LiteralPath (Join-Path $run 'netstandard.dll') -Algorithm SHA256 | Select-Object Path, Hash)
$common = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest', '/optimize+', '/deterministic+', '/target:exe')
foreach ($name in 'mscorlib','System','System.Core') { $common += "/reference:$framework/$name.dll" }
$common += @("/reference:$framework/Facades/netstandard.dll", "/reference:$run/0Harmony.dll", "/reference:$run/Mono.Cecil.dll")
$sources = @((Join-Path $run 'NativeAircraftCleanupPatch.cs'), (Join-Path $run 'NativeAircraftCleanupOwnershipFixtureTests.cs'))
$nativeReferences = @("/reference:$run/Assembly-CSharp.dll", "/reference:$run/UnityEngine.CoreModule.dll")
$evidence.CompilerReferences = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), (Join-Path $framework 'mscorlib.dll'),
    (Join-Path $framework 'System.dll'), (Join-Path $framework 'System.Core.dll'), (Join-Path $framework 'Facades/netstandard.dll')) |
    Get-FileHash -Algorithm SHA256 | Select-Object Path, Hash
$arguments = @((Join-Path $run 'Assembly-CSharp.dll'))
# The archived and current sources use exactly the same test expectations.

Push-Location -LiteralPath $run
try {
    $evidence.FixtureCompiler = @(& $dotnet @common '/define:NATIVE_AIRCRAFT_CLEANUP_OWNERSHIP_FIXTURE' "/out:$run/CleanupOwnershipFixture.exe" @sources 2>&1 | ForEach-Object { "$_" })
    $fixtureCompile = $LASTEXITCODE
    [IO.File]::WriteAllLines((Join-Path $run 'fixture-compile.log'), [string[]]$evidence.FixtureCompiler)
    if ($fixtureCompile -ne 0) { throw "Cleanup fixture compilation failed: $fixtureCompile" }
    # The same production patch is compiled a second time against real native
    # types. This lane executes only its transpiler and metadata; the separate
    # managed-warning lane below executes the verified managed warning methods.
    $evidence.NativeCompiler = @(& $dotnet @common '/define:NATIVE_AIRCRAFT_CLEANUP_OWNERSHIP_NATIVE_CHECK' "/out:$run/CleanupOwnershipNativeCheck.exe" @nativeReferences @sources 2>&1 | ForEach-Object { "$_" })
    $nativeCompile = $LASTEXITCODE
    [IO.File]::WriteAllLines((Join-Path $run 'native-compile.log'), [string[]]$evidence.NativeCompiler)
    if ($nativeCompile -ne 0) { throw "Native-reference cleanup compilation failed: $nativeCompile" }
    $evidence.NativeResults = @(& (Join-Path $run 'CleanupOwnershipNativeCheck.exe') @arguments 2>&1 | ForEach-Object { "$_" })
    $evidence.NativeExit = $LASTEXITCODE
    $evidence.NativeResults | Set-Content -LiteralPath 'native-results.log'
    $evidence.NativeResults | Write-Output
    $evidence.FixtureResults = @(& (Join-Path $run 'CleanupOwnershipFixture.exe') @arguments 2>&1 | ForEach-Object { "$_" })
    $evidence.FixtureExit = $LASTEXITCODE
    $evidence.FixtureResults | Set-Content -LiteralPath 'fixture-results.log'
    $evidence.FixtureResults | Write-Output
    # Only ThreatWarning's managed constructor/SetActive/Reset execute, with inert
    # uninitialized aircraft/target/radar objects. No game, Unity or radar methods.
    $evidence.ManagedWarningResults = @(& (Join-Path $run 'CleanupOwnershipNativeCheck.exe') @arguments '--managed-warning' 2>&1 | ForEach-Object { "$_" })
    $evidence.ManagedWarningExit = $LASTEXITCODE
    $evidence.ManagedWarningResults | Set-Content -LiteralPath 'managed-warning-results.log'
    $evidence.ManagedWarningResults | Write-Output
    if ($evidence.NativeExit -ne 0 -or $evidence.FixtureExit -ne 0 -or $evidence.ManagedWarningExit -ne 0) { throw 'Cleanup validation failed; inspect the preserved run logs.' }
}
finally {
    foreach ($lane in 'Fixture','Native','ManagedWarning') {
        $caseResults = @{}
        foreach ($line in $evidence[$lane + 'Results']) {
            if ($line -match '^RESULT (\d+) passed; (\d+) failed; (\d+) assertions\.') {
                $evidence.Counts += [ordered]@{ Lane = $lane; Cases = [int]$Matches[1] + [int]$Matches[2]; Passed = [int]$Matches[1]; Failed = [int]$Matches[2]; Assertions = [int]$Matches[3] }
            }
            if ($line -match '^(PASS|FAIL) ([^:]+)(?:: (.*))?$') {
                $case = [ordered]@{ Lane = $lane; Name = $Matches[2]; Passed = $Matches[1] -eq 'PASS'; Failure = $null; Assertions = $null }
                if (!$case.Passed) { $case.Failure = $Matches[3] }
                $caseResults[$case.Name] = $case
                $evidence.Cases += $case
            }
            if ($line -match '^CASE ASSERTIONS (.+): (\d+)$') {
                $caseResults[$Matches[1]].Assertions = [int]$Matches[2]
            }
        }
    }
    $evidence.Artifacts = @(Get-ChildItem -LiteralPath $run -File | Where-Object Extension -in '.exe','.config','.log','.json' |
        Get-FileHash -Algorithm SHA256 | Select-Object Path, Hash)
    [IO.File]::WriteAllText((Join-Path $run 'results.json'), ($evidence | ConvertTo-Json -Depth 8))
    Pop-Location
    Write-Output "Cleanup evidence: $run"
}
