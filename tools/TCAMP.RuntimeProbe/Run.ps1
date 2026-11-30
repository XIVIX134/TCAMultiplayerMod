param(
    [Parameter(Mandatory)][string]$Run,
    [Parameter(Mandatory)][string]$BuildDll,
    [ValidateSet(1,2,3)][int]$Peers = 2,
    [switch]$Campaign,
    [string]$CampaignMission = 'T04',
    [switch]$HoldAircraft,
    [switch]$ConsistencyWorld,
    [switch]$Performance,
    [int]$StartDelay = 8,
    [switch]$ManualStartup,
    [switch]$Headless = $true,
    [int]$ClientPort = 17843,
    [int]$ObserverPort = 17843,
    [string]$ClientAddress = '127.0.0.1',
    [string]$ObserverAddress = '127.0.0.1',
    [ValidateSet('DirectIP','SteamLobby')][string]$LiveTransport = 'DirectIP',
    [string]$ModActivation,
    [string]$ClientModActivation,
    [string]$ObserverModActivation,
    [string]$RunsBase = '',
    [switch]$CaptureVideo,
    [switch]$LegacySync
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'TestCopyOwnership.ps1')
$workspace = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$runsDir = if ([string]::IsNullOrWhiteSpace($RunsBase)) { Join-Path $workspace 'release/sync-overhaul/runs' } else { [IO.Path]::GetFullPath($RunsBase) }
$runRoot = Join-Path $runsDir $Run
if (Test-Path -LiteralPath (Join-Path $runRoot 'processes.json')) { throw 'Run already exists; use a new evidence name' }
New-Item -ItemType Directory -Path $runRoot -Force | Out-Null
$roles = @('Host')
if ($Peers -ge 2) { $roles += 'Client' }
if ($Peers -eq 3) { $roles += 'Observer' }
$probeSource = Join-Path $PSScriptRoot 'bin/Release/net472/TCAMP.RuntimeProbe.dll'
$isolationSource = Join-Path $workspace 'tools/TCAMP.TestIsolation/bin/Release/net472/TCAMP.TestIsolation.dll'
$probeHash = (Get-FileHash -LiteralPath $probeSource).Hash
$isolationHash = if ($Headless) { (Get-FileHash -LiteralPath $isolationSource).Hash } else { '' }
[void](Get-FileHash -LiteralPath $BuildDll)
$observerDir = Join-Path $workspace 'release/sync-overhaul/game-observer'
if (!(Test-Path -LiteralPath (Join-Path $observerDir 'Arena.exe'))) {
    $fallbackObs = 'C:\Users\Asser\.t3\temp\TinyCombatArena_Observer'
    if (Test-Path -LiteralPath (Join-Path $fallbackObs 'Arena.exe')) { $observerDir = $fallbackObs }
}
# Validate every selected destination before altering even the first copy.
foreach ($role in $roles) {
    $dir = if ($role -eq 'Observer') { $observerDir }
        else { "Z:\TinyCombatArenaMP\TinyCombatArena[$role]" }
    Assert-TcampTestFilesAvailable -Directory $dir -Headless ([bool]$Headless)
    $exe = Join-Path $dir 'Arena.exe'
    if (!(Test-Path -LiteralPath $exe) -or !(Test-Path -LiteralPath (Join-Path $dir 'BepInEx/config/com.tcamp.mod.cfg')) -or
        !(Test-Path -LiteralPath (Join-Path $dir 'BepInEx/plugins/TCAMP.dll'))) { throw "Incomplete test copy: $dir" }
    if (@(Get-Process Arena -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }).Count) { throw "$role already running" }
    if ((Get-FileHash -LiteralPath (Join-Path $dir 'Arena_Data/Managed/Assembly-CSharp.dll')).Hash -ne
        '5DA3CCAAF1E10502EED0812A20BBE255B2C8B2566672D79193661441A80D9D8B') { throw 'Wrong game version' }
}
$storage = 'C:\Users\Asser\AppData\LocalLow\TinyCombat\Arena'
foreach ($name in @('Settings','Profiles','Persistence')) {
    $source = Join-Path $storage $name
    if (Test-Path -LiteralPath $source) { Copy-Item -LiteralPath $source -Destination (Join-Path $runRoot $name) -Recurse }
}
$started = @()
foreach ($role in $roles) {
    $dir = if ($role -eq 'Observer') { $observerDir }
        else { "Z:\TinyCombatArenaMP\TinyCombatArena[$role]" }
    $exe = Join-Path $dir 'Arena.exe'
    if (!(Test-Path -LiteralPath $exe)) { throw "Missing isolated game copy: $dir" }
    if (@(Get-Process Arena -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }).Count) { throw "$role already running" }
    $hash = (Get-FileHash -LiteralPath (Join-Path $dir 'Arena_Data/Managed/Assembly-CSharp.dll')).Hash
    if ($hash -ne '5DA3CCAAF1E10502EED0812A20BBE255B2C8B2566672D79193661441A80D9D8B') { throw 'Wrong game version' }
    $roleRoot = Join-Path $runRoot $role
    New-Item -ItemType Directory -Path $roleRoot -Force | Out-Null
    $cfg = Join-Path $dir 'BepInEx/config/com.tcamp.mod.cfg'
    $plugin = Join-Path $dir 'BepInEx/plugins/TCAMP.dll'
    $probe = Join-Path $dir 'BepInEx/plugins/TCAMP.RuntimeProbe.dll'
    $isolation = Join-Path $dir 'BepInEx/patchers/TCAMP.TestIsolation.dll'
    Assert-TcampTestFilesAvailable -Directory $dir -Headless ([bool]$Headless)
    Copy-Item -LiteralPath $cfg -Destination (Join-Path $roleRoot 'original.cfg')
    Copy-Item -LiteralPath $plugin -Destination (Join-Path $roleRoot 'original-TCAMP.dll')
    $mouseFlight = Join-Path $dir 'BepInEx/plugins/TCAMouseFlight/TCAMouseFlight.dll'
    $mouseHash = if ($Headless -and (Test-Path -LiteralPath $mouseFlight)) { (Get-FileHash -LiteralPath $mouseFlight).Hash } else { '' }
    $entry = [pscustomobject]@{Role=$role;Pid=$null;StartedUtc=$null;Path=$exe;Directory=$dir;Probe=$roleRoot;
        OwnershipVersion=1;ProbeSha256=$probeHash;IsolationSha256=$isolationHash;MouseFlightSha256=$mouseHash}
    $started += $entry
    $started | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $runRoot 'processes.json')
    $configText = [IO.File]::ReadAllText($cfg)
    $configText = $configText -replace '(?m)^CheckMods = .*$', 'CheckMods = false' -replace '(?m)^VerboseAll = .*$', 'VerboseAll = false' -replace '(?m)^DeepProfiler = .*$', 'DeepProfiler = false' -replace '(?m)^GameMode = .*$', 'GameMode = 0' -replace '(?m)^Username = .*$', "Username = Sync $role"
    $configText = $configText -replace '(?m)^MaxPlayersTotal = .*$', "MaxPlayersTotal = $Peers"
    if ($LegacySync) {
        if ($configText -match '(?m)^RemoteAdaptiveDelayEnabled\s*=') {
            $configText = $configText -replace '(?m)^RemoteAdaptiveDelayEnabled\s*=.*$', 'RemoteAdaptiveDelayEnabled = false'
        } else {
            $configText = $configText -replace '(?m)^(\[Synchronization\]\r?\n)', "`$1RemoteAdaptiveDelayEnabled = false`r`n"
        }
        if ($configText -match '(?m)^RemoteLatencyCompensationEnabled\s*=') {
            $configText = $configText -replace '(?m)^RemoteLatencyCompensationEnabled\s*=.*$', 'RemoteLatencyCompensationEnabled = false'
        } else {
            $configText = $configText -replace '(?m)^(\[Synchronization\]\r?\n)', "`$1RemoteLatencyCompensationEnabled = false`r`n"
        }
    }
    [IO.File]::WriteAllText($cfg, $configText)
    Copy-Item -LiteralPath $BuildDll -Destination $plugin -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'bin/Release/net472/TCAMP.RuntimeProbe.dll') -Destination $probe
    if ($Headless) {
        if (Test-Path -LiteralPath $isolation) { throw 'Unexpected existing isolation patcher' }
        $verifier = Join-Path $workspace 'tools/TCAMP.TestIsolation.Verify/bin/Release/net472/TCAMP.TestIsolation.Verify.exe'
        & $verifier (Join-Path $dir 'Arena_Data/Managed') *> (Join-Path $roleRoot 'isolation-offline.log')
        if ($LASTEXITCODE -ne 0) { throw "Offline isolation verification failed for $role" }
        New-Item -ItemType Directory -Path (Split-Path $isolation -Parent) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $workspace 'tools/TCAMP.TestIsolation/bin/Release/net472/TCAMP.TestIsolation.dll') -Destination $isolation
        $mouseFlight = Join-Path $dir 'BepInEx/plugins/TCAMouseFlight/TCAMouseFlight.dll'
        if (Test-Path -LiteralPath $mouseFlight) {
            $disabled = $mouseFlight + '.tcamp-headless-disabled'
            if (Test-Path -LiteralPath $disabled) { throw 'Input plugin already disabled by another run' }
            Move-Item -LiteralPath $mouseFlight -Destination $disabled
        }
    }
    $liveRole = if ($role -eq 'Host') { 'host' } else { 'client' }
    $port = if ($role -eq 'Host') { 17843 } elseif ($role -eq 'Client') { $ClientPort } else { $ObserverPort }
    $address = if ($role -eq 'Client') { $ClientAddress } elseif ($role -eq 'Observer') { $ObserverAddress } else { '127.0.0.1' }
    $args = @('-screen-width','960','-screen-height','720','-screen-fullscreen','0','-logFile',(Join-Path $roleRoot 'unity.log'),"--tcamp-probe=$roleRoot")
    if (!$ManualStartup) {
        $roleDelay = if ($role -eq 'Host') { [Math]::Min($StartDelay, 4) } elseif ($role -eq 'Observer') { [Math]::Max($StartDelay, 16) } else { $StartDelay }
        $args += @("--tca-live-role=$liveRole","--tca-live-transport=$LiveTransport",'--tca-live-autostart','--tca-live-ready',"--tca-live-port=$port","--tca-live-address=$address","--tca-live-start-delay=$roleDelay")
    }
    if ($Campaign) { $args += "--tca-live-campaign-mission=$CampaignMission" }
    $roleActivation = if ($role -eq 'Client' -and $ClientModActivation) { $ClientModActivation } elseif ($role -eq 'Observer' -and $ObserverModActivation) { $ObserverModActivation } else { $ModActivation }
    if ($roleActivation) { $args += "--tcamp-mod-activation=$roleActivation" }
    if ($HoldAircraft) { $args += '--tcamp-probe-hold' }
    if ($ConsistencyWorld) { $args += '--tcamp-probe-consistency-world' }
    if ($Performance) { $args += '--tcamp-probe-performance' }
    if ($Headless) {
        if ($CaptureVideo) {
            # Hidden batchmode + FMOD NOSOUND + full Rewired/Unity input isolation, with GPU rendering preserved for offscreen capture.
            $args += @('-batchmode','-nosound','--tcamp-probe-silent','--tcamp-test-isolation','--tcamp-test-isolation-render')
        } else {
            $args += @('-batchmode','-nographics','-nosound','--tcamp-probe-silent','--tcamp-test-isolation')
        }
    }
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName=$exe; $start.WorkingDirectory=$dir; $start.UseShellExecute=$false
    $start.WindowStyle = if ($Headless) { [Diagnostics.ProcessWindowStyle]::Hidden } else { [Diagnostics.ProcessWindowStyle]::Normal }
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($arg in $args) { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    $process.BeginOutputReadLine()
    $process.BeginErrorReadLine()
    $entry.Pid = $process.Id
    $entry.StartedUtc = $process.StartTime.ToUniversalTime().ToString('o')
    $started | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $runRoot 'processes.json')
}
Get-FileHash -LiteralPath $BuildDll | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $runRoot 'build.json')
$started | ConvertTo-Json
