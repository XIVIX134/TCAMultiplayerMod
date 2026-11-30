[CmdletBinding()]
param([string]$BaselineDirectory, [string]$ReportPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('TCAMP-CacheFixture-' + [Guid]::NewGuid().ToString('N'))
if ([IO.Path]::GetPathRoot($fixtureRoot) -ine 'C:\') { throw 'Run the disposable cache fixture on C:.' }
New-Item -ItemType Directory -Path $fixtureRoot | Out-Null
$evidence = [ordered]@{ Baseline = [bool]$BaselineDirectory; Sources = @(); Compiler = @(); Results = @(); ExitCode = $null }
try {
    # Compile only copied cache/manifest/journal code and this focused fixture.
    # No project build, shared bin/obj, Unity assemblies or game process is used.
    $sources = @('ModContentStore.cs', 'ModStoragePaths.cs', 'ModProfileManifest.cs', 'ModJson.cs', 'ModActivationJournal.cs')
    foreach ($name in $sources) {
        $source = Join-Path $repository "src/Compatibility/$name"
        if ($BaselineDirectory -and $name -in @('ModContentStore.cs', 'ModStoragePaths.cs')) { $source = Join-Path $BaselineDirectory $name }
        Copy-Item -LiteralPath $source -Destination (Join-Path $fixtureRoot $name)
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ModCacheAccountingTests.cs') -Destination $fixtureRoot
    # Keep the real activation record fields; its native-only join payload is
    # unused by the journal paths exercised here and receives a fixture DTO.
    $runtime = [IO.File]::ReadAllText((Join-Path $repository 'src/Compatibility/ModProfileRuntime.cs'))
    $activation = [regex]::Match($runtime, 'public sealed class ModActivation\s*\{[^}]+\}').Value
    if (!$activation) { throw 'Could not extract the activation record for the isolated fixture.' }
    $support = "using System; namespace TCAMultiplayer.Compatibility { public sealed class ModJoinIntent {} $activation }"
    [IO.File]::WriteAllText((Join-Path $fixtureRoot 'FixtureSupport.cs'), $support)
    [IO.File]::WriteAllText((Join-Path $fixtureRoot 'Runner.cs'), @'
using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using TCAMP.Tests;
public static class Runner
{
    public static int Main()
    {
        int failed = 0, passed = 0;
        foreach (var method in typeof(ModCacheAccountingTests).GetMethods().Where(m => m.GetCustomAttributes(typeof(TestAttribute), true).Length != 0))
        {
#if CACHE_BASELINE
            if (method.Name != "ValidLargeProfilesAndRetainedVersionsAccountForAllCopiesAndRespectQuotaAndLeases") continue;
#endif
            var test = new ModCacheAccountingTests();
            try { test.Setup(); method.Invoke(test, null); Console.WriteLine("PASS " + method.Name); passed++; }
            catch (Exception error)
            {
                var actual = error is TargetInvocationException ? error.InnerException : error;
#if CACHE_BASELINE
                if (actual is System.IO.InvalidDataException && actual.Message == "Too many mod files.")
                { Console.WriteLine("REPRODUCED baseline: " + actual.GetType().Name + ": " + actual.Message); passed++; }
                else
#endif
                { Console.WriteLine("FAIL " + method.Name + ": " + actual); failed++; }
            }
            finally { test.Cleanup(); }
        }
        Console.WriteLine("RESULT " + passed + " passed; " + failed + " failed.");
        return failed == 0 ? 0 : 1;
    }
}
'@)
    $dotnet = (Get-Command dotnet -CommandType Application).Source
    $sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
        Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
    if (!$sdk) { throw 'A local .NET SDK Roslyn compiler is required.' }
    $references = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
    $nunit = Join-Path $env:USERPROFILE '.nuget/packages/nunit/3.13.3/lib/net45/nunit.framework.dll'
    Copy-Item -LiteralPath $nunit, (Join-Path $repository 'libs/Newtonsoft.Json.dll') -Destination $fixtureRoot
    $compilerArgs = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest', '/target:exe', "/out:$fixtureRoot/CacheFixture.exe")
    foreach ($assembly in @('mscorlib', 'System', 'System.Core', 'System.Xml', 'System.Runtime.Serialization')) {
        $compilerArgs += "/reference:$references/$assembly.dll"
    }
    $compilerArgs += @("/reference:$fixtureRoot/nunit.framework.dll", "/reference:$fixtureRoot/Newtonsoft.Json.dll")
    if ($BaselineDirectory) { $compilerArgs += '/define:CACHE_BASELINE' }
    $compilerArgs += @(Get-ChildItem -LiteralPath $fixtureRoot -Filter '*.cs' | ForEach-Object { $_.FullName })
    $evidence.Sources = @(Get-ChildItem -LiteralPath $fixtureRoot -File | Get-FileHash | Select-Object Path, Hash)
    $evidence.Compiler = @(& $dotnet @compilerArgs 2>&1 | ForEach-Object { "$_" })
    if ($LASTEXITCODE -ne 0) { throw "Isolated compiler failed: $($evidence.Compiler -join [Environment]::NewLine)" }
    $evidence.Results = @(& (Join-Path $fixtureRoot 'CacheFixture.exe') 2>&1 | ForEach-Object { Write-Host $_; "$_" })
    $evidence.ExitCode = $LASTEXITCODE
    if ($LASTEXITCODE -ne 0) { throw "Isolated cache fixture failed with $LASTEXITCODE." }
}
finally {
    if ($ReportPath) { $evidence | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $ReportPath }
    $resolved = [IO.Path]::GetFullPath($fixtureRoot)
    $parent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
    if ([IO.Path]::GetDirectoryName($resolved) -cne $parent -or [IO.Path]::GetFileName($resolved) -cnotmatch '^TCAMP-CacheFixture-[0-9a-f]{32}$') {
        throw 'Refusing to remove an unowned cache fixture.'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
