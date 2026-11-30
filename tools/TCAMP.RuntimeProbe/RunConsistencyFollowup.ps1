param(
    [Parameter(Mandatory)][string]$Run,
    [Parameter(Mandatory)][string]$BuildDll,
    [Parameter(Mandatory)][ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$ExpectedSha256,
    [ValidateSet(1,2)][int]$Peers = 2,
    [switch]$Campaign,
    [ValidateSet('trace','repairs','camera','camera-late','endurance')][string]$Scenario = 'trace',
    [ValidateRange(60,900)][int]$Seconds = 60,
    [ValidateRange(1,6)][int]$Repeats = 3,
    [switch]$CameraFixed,
    [switch]$PositiveControls
)
$ErrorActionPreference = 'Stop'
$workspace = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$archive = 'C:/Users/Asser/.t3/archives/TinyCombatArenaMP/consistency-followup-2026-10-25'
$build = [IO.Path]::GetFullPath($BuildDll)
$expected = $ExpectedSha256.ToUpperInvariant()
if ((Get-FileHash -LiteralPath $build).Hash -ne $expected) { throw 'Frozen production hash changed' }
$relative = "release/sync-overhaul/runs/$Run"
$runRoot = Join-Path $workspace $relative
if (Test-Path -LiteralPath $runRoot) { throw 'Use a fresh performance run name' }
New-Item -ItemType Directory -Path $runRoot | Out-Null
$driverExit = $null
$metadata = @()
$roles = @('Host')
if ($Peers -ge 2) { $roles += 'Client' }
if ($Peers -eq 3) { $roles += 'Observer' }
try {
    foreach ($role in $roles) {
        $copy = if ($role -eq 'Observer') { Join-Path $workspace 'release/sync-overhaul/game-observer' } else { Join-Path $workspace "TinyCombatArena[$role]" }
        $exe = Join-Path $copy 'Arena.exe'
        if (@(Get-Process Arena -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }).Count) { throw 'Selected copy already running; metadata not changed' }
        foreach ($cacheRelative in @('BepInEx/cache/TCAMP/ModSync/activation.json','BepInEx/cache/TCAMP/SessionRecovery/last-session.bin')) {
            $path = Join-Path $copy $cacheRelative
            $backup = Join-Path $runRoot "cache-before/$role/$([IO.Path]::GetFileName($path))"
            $exists = Test-Path -LiteralPath $path
            $hash = if ($exists) { (Get-FileHash -LiteralPath $path).Hash } else { $null }
            if ($exists) {
                New-Item -ItemType Directory -Path (Split-Path $backup -Parent) -Force | Out-Null
                Copy-Item -LiteralPath $path -Destination $backup
                if ((Get-FileHash -LiteralPath $backup).Hash -ne $hash) { throw 'Metadata backup hash mismatch' }
            }
            $metadata += [pscustomobject]@{Role=$role;Path=$path;Executable=$exe;Backup=$backup;Existed=$exists;BeforeSha256=$hash;AfterTestSha256=$null;RestoredSha256=$null;Restored=$false;CaptureUtc=[DateTime]::UtcNow.ToString('o')}
        }
    }
    $metadata | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $runRoot 'cache-metadata.json')
    $available = (Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory * 1024L
    # Observed two-peer warmup consumed more than the earlier 800 MiB/peer
    # preparation allowance. Keep a wider admission margin; the live driver
    # still enforces the unchanged 3 GiB available-memory floor every second.
    $required = 3GB + $Peers * 1000MB
    if ($available -lt $required) { throw "Resource/setup: available $available below prospective startup reserve $required" }
    $profileArgs = @('-NoProfile','-ExecutionPolicy','Bypass','-File', (Join-Path $PSScriptRoot 'prepare_mod_profiles.ps1'), '-Evidence', $relative, '-EmptyAll')
    if ($Peers -eq 3) { $profileArgs += '-IncludeObserver' }
    if ($Peers -eq 1) { $profileArgs += @('-OnlyRole','Host') }
    & powershell.exe @profileArgs *> (Join-Path $runRoot 'profiles.log')
    if ($LASTEXITCODE -ne 0) { throw 'Empty managed profile preparation failed' }
    $tokens = @(Get-Content -LiteralPath (Join-Path $runRoot 'native-profile-tokens.json') -Raw | ConvertFrom-Json)
    $launch = @{ Run=$Run; BuildDll=$build; Peers=$Peers; HoldAircraft=$true; Performance=$true; StartDelay=8
        ModActivation=($tokens | Where-Object Role -eq Host).Token
        ClientModActivation=($tokens | Where-Object Role -eq Client).Token }
    if ($Campaign) { $launch.Campaign = $true }
    if ($PositiveControls) { $launch.ConsistencyWorld = $true }
    if ($Peers -eq 3) { $launch.ObserverModActivation = ($tokens | Where-Object Role -eq Observer).Token }
    & (Join-Path $PSScriptRoot 'Run.ps1') @launch *> (Join-Path $runRoot 'launch.log')
    $driverArgs = @('-B', (Join-Path $PSScriptRoot 'native_consistency_followup.py'), $runRoot,
        '--scenario',$Scenario,'--seconds',"$Seconds",'--repeats',"$Repeats",'--expected-sha256',$expected)
    if ($Campaign) { $driverArgs += '--campaign' }
    if ($CameraFixed) { $driverArgs += '--camera-fixed' }
    if ($PositiveControls) { $driverArgs += '--positive-controls' }
    & python @driverArgs *> (Join-Path $runRoot 'driver.log')
    $driverExit = $LASTEXITCODE
    if ($driverExit -ne 0) { throw "Performance driver failed: $driverExit" }
} catch {
    $_ | Out-String | Set-Content -LiteralPath (Join-Path $runRoot 'owner-failure.txt')
    throw
} finally {
    if (Test-Path -LiteralPath (Join-Path $runRoot 'processes.json')) {
        & (Join-Path $PSScriptRoot 'Restore.ps1') -Run $Run *> (Join-Path $runRoot 'restore.log')
    }
    foreach ($item in $metadata) {
        if (@(Get-Process Arena -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $item.Executable }).Count) { throw 'Copy is running; metadata restoration refused' }
        if (Test-Path -LiteralPath $item.Path) {
            $item.AfterTestSha256 = (Get-FileHash -LiteralPath $item.Path).Hash
            $after = Join-Path $runRoot "cache-after/$($item.Role)/$([IO.Path]::GetFileName($item.Path))"
            New-Item -ItemType Directory -Path (Split-Path $after -Parent) -Force | Out-Null
            Copy-Item -LiteralPath $item.Path -Destination $after
            if ((Get-FileHash -LiteralPath $after).Hash -ne $item.AfterTestSha256) { throw 'Post-test metadata archive mismatch' }
        }
        if ($item.Existed) {
            if ((Get-FileHash -LiteralPath $item.Backup).Hash -ne $item.BeforeSha256) { throw 'Metadata backup changed' }
            Copy-Item -LiteralPath $item.Backup -Destination $item.Path -Force
            $item.RestoredSha256 = (Get-FileHash -LiteralPath $item.Path).Hash
            if ($item.RestoredSha256 -ne $item.BeforeSha256) { throw 'Metadata restoration hash mismatch' }
        } elseif (Test-Path -LiteralPath $item.Path) {
            if ((Get-FileHash -LiteralPath $item.Path).Hash -ne $item.AfterTestSha256) { throw 'Test-created metadata changed after archival' }
            Remove-Item -LiteralPath $item.Path -Force
        }
        $item.Restored = $true
    }
    $metadata | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $runRoot 'cache-metadata.json')
    [pscustomobject]@{Run=$Run;Root=$runRoot;DriverExit=$driverExit;ProductionSha256=$expected;
        Restored=(Test-Path -LiteralPath (Join-Path $runRoot 'restored.txt'));Utc=[DateTime]::UtcNow.ToString('o')} |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $archive "$Run.json")
}
