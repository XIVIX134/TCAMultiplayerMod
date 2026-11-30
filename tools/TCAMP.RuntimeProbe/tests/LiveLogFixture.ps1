[CmdletBinding()]
param(
    [string]$CheckerScript,
    [string]$ReportPath,
    [string]$Engine = (Get-Process -Id $PID).Path
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$CheckerScript) { $CheckerScript = Join-Path $PSScriptRoot '../../../CheckLiveTest.ps1' }
$CheckerScript = (Resolve-Path -LiteralPath $CheckerScript).Path
$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('TCAMP-LiveLogFixture-' + [Guid]::NewGuid().ToString('N'))
if ([IO.Path]::GetPathRoot($fixtureRoot) -ine 'C:\') { throw 'Disposable log fixtures must run on C:.' }
[IO.Directory]::CreateDirectory($fixtureRoot) | Out-Null
$results = [Collections.Generic.List[object]]::new()

function Write-FixtureLog([string]$Root, [string]$Role, [string]$Relative, [string[]]$Lines) {
    $path = Join-Path $Root "TinyCombatArena[$Role]/$Relative"
    [IO.Directory]::CreateDirectory((Split-Path -Parent $path)) | Out-Null
    [IO.File]::WriteAllLines($path, $Lines)
}

function New-HealthyLog([string]$Role, [string]$Transport, [bool]$Legacy = $false) {
    $state = if ($Role -eq 'Host') { 'HostingLobby' } else { 'ClientLobby' }
    $lines = @("[Info :TCAMP] [LIVE-TEST] Enabled: role=$Role, autostart=True")
    if ($Role -eq 'Host') {
        $lines += '[Info :TCAMP] [LIVE-TEST] Started host session on port 7777'
        if ($Transport -eq 'SteamLobby') {
            $lines += '[Info :TCAMP] [STEAM] Creating Steam lobby...'
            $lines += '[Info :TCAMP] [STEAM] Steam lobby ready'
            if ($Legacy) {
                $lines += '[Info :TCAMP] [STEAM] Hosting Steam P2P session'
                $lines += '[Info :TCAMP] [STEAM] Lobby created: 42'
                $lines += '[Info :TCAMP] [STEAM] Peer 2 connected'
            }
        } else {
            $lines += '[Info :TCAMP] [UDP] Hosting on 127.0.0.1:7777'
            $lines += '[Info :TCAMP] [UDP] Peer 2 connected from 127.0.0.1:7778'
        }
        if ($Legacy) { $lines += '[Info :TCAMP] [CONN] Sent Welcome to peer 2' }
    } else {
        $lines += '[Info :TCAMP] [LIVE-TEST] Started client session to 127.0.0.1:7777'
        if ($Transport -eq 'SteamLobby') {
            $lines += '[Info :TCAMP] [STEAM] Connecting through Steam...'
            $lines += '[Info :TCAMP] [STEAM] Steam connection established'
            if ($Legacy) { $lines += '[Info :TCAMP] [STEAM] Client received data from host' }
        } else { $lines += '[Info :TCAMP] [UDP] Connected to host at 127.0.0.1:7777, assigned peer ID 2' }
        $lines += '[Info :TCAMP] [LOBBY] Welcome: peer ID 2, host: Fixture, name: Client'
    }
    $lines += '[Info :TCAMP] [MP-MENU] Showing lobby'
    $lines += "[Info :TCAMP] [RUNNER] MP status: state=$state, peers=1, reliablePending=0, flightGame=no"
    return $lines
}

$cases = @(
    @{ Name='current-direct'; Transport='DirectIP'; Expected=0 },
    @{ Name='current-steam'; Transport='SteamLobby'; Expected=0 },
    @{ Name='startup-before-500-lines'; Expected=0 },
    @{ Name='tail-one-keeps-startup'; Expected=0; Tail=1 },
    @{ Name='logs-open-for-writing'; Expected=0 },
    @{ Name='early-bepinex-error'; Expected=1; Message='BepInEx/Unity error' },
    @{ Name='early-unity-exception'; Expected=1; Message='native exception in Unity' },
    @{ Name='client-unity-exception'; Expected=1; Message='native exception in Unity' },
    @{ Name='namespaced-exception'; Expected=1; Message='native exception in Unity' },
    @{ Name='native-assertion'; Expected=1; Message='native assertion or crash in Unity' },
    @{ Name='duplicate-native-rigidbody'; Expected=1; Message='duplicate native physics body in Unity' },
    @{ Name='zero-camera-direction'; Expected=1; Message='uninitialized camera direction in Unity' },
    @{ Name='missing-unity'; Expected=1; Message='Unity log not found' },
    @{ Name='empty-unity'; Expected=1; Message='Unity log is empty' },
    @{ Name='missing-bepinex'; Expected=1; Message='BepInEx log not found' },
    @{ Name='missing-client-welcome'; Expected=1; Message='FAIL client received validated Welcome' },
    @{ Name='steam-not-established'; Transport='SteamLobby'; Expected=1; Message='FAIL Steam client transport connected' },
    @{ Name='steam-lobby-failure'; Transport='SteamLobby'; Expected=1; Message='Steam connection or lobby failure' },
    @{ Name='udp-timeout'; Expected=1; Message='UDP connection failure' },
    @{ Name='client-autostart-failed'; Expected=1; Message='live-test autostart failure' },
    @{ Name='start-game-complete'; Expected=0; StartGame=$true },
    @{ Name='start-game-incomplete'; Expected=1; StartGame=$true; Message='FAIL client reached the flight scene' },
    @{ Name='host-role-only'; Expected=0; Role='Host' },
    @{ Name='client-role-only'; Expected=0; Role='Client' },
    @{ Name='harmless-exception-description'; Expected=0 }
)

try {
    foreach ($case in $cases) {
        $caseRoot = Join-Path $fixtureRoot $case.Name
        [IO.Directory]::CreateDirectory($caseRoot) | Out-Null
        Copy-Item -LiteralPath $CheckerScript -Destination (Join-Path $caseRoot 'CheckLiveTest.ps1')
        $transport = if ($case.ContainsKey('Transport')) { $case.Transport } else { 'DirectIP' }
        $role = if ($case.ContainsKey('Role')) { $case.Role } else { 'Both' }
        $tail = if ($case.ContainsKey('Tail')) { $case.Tail } else { 500 }
        foreach ($peer in @('Host','Client')) {
            if ($role -ne 'Both' -and $peer -ne $role) { continue }
            # Legacy messages in targeted fixtures let the original checker
            # pass unless the specific behavior under test makes it fail.
            $legacy = $case.Name -notin @('current-direct','current-steam')
            $bep = @(New-HealthyLog $peer $transport $legacy)
            $unity = @('Initialize engine version: fixture', 'GfxDevice: Null (fixture only; no engine was started)')
            if ($case.Name -eq 'startup-before-500-lines') { $bep += @(1..650 | ForEach-Object { "[Info :TCAMP] fixture later line $_" }) }
            if ($case.Name -eq 'early-bepinex-error' -and $peer -eq 'Host') {
                $bep = @('[Error :TCAMP] startup failed') + @(1..650 | ForEach-Object { "[Info :TCAMP] fixture filler $_" }) + $bep
            }
            if ($case.Name -eq 'early-unity-exception' -and $peer -eq 'Host') {
                $unity = @('NullReferenceException: fixture startup failure', '  at Fixture.Start ()') + @(1..650 | ForEach-Object { "fixture later line $_" })
            }
            if ($case.Name -eq 'client-unity-exception' -and $peer -eq 'Client') { $unity += 'MissingReferenceException: fixture client failure' }
            if ($case.Name -eq 'namespaced-exception') { $unity += 'System.InvalidOperationException: fixture failure' }
            if ($case.Name -eq 'native-assertion') { $unity += 'Assertion failed on expression: fixture' }
            if ($case.Name -eq 'duplicate-native-rigidbody') { $unity += "Can't add component 'Rigidbody' to GearMainBaseR because such a component is already added to the game object!" }
            if ($case.Name -eq 'zero-camera-direction') { $unity += 'Look rotation viewing vector is zero' }
            if ($case.Name -eq 'missing-client-welcome' -and $peer -eq 'Client') { $bep = @($bep | Where-Object { $_ -notmatch '\[LOBBY\] Welcome:' }) }
            if ($case.Name -eq 'steam-not-established' -and $peer -eq 'Client') { $bep = @($bep | Where-Object { $_ -notmatch 'Steam connection established' }) }
            if ($case.Name -eq 'steam-lobby-failure') { $bep += '[Info :TCAMP] [STEAM] Could not join Steam lobby: Error' }
            if ($case.Name -eq 'udp-timeout') { $bep += '[Info :TCAMP] [UDP] No UDP response from 127.0.0.1:7777' }
            if ($case.Name -eq 'client-autostart-failed' -and $peer -eq 'Client') { $bep += '[Warning :TCAMP] [LIVE-TEST] autostart aborted' }
            if ($case.Name -like 'start-game-*') {
                if ($peer -eq 'Host') { $bep += '[Info :TCAMP] [LIVE-TEST] Requested game start' }
                $bep += '[Info :TCAMP] [RUNNER] Game starting on map: Fixture'
                if ($case.Name -eq 'start-game-complete' -or $peer -eq 'Host') { $bep += '[Info :TCAMP] [RUNNER] MP status: state=InGame, peers=1, flightGame=yes' }
            }
            if ($case.Name -eq 'harmless-exception-description') { $unity += 'Exception handling enabled; no native error occurred.' }
            if ($case.Name -ne 'missing-bepinex' -or $peer -ne 'Host') { Write-FixtureLog $caseRoot $peer 'BepInEx/LogOutput.log' $bep }
            if ($case.Name -ne 'missing-unity' -or $peer -ne 'Host') {
                if ($case.Name -eq 'empty-unity' -and $peer -eq 'Host') { $unity = @() }
                Write-FixtureLog $caseRoot $peer 'BepInEx/TCAMP/Unity-Player.log' $unity
            }
        }
        $arguments = @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',(Join-Path $caseRoot 'CheckLiveTest.ps1'),'-Transport',$transport,'-Role',$role,'-Tail',$tail)
        if ($case.ContainsKey('StartGame')) { $arguments += '-StartGame' }
        $writers = @()
        try {
            if ($case.Name -eq 'logs-open-for-writing') {
                foreach ($peer in @('Host','Client')) {
                    foreach ($relative in @('BepInEx/LogOutput.log','BepInEx/TCAMP/Unity-Player.log')) {
                        $writers += [IO.File]::Open((Join-Path $caseRoot "TinyCombatArena[$peer]/$relative"), [IO.FileMode]::Append, [IO.FileAccess]::Write, [IO.FileShare]::ReadWrite)
                    }
                }
            }
            $output = (& $Engine @arguments 2>&1 | Out-String)
            $actual = $LASTEXITCODE
        } finally {
            foreach ($writer in $writers) { $writer.Dispose() }
        }
        $passed = $actual -eq $case.Expected
        if ($case.ContainsKey('Message')) { $passed = $passed -and $output.Contains($case.Message) }
        # Preserve role attribution; an exception in the client must appear
        # after its own heading rather than being blamed on the host.
        if ($case.Name -eq 'client-unity-exception') { $passed = $passed -and $output -match '(?s)\[Client\].*FAIL native exception in Unity' }
        $results.Add([pscustomobject]@{Name=$case.Name;Passed=[bool]$passed;ExpectedExit=$case.Expected;ActualExit=$actual;Output=$output})
        Write-Host "$(if ($passed) { 'PASS' } else { 'FAIL' }) $($case.Name) (expected $($case.Expected), actual $actual)"
    }
    if ($ReportPath) {
        [IO.Directory]::CreateDirectory((Split-Path -Parent ([IO.Path]::GetFullPath($ReportPath)))) | Out-Null
        [IO.File]::WriteAllText($ReportPath, (@{Engine=$Engine;Checker=$CheckerScript;CheckerSha256=(Get-FileHash -LiteralPath $CheckerScript).Hash;Results=@($results.ToArray())} | ConvertTo-Json -Depth 6))
    }
    $failures = @($results | Where-Object { !$_.Passed })
    Write-Host "$($results.Count - $failures.Count)/$($results.Count) log fixture cases passed."
    if ($failures.Count) { throw "$($failures.Count) log fixture cases failed; inspect the JSON report." }
} finally {
    $resolved = [IO.Path]::GetFullPath($fixtureRoot)
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    if (!$resolved.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($resolved) -notmatch '^TCAMP-LiveLogFixture-[a-f0-9]{32}$') { throw 'Refusing unsafe fixture cleanup.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
