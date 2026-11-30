[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [string]$PatchSourcePath,
    [string]$BootstrapSourcePath,
    [string]$DiagnosisDirectory = 'C:/Users/Asser/.t3/archives/TinyCombatArenaMP/consistency-followup-2026-10-25/map-camera-diagnosis-r1'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$ownedRoot = [IO.Path]::GetFullPath('C:/Users/Asser/.t3/archives/TinyCombatArenaMP/consistency-followup-2026-10-25/map-camera-fixtures-r1')
$dest = [IO.Path]::GetFullPath($OutputDirectory)
if (!$dest.StartsWith($ownedRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "Use a fresh run subdirectory beneath $ownedRoot" }
if (Test-Path -LiteralPath $dest) { throw 'Earlier evidence must be retained; use a fresh output directory.' }
New-Item -ItemType Directory -Path $dest | Out-Null
$manifest = [Collections.Generic.List[object]]::new()
$runs = [Collections.Generic.List[object]]::new()
$result = [ordered]@{ Success = $false; SetupError = $null; Runs = @(); NativeExecution = $false; SharedBuild = $false }
function Save-Json([string]$name, $value) { [IO.File]::WriteAllText((Join-Path $dest $name), ($value | ConvertTo-Json -Depth 12)) }
function Snapshot([string]$source, [string]$name) {
    $source = [IO.Path]::GetFullPath($source)
    $hash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
    $target = Join-Path $dest $name
    Copy-Item -LiteralPath $source -Destination $target
    if ((Get-FileHash -LiteralPath $target).Hash -ne $hash -or (Get-FileHash -LiteralPath $source).Hash -ne $hash) { throw "Snapshot input drift: $source" }
    $manifest.Add([ordered]@{ Source = $source; Snapshot = $name; SHA256 = $hash })
    return $target
}
try {
    if (!$PatchSourcePath) { $PatchSourcePath = Join-Path $repo 'src/Patches/NativeMapCameraCleanupPatch.cs' }
    if (!$BootstrapSourcePath) { $BootstrapSourcePath = Join-Path $repo 'src/Plugin.cs' }
    $patch = Snapshot $PatchSourcePath 'NativeMapCameraCleanupPatch.cs'
    $null = Snapshot $BootstrapSourcePath 'Plugin.cs.source.txt'
    $fixture = Snapshot (Join-Path $PSScriptRoot 'NativeMapCameraCleanupFixture.cs') 'NativeMapCameraCleanupFixture.cs'
    $null = Snapshot $PSCommandPath 'NativeMapCameraCleanupFixture.ps1'
    foreach ($name in @('0Harmony.dll', 'Mono.Cecil.dll', 'MonoMod.Utils.dll', 'MonoMod.RuntimeDetour.dll', 'Assembly-CSharp.dll', 'UnityEngine.CoreModule.dll')) {
        $null = Snapshot (Join-Path $repo "libs/$name") $name
    }
    foreach ($name in @('handoff.md', 'native-il.txt', 'identities.json', 'evidence-sha256.json')) { $null = Snapshot (Join-Path $DiagnosisDirectory $name) ("diagnosis-" + $name) }
    Save-Json 'scope.json' ([ordered]@{
        Source = 'Entire production patch compiled unchanged, no helper reconstruction or Harmony attribute replacement.'
        NativeBodies = 'Exact 5DA3 DestroyArrows and OnDisable IL, locals, branch topology and finally transplanted with runtime type/member token remapping into explicit CLR boundaries. Original and serialized fingerprints must agree.'
        ExactMode = 'No instrumentation inside either transplanted method; genuine CLR Dictionary and Enumerator execute.'
        ObservedMode = 'Two explicit observer calls after successful enumerator Dispose and dictionary Clear; all remaining IL normalized fingerprints match original. Observers count managed control flow only.'
        Boundaries = 'Unity equality, Component getter and deferred Destroy enqueue are instruments. Callback input unregistration is instrumented. Native game/Unity assembly loaded by Cecil metadata only, not executed.'
        Installation = 'Invoke the unchanged production Install when present, with no fallback after its failure. Only frozen sources lacking Install use their original class processor under the gameplay owner. Repeated Install, actual gameplay PatchAll, same-target owner isolation and real gameplay UnpatchSelf precede repeating every behavioral case.'
        BootstrapSnapshot = 'Plugin source is preserved for wiring identity only. This fixture does not compile or execute the full bootstrap, compatibility gate, ModProfileRuntime or game scene lifecycle.'
        Limits = 'No native destruction scheduling, parent/child retirement, real OnEnable, scene lifetime, installed production DLL, full bootstrap execution, actual OnDisable shutdown timing, performance, Internet/Steam, or game settings claims.'
        Isolation = 'Only fresh files beneath owned C: evidence directory; no shared build/bin/obj, game/probe/copy/settings modifications.'
    })
    $dotnet = (Get-Command dotnet -CommandType Application).Source
    $sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
        Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
    $compiler = Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'
    $refs = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
    $seed = Join-Path $dest 'FixtureSeed.exe'
    $compilerArgs = @($compiler, '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest', '/optimize-', '/define:NATIVE_MAP_CAMERA_CLEANUP_FIXTURE', '/target:exe', "/out:$seed")
    foreach ($name in @('mscorlib', 'System', 'System.Core')) {
        $path = Join-Path $refs "$name.dll"
        $manifest.Add([ordered]@{ Source = $path; Snapshot = $null; SHA256 = (Get-FileHash -LiteralPath $path).Hash })
        $compilerArgs += "/reference:$path"
    }
    $manifest.Add([ordered]@{ Source = $compiler; Snapshot = $null; SHA256 = (Get-FileHash -LiteralPath $compiler).Hash })
    foreach ($name in @('0Harmony.dll', 'Mono.Cecil.dll')) { $compilerArgs += "/reference:$dest/$name" }
    $compilerArgs += @($fixture, $patch)
    Save-Json 'compile-inputs.json' @{ Executable = $dotnet; Arguments = $compilerArgs; CompilerVersion = $sdk.Name }
    & $dotnet @compilerArgs 2>&1 | Tee-Object -FilePath (Join-Path $dest 'compile.log')
    if ($LASTEXITCODE -ne 0) { throw "Fixture compilation failed: $LASTEXITCODE" }
    foreach ($variant in @('exact', 'observed', 'wrong-local')) {
        $exe = Join-Path $dest ("Fixture-" + $variant + '.exe')
        & $seed transplant (Join-Path $dest 'Assembly-CSharp.dll') (Join-Path $dest 'UnityEngine.CoreModule.dll') $seed $exe $variant 2>&1 |
            Tee-Object -FilePath (Join-Path $dest ("transplant-$variant.log"))
        if ($LASTEXITCODE -ne 0) { throw "Native IL transplantation failed: $variant exit $LASTEXITCODE" }
        $modes = if ($variant -eq 'wrong-local') { @('candidate') } else { @('baseline', 'candidate') }
        foreach ($mode in $modes) {
            $log = Join-Path $dest ("results-$variant-$mode.log")
            & $exe $mode $variant (Join-Path $dest 'Assembly-CSharp.dll') (Join-Path $dest 'UnityEngine.CoreModule.dll') 2>&1 | Tee-Object -FilePath $log
            $code = $LASTEXITCODE
            $summary = Select-String -LiteralPath $log -Pattern '^TOTAL passed=(\d+) failed=(\d+) baselineReproductions=(\d+)$'
            $runs.Add([ordered]@{
                Variant = $variant; Mode = $mode; ExitCode = $code; Log = $log; ExecutableSHA256 = (Get-FileHash -LiteralPath $exe).Hash
                Passed = $(if ($summary) { [int]$summary.Matches[0].Groups[1].Value } else { $null })
                Failed = $(if ($summary) { [int]$summary.Matches[0].Groups[2].Value } else { $null })
                ExpectedBaselineFailures = $(if ($summary) { [int]$summary.Matches[0].Groups[3].Value } else { $null })
            })
            if (!$summary) { throw "$variant/$mode exited without complete results; retain setup failure log." }
        }
    }
    $result.Success = @($runs | Where-Object ExitCode -ne 0).Count -eq 0
} catch {
    $result.SetupError = $_.ToString()
    $_ | Out-String | Set-Content -LiteralPath (Join-Path $dest 'setup-error.txt')
    Write-Output "SETUP_FAILURE $($_.Exception.Message)"
} finally {
    $result.Runs = @($runs.ToArray())
    Save-Json 'source-reference-hashes.json' @($manifest.ToArray())
    Save-Json 'result.json' $result
    $hashes = @(Get-ChildItem -LiteralPath $dest -File | ForEach-Object { [ordered]@{ File = $_.Name; SHA256 = (Get-FileHash -LiteralPath $_.FullName).Hash; Length = $_.Length } })
    Save-Json 'evidence-sha256.json' $hashes
}
Write-Output "Evidence=$dest"
if (!$result.Success) { exit 1 }
exit 0
