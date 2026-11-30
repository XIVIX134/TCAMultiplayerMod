param([Parameter(Mandatory)][string]$Run, [string]$RunsBase = '')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'TestCopyOwnership.ps1')
$workspace = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$runsDir = if ([string]::IsNullOrWhiteSpace($RunsBase)) { Join-Path $workspace 'release/sync-overhaul/runs' } else { [IO.Path]::GetFullPath($RunsBase) }
$runRoot = Join-Path $runsDir $Run
if (Test-Path -LiteralPath (Join-Path $runRoot 'restored.txt')) { Get-Content -LiteralPath (Join-Path $runRoot 'restored.txt'); return }
$processes = @(Get-Content -LiteralPath (Join-Path $runRoot 'processes.json') -Raw | ConvertFrom-Json)
foreach ($entry in $processes) {
    $process = if ($entry.Pid) { Get-Process -Id $entry.Pid -ErrorAction SilentlyContinue } else { $null }
    if ($process) {
        if ($process.Path -ne $entry.Path) { throw 'PID is now owned by another process' }
        if ($entry.PSObject.Properties['StartedUtc'] -and $entry.StartedUtc -and
            [Math]::Abs(($process.StartTime.ToUniversalTime() - ([DateTime]$entry.StartedUtc).ToUniversalTime()).TotalSeconds) -gt 1) {
            throw 'PID now belongs to a newer process; reconcile ownership before restoration'
        }
        if ($process.MainWindowHandle -eq [IntPtr]::Zero) {
            $quit = @{id=[Guid]::NewGuid().ToString('N');action='quit'} | ConvertTo-Json -Compress
            [IO.File]::WriteAllText((Join-Path $entry.Probe 'command.json'), $quit)
        } else { $null = $process.CloseMainWindow() }
        if (!$process.WaitForExit(5000)) { Stop-Process -Id $process.Id -Force; $null = $process.WaitForExit(5000) }
        if (!$process.HasExited) { throw 'Owned game did not exit; files have not been restored' }
    }
    $runtimeLog = Join-Path $entry.Directory 'BepInEx/LogOutput.log'
    if (Test-Path -LiteralPath $runtimeLog) { Copy-Item -LiteralPath $runtimeLog -Destination (Join-Path $entry.Probe 'bepinex.log') }
    $plugin = Join-Path $entry.Directory 'BepInEx/plugins/TCAMP.dll'
    $cfg = Join-Path $entry.Directory 'BepInEx/config/com.tcamp.mod.cfg'
    Copy-Item -LiteralPath (Join-Path $entry.Probe 'original-TCAMP.dll') -Destination $plugin -Force
    Copy-Item -LiteralPath (Join-Path $entry.Probe 'original.cfg') -Destination $cfg -Force
    $probe = Join-Path $entry.Directory 'BepInEx/plugins/TCAMP.RuntimeProbe.dll'
    $probeHash = if ($entry.PSObject.Properties['ProbeSha256']) { $entry.ProbeSha256 } else { '' }
    Remove-TcampOwnedTestFile -Path $probe -ExpectedSha256 $probeHash
    $isolation = Join-Path $entry.Directory 'BepInEx/patchers/TCAMP.TestIsolation.dll'
    $isolationHash = if ($entry.PSObject.Properties['IsolationSha256']) { $entry.IsolationSha256 } else { '' }
    if ($isolationHash -or !$entry.PSObject.Properties['OwnershipVersion']) {
        Remove-TcampOwnedTestFile -Path $isolation -ExpectedSha256 $isolationHash
    }
    $mouseFlight = Join-Path $entry.Directory 'BepInEx/plugins/TCAMouseFlight/TCAMouseFlight.dll'
    $disabled = $mouseFlight + '.tcamp-headless-disabled'
    if (Test-Path -LiteralPath $disabled) {
        if (!$entry.PSObject.Properties['MouseFlightSha256'] -or !$entry.MouseFlightSha256 -or
            (Get-FileHash -LiteralPath $disabled).Hash -ne $entry.MouseFlightSha256) { throw 'Disabled input plugin ownership/hash is unverified' }
        if (Test-Path -LiteralPath $mouseFlight) { throw 'Input plugin destination already exists' }
        Move-Item -LiteralPath $disabled -Destination $mouseFlight
    }
    foreach ($pair in @(@($plugin,'original-TCAMP.dll'),@($cfg,'original.cfg'))) {
        if ((Get-FileHash -LiteralPath $pair[0]).Hash -ne (Get-FileHash -LiteralPath (Join-Path $entry.Probe $pair[1])).Hash) { throw 'Restore hash mismatch' }
    }
}
Set-Content -LiteralPath (Join-Path $runRoot 'restored.txt') -Value "Test plugins/config restored and hash-verified at $([DateTime]::UtcNow.ToString('o')). Shared game storage backup retained."
Get-Content -LiteralPath (Join-Path $runRoot 'restored.txt')
