[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dest = [IO.Path]::GetFullPath($OutputDirectory)
if ([IO.Path]::GetPathRoot($dest) -ine 'C:\') { throw 'Fixture output must be on C:.' }
if (Test-Path -LiteralPath $dest) { throw 'Choose a fresh fixture evidence directory.' }
New-Item -ItemType Directory -Path $dest | Out-Null
$sourcePath = Join-Path $repo 'src/Sync/NativeWorldHostRecovery.cs'
$source = [IO.File]::ReadAllText($sourcePath)
$start = $source.IndexOf('        private static bool HasRequiredAircraftStructure(')
if ($start -lt 0) { throw 'Required production method missing.' }
$body = $source.IndexOf('{', $start); $end = $body + 1; $depth = 1
while ($depth -gt 0 -and $end -lt $source.Length) {
    if ($source[$end] -eq '{') { $depth++ }
    if ($source[$end] -eq '}') { $depth-- }
    $end++
}
if ($depth -ne 0) { throw 'Unbalanced production method.' }
$prefix = @'
using System;
using Falcon;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Protocol;
// Only canonical DTO fields are doubled. Every native type/member resolves
// against the exact game assembly; no Unity methods are executed by this check.
namespace TCAMultiplayer.Protocol {
    class WorldRecord { internal string Archetype; }
    class WorldActorState { internal int GunAmmo, AmmoBeltCursor; }
}
namespace TCAMultiplayer.Sync { class NativeWorldReplication {
'@
$file = Join-Path $dest 'ProductionStructure.cs'
[IO.File]::WriteAllText($file, $prefix + "`n" + $source.Substring($start, $end - $start) + "`n} }`n")
Copy-Item -LiteralPath $sourcePath,$PSCommandPath -Destination $dest
$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
$refs = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$compiler = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest',
    '/target:library', "/out:$dest/NativeStructureApiCheck.dll")
foreach ($name in @('mscorlib','System','System.Core')) { $compiler += "/reference:$refs/$name.dll" }
$compiler += "/reference:$refs/Facades/netstandard.dll"
$native = @('Assembly-CSharp.dll', 'Assembly-CSharp-firstpass.dll', 'UnityEngine.CoreModule.dll', 'UnityEngine.PhysicsModule.dll') |
    ForEach-Object { Join-Path $repo "libs/$_" }
foreach ($path in $native) { $compiler += "/reference:$path" }
$compiler += $file
& $dotnet @compiler 2>&1 | Tee-Object -FilePath (Join-Path $dest 'compile.log')
$code = $LASTEXITCODE
@($sourcePath, $PSCommandPath) + $native | ForEach-Object {
    [ordered]@{ Source = $_; SHA256 = (Get-FileHash -LiteralPath $_).Hash }
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dest 'source-hashes.json')
[ordered]@{ ExitCode = $code; NativeGameExecuted = $false; Kind = 'Compile actual structure method against native API; no behavioral/native-runtime proof' } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dest 'result.json')
exit $code
