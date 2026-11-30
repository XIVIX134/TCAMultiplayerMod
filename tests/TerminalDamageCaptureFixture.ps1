[CmdletBinding()]
param(
    [string]$DamageSourcePath,
    [string]$ExplosionSourcePath,
    [Parameter(Mandatory = $true)][string]$OutputDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$DamageSourcePath) { $DamageSourcePath = Join-Path $repository 'src/Sync/NativeWorldDamage.cs' }
if (!$ExplosionSourcePath) { $ExplosionSourcePath = Join-Path $repository 'src/Combat/ExplosionSyncSystem.cs' }
$fixtureRoot = [IO.Path]::GetFullPath($OutputDirectory)
if ([IO.Path]::GetPathRoot($fixtureRoot) -ine 'C:\') { throw 'The fixture and every build artifact must be on C:.' }
if (Test-Path -LiteralPath $fixtureRoot) { throw 'Choose a fresh evidence directory; do not overwrite an earlier run.' }
New-Item -ItemType Directory -Path $fixtureRoot | Out-Null

# Compile the complete production damage adapter and actual canonical world,
# channel, input gate and codecs. Only native/Unity/session/transport boundaries
# are doubled. No project build, shared bin/obj output, config or game is touched.
$sources = @($DamageSourcePath) + @(
    'src/Sync/ReplicatedWorld.cs', 'src/Sync/WorldSyncChannel.cs', 'src/Sync/WorldInput.cs',
    'src/Protocol/WorldDamageState.cs', 'src/Protocol/WorldCodec.cs',
    'src/Protocol/PacketReader.cs', 'src/Protocol/PacketWriter.cs', 'src/Protocol/PacketType.cs',
    'tests/TerminalDamageCaptureTests.cs', 'tests/CanonicalExplosionPresentationTests.cs'
    | ForEach-Object { Join-Path $repository $_ })
$hashes = foreach ($source in $sources) {
    Copy-Item -LiteralPath $source -Destination $fixtureRoot
    [ordered]@{ Source = $source; SHA256 = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash }
}
$hashes | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixtureRoot 'source-hashes.json')
# Compile the exact production VFX receiver with the same bounded native
# doubles. The other ExplosionSync methods concern unrelated native systems.
$explosionSource = [IO.File]::ReadAllText($ExplosionSourcePath)
$handlerStart = $explosionSource.IndexOf('        private void HandleAircraftDestructionVfxRaw(')
if ($handlerStart -lt 0) { throw 'Production VFX handler not found.' }
$handlerBody = $explosionSource.IndexOf('{', $handlerStart)
$depth = 1
$handlerEnd = $handlerBody + 1
while ($depth -gt 0 -and $handlerEnd -lt $explosionSource.Length) {
    if ($explosionSource[$handlerEnd] -eq '{') { $depth++ }
    if ($explosionSource[$handlerEnd] -eq '}') { $depth-- }
    $handlerEnd++
}
if ($depth -ne 0) { throw 'Production VFX handler extraction failed.' }
$handler = $explosionSource.Substring($handlerStart, $handlerEnd - $handlerStart)
[IO.File]::WriteAllText((Join-Path $fixtureRoot 'ExplosionHandler.cs'), @"
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using UnityEngine;
namespace TCAMultiplayer.Combat {
    internal sealed partial class ExplosionSyncSystem {
$handler
    }
}
"@)
Copy-Item -LiteralPath $ExplosionSourcePath -Destination (Join-Path $fixtureRoot 'ExplosionSyncSystem.source.txt')
[ordered]@{ Source = $ExplosionSourcePath; SHA256 = (Get-FileHash -LiteralPath $ExplosionSourcePath).Hash; Handler = 'HandleAircraftDestructionVfxRaw (unmodified)' } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixtureRoot 'explosion-source-hash.json')
Copy-Item -LiteralPath $PSCommandPath -Destination $fixtureRoot
# The adapter now also binds campaign vehicles and defers to the native restore
# coordinator; both sit outside these aircraft scenarios, so bound them here.
$supportCopy = Join-Path $fixtureRoot 'TerminalDamageCaptureTests.cs'
$support = [IO.File]::ReadAllText($supportCopy)
if (($support.Split(@('public class JVehicle2 : Component { }'), [StringSplitOptions]::None)).Count -ne 2) { throw 'JVehicle2 boundary changed.' }
[IO.File]::WriteAllText($supportCopy, $support.Replace('public class JVehicle2 : Component { }', 'public class JVehicle2 : Component { public Damageable Damage; }'))
[IO.File]::WriteAllText((Join-Path $fixtureRoot 'RestoreCoordinatorBoundary.cs'), @"
#if TERMINAL_DAMAGE_FIXTURE
namespace TCAMultiplayer.Sync { internal sealed partial class NativeWorldReplication {
    private bool IsNativeActorRestorePending(ulong owner) => false;
    private bool IsNativeActorRestoring(ulong owner) => false;
    private static void MarkNativeMismatch(View view) { }
} }
#endif
"@)
$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
$references = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$compilerArgs = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+',
    '/langversion:latest', '/define:TERMINAL_DAMAGE_FIXTURE', '/target:exe', "/out:$fixtureRoot/TerminalDamageCaptureTests.exe")
foreach ($assembly in @('mscorlib', 'System', 'System.Core')) { $compilerArgs += "/reference:$references/$assembly.dll" }
$compilerArgs += @(Get-ChildItem -LiteralPath $fixtureRoot -Filter '*.cs' | ForEach-Object { $_.FullName })
& $dotnet @compilerArgs 2>&1 | Tee-Object -FilePath (Join-Path $fixtureRoot 'compile.log')
if ($LASTEXITCODE -ne 0) { throw "Fixture compilation failed: $LASTEXITCODE" }
& (Join-Path $fixtureRoot 'TerminalDamageCaptureTests.exe') 2>&1 | Tee-Object -FilePath (Join-Path $fixtureRoot 'results.log')
$testExitCode = $LASTEXITCODE
[ordered]@{ ExitCode = $testExitCode; ExecutableSHA256 = (Get-FileHash -LiteralPath (Join-Path $fixtureRoot 'TerminalDamageCaptureTests.exe')).Hash } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixtureRoot 'result.json')
Write-Output "Evidence=$fixtureRoot"
exit $testExitCode
