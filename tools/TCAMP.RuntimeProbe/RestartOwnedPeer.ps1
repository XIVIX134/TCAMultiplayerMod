param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_-]+$')][string]$Run,
    [ValidateSet('Client','Observer')][string]$Role = 'Observer',
    [string]$Address = '127.0.0.1',
    [int]$Port = 17843
)
$ErrorActionPreference = 'Stop'
$workspace = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$runRoot = Join-Path $workspace "release/sync-overhaul/runs/$Run"
$recordPath = Join-Path $runRoot 'processes.json'
$records = @(Get-Content -LiteralPath $recordPath -Raw | ConvertFrom-Json)
$entry = $records | Where-Object Role -eq $Role
if (@($entry).Count -ne 1) { throw 'Expected one recorded test peer' }
$expected = if ($Role -eq 'Observer') { Join-Path $workspace 'release/sync-overhaul/game-observer' }
    else { 'Z:\TinyCombatArenaMP\TinyCombatArena[Client]' }
if ([IO.Path]::GetFullPath($entry.Directory) -ne [IO.Path]::GetFullPath($expected) -or
    [IO.Path]::GetFullPath($entry.Path) -ne [IO.Path]::GetFullPath((Join-Path $expected 'Arena.exe')) -or
    [IO.Path]::GetFullPath($entry.Probe) -ne [IO.Path]::GetFullPath((Join-Path $runRoot $Role))) { throw 'Unexpected test paths' }
$isolationPath = Join-Path $entry.Directory 'BepInEx/patchers/TCAMP.TestIsolation.dll'
$expectedIsolation = Join-Path $workspace 'tools/TCAMP.TestIsolation/bin/Release/net472/TCAMP.TestIsolation.dll'
if (!(Test-Path -LiteralPath $isolationPath) -or
    (Get-FileHash -LiteralPath $isolationPath).Hash -ne (Get-FileHash -LiteralPath $expectedIsolation).Hash -or
    !(Test-Path -LiteralPath (Join-Path $entry.Directory 'BepInEx/plugins/TCAMP.RuntimeProbe.dll'))) {
    throw 'The installed pre-start isolation/probe is missing or changed; refusing restart'
}
$owned = Get-Process -Id $entry.Pid -ErrorAction Stop
if ($owned.Path -ne $entry.Path -or !$entry.StartedUtc -or
    [Math]::Abs(($owned.StartTime.ToUniversalTime() - ([DateTime]$entry.StartedUtc).ToUniversalTime()).TotalSeconds) -gt 1 -or
    $owned.MainWindowHandle -ne [IntPtr]::Zero) { throw 'Recorded process is not the isolated peer we launched' }
$backup = Join-Path $entry.Probe 'before-crash-processes.json'
if (Test-Path -LiteralPath $backup) { throw 'Crash scenario already attempted in this evidence directory' }
Copy-Item -LiteralPath $recordPath -Destination $backup
foreach ($log in @(@((Join-Path $entry.Directory 'BepInEx/LogOutput.log'),'before-crash-bepinex.log'),@((Join-Path $entry.Probe 'unity.log'),'before-crash-unity.log'))) {
    if (Test-Path -LiteralPath $log[0]) { Copy-Item -LiteralPath $log[0] -Destination (Join-Path $entry.Probe $log[1]) }
}
$owned.Kill()
if (!$owned.WaitForExit(5000)) { throw 'Owned test process did not stop' }
$entry.Pid = $null; $entry.StartedUtc = $null
$records | ConvertTo-Json | Set-Content -LiteralPath $recordPath
$profileEvidence = "release/sync-overhaul/runs/$Run/crash-profile"
New-Item -ItemType Directory -Force (Join-Path $workspace $profileEvidence) | Out-Null
& powershell -NoProfile -File (Join-Path $PSScriptRoot 'prepare_mod_profiles.ps1') -Evidence $profileEvidence -EmptyAll -OnlyRole $Role | Out-Null
if ($LASTEXITCODE) { throw 'Crash restart profile preparation failed' }
$activation = @(Get-Content -LiteralPath (Join-Path $workspace "$profileEvidence/native-profile-tokens.json") -Raw | ConvertFrom-Json)[0]
if ((Get-FileHash -LiteralPath (Join-Path $entry.Directory 'Arena_Data/Managed/Assembly-CSharp.dll')).Hash -ne
    '5DA3CCAAF1E10502EED0812A20BBE255B2C8B2566672D79193661441A80D9D8B') { throw 'Wrong game assembly' }
$verifier = Join-Path $workspace 'tools/TCAMP.TestIsolation.Verify/bin/Release/net472/TCAMP.TestIsolation.Verify.exe'
& $verifier (Join-Path $entry.Directory 'Arena_Data/Managed') *> (Join-Path $entry.Probe 'restart-isolation-offline.log')
if ($LASTEXITCODE) { throw 'Restart isolation verification failed' }
$pendingCommand = Join-Path $entry.Probe 'command.json'
if (Test-Path -LiteralPath $pendingCommand) { Remove-Item -LiteralPath $pendingCommand }
$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = $entry.Path; $start.WorkingDirectory = $entry.Directory; $start.UseShellExecute = $false
$start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
foreach ($argument in @('-batchmode','-nographics','-nosound','--tcamp-probe-silent','--tcamp-test-isolation',
    '--tca-live-role=client','--tca-live-transport=DirectIP','--tca-live-autostart','--tca-live-ready',"--tca-live-port=$Port", "--tca-live-address=$Address",
    "--tcamp-probe=$($entry.Probe)",'--tcamp-probe-hold',"--tcamp-mod-activation=$($activation.Token)",
    '-logFile',(Join-Path $entry.Probe 'unity.log'))) { $start.ArgumentList.Add($argument) }
$restarted = [Diagnostics.Process]::Start($start)
$restarted.BeginOutputReadLine(); $restarted.BeginErrorReadLine()
$entry.Pid = $restarted.Id; $entry.StartedUtc = $restarted.StartTime.ToUniversalTime().ToString('o')
$records | ConvertTo-Json | Set-Content -LiteralPath $recordPath
[pscustomobject]@{Role=$Role;Pid=$restarted.Id;StartedUtc=$entry.StartedUtc} | ConvertTo-Json -Compress
