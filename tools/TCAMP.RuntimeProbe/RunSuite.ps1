<#
.SYNOPSIS
One-command AI-agentic in-game multi-instance test suite runner.
Launches 2-3 silent, headless, input-isolated real TCA game instances through a local
UDP fault proxy, runs hard edge-case scenarios, restores all test copies in finally,
scans unity.log + bepinex.log, diffs against an optional baseline, and emits compact
machine-readable outputs (agent-summary.json + agent-diagnosis.md).

Exit codes: 0 = PASS, 1 = FAIL (assertion/log error), 2 = HARNESS ERROR.
#>
param(
    [string]$Scenario = 'formation_sync',
    [ValidateSet(2,3)][int]$Peers = 2,
    [string]$Run = '',
    [switch]$NoBuild,
    [switch]$Campaign,
    [string]$CampaignMission = 'T04',
    [string]$Baseline = '',
    [int]$TimeoutSeconds = 240,
    [switch]$CaptureVideo,
    [switch]$LegacySync,
    [string]$BuildDll = ''
)

$ErrorActionPreference = 'Stop'
$probeDir = $PSScriptRoot
$workspace = [IO.Path]::GetFullPath((Join-Path $probeDir '../..'))

if ([string]::IsNullOrWhiteSpace($Run)) {
    $stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss')
    $Run = "agent-$Scenario-$stamp"
}

$runsBase = Join-Path $workspace 'artifacts/agent-suite-runs'
$runRoot = Join-Path $runsBase $Run
$proxyDir = Join-Path $runRoot 'proxy'
$buildDll = if ([string]::IsNullOrWhiteSpace($BuildDll)) { Join-Path $workspace 'src/bin/Release/net472/TCAMP.dll' } else { [IO.Path]::GetFullPath($BuildDll) }

if (!$NoBuild) {
    Write-Host "[AGENT-SUITE] Building TCAMP + RuntimeProbe + TestIsolation..."
    & dotnet build (Join-Path $workspace 'src/TCAMP.csproj') -c Release --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'TCAMP Release build failed' }
    & dotnet build (Join-Path $probeDir 'TCAMP.RuntimeProbe.csproj') -c Release --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'RuntimeProbe Release build failed' }
    & dotnet build (Join-Path $workspace 'tools/TCAMP.TestIsolation/TCAMP.TestIsolation.csproj') -c Release --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'TestIsolation Release build failed' }
    & dotnet build (Join-Path $workspace 'tools/TCAMP.TestIsolation.Verify/TCAMP.TestIsolation.Verify.csproj') -c Release --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'TestIsolation.Verify Release build failed' }
}

if ($Scenario -eq 'all') {
    $allScenarios = @('formation_sync', 'maneuver_stress', 'dogfight_combat', 'campaign_pve_stress', 'reconnect_and_rematch', 'world_combat_systems', 'missile_guidance_and_flares', 'gun_ballistics_and_range')
    New-Item -ItemType Directory -Path $runRoot -Force | Out-Null
    foreach ($sc in $allScenarios) {
        Write-Host "[AGENT-SUITE] === Running scenario '$sc' ($Run/$sc) ==="
        $childParams = @{
            Scenario = $sc
            Peers = $Peers
            Run = "$Run/$sc"
            NoBuild = $true
            TimeoutSeconds = $TimeoutSeconds
        }
        if ($CaptureVideo) { $childParams['CaptureVideo'] = $true }
        & $PSCommandPath @childParams
    }
    $aggArgs = @('-X', 'utf8', (Join-Path $probeDir 'agent_suite/runner.py'), 'aggregate', '--batch-dir', $runRoot, '--scenarios') + $allScenarios
    & python @aggArgs
    exit $LASTEXITCODE
}

New-Item -ItemType Directory -Path $proxyDir -Force | Out-Null
[IO.File]::WriteAllText((Join-Path $proxyDir 'control.json'), '{"delay_ms":0,"jitter_ms":0,"loss":0,"duplicate":0}')

$proxyProc = $null
$launched = $false
$exitCode = 2

