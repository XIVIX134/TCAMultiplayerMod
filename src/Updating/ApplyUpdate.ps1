param(
    [Parameter(Mandatory)][string]$StatePath,
    [Parameter(Mandatory)][string]$UpdateId,
    [switch]$NoRestart,
    [int]$WaitTimeoutSeconds = 1800
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$updateLock = $null
$targetPath = $null
function Get-Hash([string]$Path) {
    $inputStream = [IO.File]::OpenRead($Path)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash($inputStream)).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose(); $inputStream.Dispose() }
}
function Get-ManifestValue([string]$Text, [string]$Key) {
    [regex]::Match($Text, '"' + [regex]::Escape($Key) + '"\s*"([^"]*)"', 'IgnoreCase').Groups[1].Value
}
function Write-AtomicJson([string]$Path, $Value) {
    $temp = $Path + '.new'
    [IO.File]::WriteAllText($temp, (ConvertTo-Json -InputObject $Value -Depth 10), [Text.UTF8Encoding]::new($false))
    if ([IO.File]::Exists($Path)) { [IO.File]::Replace($temp, $Path, [NullString]::Value) }
    else { [IO.File]::Move($temp, $Path) }
}
try {
    $StatePath = [IO.Path]::GetFullPath($StatePath)
    if (!$StatePath.EndsWith('.update.json', [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid update state path' }
    $targetPath = $StatePath.Substring(0, $StatePath.Length - '.update.json'.Length)
    $updateLock = [IO.File]::Open($targetPath + '.update.lock', 'OpenOrCreate', 'ReadWrite', 'None')
    $update = [IO.File]::ReadAllText($StatePath, [Text.Encoding]::UTF8) | ConvertFrom-Json
    if ($update.Id -ne $UpdateId -or $update.TargetPath -ne $targetPath -or
        $update.PendingPath -ne ($targetPath + '.pending') -or $update.PreviousPath -ne ($targetPath + '.previous')) {
        throw 'Update identity or file paths changed'
    }
    $deadline = [DateTime]::UtcNow.AddSeconds($WaitTimeoutSeconds)
    while ($true) {
        $gameProcess = Get-Process -Id $update.ProcessId -ErrorAction SilentlyContinue
        if (!$gameProcess -or $gameProcess.StartTime.ToUniversalTime().Ticks -ne $update.ProcessStartTicks) { break }
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Game did not exit; update remains staged' }
        Start-Sleep -Milliseconds 500
    }
    if ((Get-Hash $update.Game.AssemblyPath) -ne $update.Game.Sha256) { throw 'Game files changed; update cancelled' }
    if ($update.Game.SteamManifestPath) {
        $manifest = [IO.File]::ReadAllText($update.Game.SteamManifestPath, [Text.Encoding]::UTF8)
        $identity = (Get-ManifestValue $manifest 'buildid') + '|' + (Get-ManifestValue $manifest 'BetaKey') + '|' + (Get-ManifestValue $manifest 'StateFlags')
        if ($identity -ne $update.Game.SteamManifestIdentity) { throw 'Steam game build or branch changed; update cancelled' }
    }
    if ((Get-Hash $update.PendingPath) -ne $update.PluginSha256) { throw 'Staged plugin checksum mismatch' }
    if ((Get-Hash $targetPath) -ne $update.PreviousSha256) { throw 'Installed plugin changed; update cancelled' }

    # A receipt is durable before replacement, so an interrupted initialization is recoverable.
    $update.Attempted = $false
    Write-AtomicJson ($targetPath + '.receipt.json') $update
    [IO.File]::Replace($update.PendingPath, $targetPath, $update.PreviousPath, $true)
    if ((Get-Hash $targetPath) -ne $update.PluginSha256) {
        if ((Get-Hash $update.PreviousPath) -eq $update.PreviousSha256) {
            [IO.File]::Replace($update.PreviousPath, $targetPath, [NullString]::Value, $true)
        }
        throw 'Installed checksum mismatch; original files restored'
    }
    Remove-Item -LiteralPath $StatePath
    [IO.File]::WriteAllText($targetPath + '.result.txt', 'Installed TCAMP ' + $update.Version + '; awaiting successful startup.')
    if (!$NoRestart) {
        if (!(Test-Path -LiteralPath $update.RestartExecutable -PathType Leaf)) { throw 'Restart executable is missing; start the game manually' }
        $start = [Diagnostics.ProcessStartInfo]::new()
        $start.FileName = $update.RestartExecutable
        $start.Arguments = $update.RestartArguments
        $start.WorkingDirectory = [IO.Path]::GetDirectoryName($update.RestartExecutable)
        $start.UseShellExecute = $false
        $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
        foreach ($key in @($start.EnvironmentVariables.Keys)) {
            if ($key -like 'DOORSTOP*' -or $key -eq 'BEPINEX_DOORSTOP_DISABLE') { $start.EnvironmentVariables.Remove($key) }
        }
        $restarted = [Diagnostics.Process]::Start($start)
        # The external helper can recover even when the new plugin cannot load at all.
        $updateLock.Dispose(); $updateLock = $null
        $startupDeadline = [DateTime]::UtcNow.AddSeconds($WaitTimeoutSeconds)
        while ([IO.File]::Exists($targetPath + '.receipt.json') -and !$restarted.HasExited -and [DateTime]::UtcNow -lt $startupDeadline) {
            Start-Sleep -Milliseconds 500
        }
        if ($restarted.HasExited -and [IO.File]::Exists($targetPath + '.receipt.json') -and ![IO.File]::Exists($StatePath)) {
            $updateLock = [IO.File]::Open($targetPath + '.update.lock', 'OpenOrCreate', 'ReadWrite', 'None')
            if ((Get-Hash $targetPath) -eq $update.PluginSha256) {
                $failedPath = $targetPath + '.failed.json'
                $failures = @()
                # Windows PowerShell emits a JSON array as one object; enumerate it explicitly.
                if ([IO.File]::Exists($failedPath)) { $failures = @(foreach ($entry in ([IO.File]::ReadAllText($failedPath, [Text.Encoding]::UTF8) | ConvertFrom-Json)) { [string]$entry }) }
                $failures += $update.Game.Sha256 + ':' + $update.PluginSha256
                Write-AtomicJson $failedPath @($failures | Select-Object -Unique -Last 100)
                if ($update.PreviousCompatible -and (Get-Hash $update.Game.AssemblyPath) -eq $update.Game.Sha256 -and
                    (Get-Hash $update.PreviousPath) -eq $update.PreviousSha256) {
                    if ($update.Game.SteamManifestPath) {
                        $manifest = [IO.File]::ReadAllText($update.Game.SteamManifestPath, [Text.Encoding]::UTF8)
                        $identity = (Get-ManifestValue $manifest 'buildid') + '|' + (Get-ManifestValue $manifest 'BetaKey') + '|' + (Get-ManifestValue $manifest 'StateFlags')
                        if ($identity -ne $update.Game.SteamManifestIdentity) { throw 'Game changed after startup failure; backup kept but not restored' }
                    }
                    [IO.File]::Replace($update.PreviousPath, $targetPath, [NullString]::Value, $true)
                    Remove-Item -LiteralPath ($targetPath + '.receipt.json')
                    [IO.File]::WriteAllText($targetPath + '.result.txt', 'Update did not initialize. Compatible backup restored; start the game again.')
                }
            }
        }
    }
    exit 0
} catch {
    if ($targetPath) { [IO.File]::WriteAllText($targetPath + '.result.txt', 'Update stopped: ' + $_.Exception.Message) }
    Write-Error $_ -ErrorAction Continue
    exit 1
} finally {
    if ($updateLock) { $updateLock.Dispose() }
}
