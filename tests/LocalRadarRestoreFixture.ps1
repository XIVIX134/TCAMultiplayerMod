[CmdletBinding()]
param([string]$RadarSourcePath, [Parameter(Mandatory=$true)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$RadarSourcePath) { $RadarSourcePath = Join-Path $repo 'src/Combat/RadarSyncSystem.cs' }
$dest = [IO.Path]::GetFullPath($OutputDirectory)
if ([IO.Path]::GetPathRoot($dest) -ine 'C:\') { throw 'Fixture output must be on C:.' }
if (Test-Path -LiteralPath $dest) { throw 'Choose a fresh fixture evidence directory.' }
New-Item -ItemType Directory -Path $dest | Out-Null
$source = [IO.File]::ReadAllText($RadarSourcePath)
$methods = foreach ($name in @('RestoreLocalWorldRadar', 'NativeRadarMatches', 'ApplyRemoteLock',
    'Update', 'CheckRadarActiveState', 'CheckLockedTargetState', 'NeedsStreamPublication', 'TryCreateRadarLockPacket')) {
    $match = [regex]::Match($source, '(?m)^        (?:private|internal|public) [^\r\n]+\b' + $name + '\(')
    if (!$match.Success) {
        if ($name -eq 'RestoreLocalWorldRadar') {
            # The frozen source has no restoration seam. Observe that absence as
            # refusal; do not supply an implementation to the before candidate.
            'internal bool RestoreLocalWorldRadar(Target target, bool active) => false;'
            continue
        }
        throw "Missing production method $name"
    }
    if ($name -eq 'NativeRadarMatches') {
        $end = $source.IndexOf(';', $match.Index) + 1
        $source.Substring($match.Index, $end - $match.Index)
        continue
    }
    $start = $match.Index; $body = $source.IndexOf('{', $start); $end = $body + 1; $depth = 1
    while ($depth -gt 0 -and $end -lt $source.Length) {
        if ($source[$end] -eq '{') { $depth++ }
        if ($source[$end] -eq '}') { $depth-- }
        $end++
    }
    if ($depth -ne 0) { throw "Unbalanced production method $name" }
    $source.Substring($start, $end - $start)
}
$prefix = @'
using System;
using System.Collections.Generic;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using UnityEngine;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
namespace TCAMultiplayer.Combat { internal partial class RadarSyncSystem {
'@
[IO.File]::WriteAllText((Join-Path $dest 'ProductionRadar.cs'), $prefix + "`n" + ($methods -join "`n") + "`n} }`n")
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LocalRadarRestoreFixtureTests.cs') -Destination $dest
Copy-Item -LiteralPath $RadarSourcePath -Destination (Join-Path $dest 'radar-source.txt')
Copy-Item -LiteralPath $PSCommandPath -Destination $dest
@($RadarSourcePath, (Join-Path $PSScriptRoot 'LocalRadarRestoreFixtureTests.cs'), $PSCommandPath) | ForEach-Object {
    [ordered]@{ Source = $_; SHA256 = (Get-FileHash -LiteralPath $_).Hash }
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dest 'source-hashes.json')
$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
$refs = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$compiler = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest',
    '/define:LOCAL_RADAR_RESTORE_FIXTURE', '/target:exe', "/out:$dest/LocalRadarRestoreTests.exe")
foreach ($name in @('mscorlib','System','System.Core')) { $compiler += "/reference:$refs/$name.dll" }
$compiler += @(Get-ChildItem -LiteralPath $dest -Filter '*.cs' | ForEach-Object FullName)
& $dotnet @compiler 2>&1 | Tee-Object -FilePath (Join-Path $dest 'compile.log')
if ($LASTEXITCODE) { throw 'Fixture compilation failed.' }
& (Join-Path $dest 'LocalRadarRestoreTests.exe') 2>&1 | Tee-Object -FilePath (Join-Path $dest 'results.log')
$code = $LASTEXITCODE
[ordered]@{ ExitCode = $code; ExecutableSHA256 = (Get-FileHash -LiteralPath (Join-Path $dest 'LocalRadarRestoreTests.exe')).Hash } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dest 'result.json')
exit $code