try {
    # Start local UDP fault proxy on 17844 (Client) and 17845 (Observer) -> 17843 (Host)
    $proxyStdout = Join-Path $proxyDir 'proxy-stdout.log'
    $proxyStderr = Join-Path $proxyDir 'proxy-stderr.log'
    $proxyArgs = @('-X', 'utf8', (Join-Path $probeDir 'udp_fault_proxy.py'), '--directory', $proxyDir, '--server-port', '17843', '--ports', '17844', '17845')
    $proxyProc = Start-Process -FilePath 'python' -ArgumentList $proxyArgs -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput $proxyStdout -RedirectStandardError $proxyStderr
    Start-Sleep -Milliseconds 400
    if ($proxyProc.HasExited) { throw "UDP fault proxy exited prematurely (code $($proxyProc.ExitCode))" }

    # Launch isolated silent headless game instances
    $runParams = @{
        Run = $Run
        RunsBase = $runsBase
        BuildDll = $buildDll
        Peers = $Peers
        HoldAircraft = $true
        ClientPort = 17844
        ObserverPort = 17845
    }
    if ($Campaign -or $Scenario -like 'campaign*' -or $Scenario -like 'air_to_ground*' -or $Scenario -like 'ai_sam*' -or $Scenario -like 'modded_campaign*' -or $Scenario -like 'ai_fighter*' -or $Scenario -like 'mid_join*' -or $Scenario -like 'long_session*' -or $Scenario -like 'points_campaign*') {
        $runParams['Campaign'] = $true
        $runParams['CampaignMission'] = if ($Scenario -like 'ai_sam*' -and $CampaignMission -eq 'T04') { 'SAM_TEST' } elseif (($Scenario -like 'modded_campaign*' -or $Scenario -like 'ai_fighter*') -and $CampaignMission -eq 'T04') { 'Operation Windchime' } else { $CampaignMission }
    }
    if ($Scenario -like 'mod_sync*') {
        $profEvidence = "artifacts/agent-suite-runs/$Run/mod-profiles"
        New-Item -ItemType Directory -Path (Join-Path $workspace $profEvidence) -Force | Out-Null
        & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $probeDir 'prepare_mod_profiles.ps1') -Evidence $profEvidence -FixtureNonce $Run | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Mod Sync profile preparation failed' }
        $tokens = @(Get-Content -LiteralPath (Join-Path $workspace "$profEvidence/native-profile-tokens.json") -Raw | ConvertFrom-Json)
        $runParams['ModActivation'] = ($tokens | Where-Object Role -eq 'Host').Token
        $runParams['ClientModActivation'] = ($tokens | Where-Object Role -eq 'Client').Token
    }
    if ($CaptureVideo) { $runParams['CaptureVideo'] = $true }
    if ($LegacySync) { $runParams['LegacySync'] = $true }
    & (Join-Path $probeDir 'Run.ps1') @runParams | Out-Null
    $launched = $true

    # Run Python scenario with strict watchdog timeout
    $runnerScript = Join-Path $probeDir 'agent_suite/runner.py'
    $runnerArgs = @('-X', 'utf8', $runnerScript, 'run', '--run-dir', $runRoot, '--scenario', $Scenario, '--peers', "$Peers", '--proxy-dir', $proxyDir)
    if ($CaptureVideo) { $runnerArgs += '--capture-video' }
    $scenarioStdout = Join-Path $runRoot 'scenario-stdout.log'
    $scenarioStderr = Join-Path $runRoot 'scenario-stderr.log'
    $runnerProc = Start-Process -FilePath 'python' -ArgumentList $runnerArgs -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput $scenarioStdout -RedirectStandardError $scenarioStderr
    if (!$runnerProc.WaitForExit($TimeoutSeconds * 1000)) {
        try { Stop-Process -Id $runnerProc.Id -Force -ErrorAction SilentlyContinue } catch {}
        Write-Warning "[AGENT-SUITE] Scenario '$Scenario' timed out after ${TimeoutSeconds}s."
    }
}
finally {
    if ($proxyProc -and !$proxyProc.HasExited) {
        try { [IO.File]::WriteAllText((Join-Path $proxyDir 'control.json'), '{"stop":true}') } catch {}
        if (!$proxyProc.WaitForExit(3000)) {
            try { Stop-Process -Id $proxyProc.Id -Force -ErrorAction SilentlyContinue } catch {}
        }
    }
    if ($launched) {
        & (Join-Path $probeDir 'Restore.ps1') -Run $Run -RunsBase $runsBase | Out-Null
    }
}

# Post-restore forensics, baseline diff, report generation & compact stdout summary
$finArgs = @('-X', 'utf8', (Join-Path $probeDir 'agent_suite/runner.py'), 'finalize', '--run-dir', $runRoot, '--scenario', $Scenario, '--peers', "$Peers")
if (![string]::IsNullOrWhiteSpace($Baseline)) {
    $finArgs += @('--baseline', $Baseline)
}
if ($CaptureVideo) {
    $finArgs += '--capture-video'
}
& python @finArgs
$exitCode = $LASTEXITCODE
exit $exitCode
