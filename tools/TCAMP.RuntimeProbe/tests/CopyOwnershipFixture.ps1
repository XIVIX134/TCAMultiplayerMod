[CmdletBinding()]
param([string]$ReportPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
$sourceTools = Join-Path $repository 'tools/TCAMP.RuntimeProbe'
$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('TCAMP-CopyOwnershipFixture-' + [Guid]::NewGuid().ToString('N'))
if ([IO.Path]::GetPathRoot($fixtureRoot) -ine 'C:\') { throw 'Disposable ownership fixtures must run on C:.' }
[IO.Directory]::CreateDirectory($fixtureRoot) | Out-Null
$results = [Collections.Generic.List[object]]::new()
$sourceHashes = @{}

function Assert-Fixture([bool]$Condition, [string]$Message) { if (!$Condition) { throw $Message } }
function Write-FixtureFile([string]$Path, [string]$Text) {
    [IO.Directory]::CreateDirectory((Split-Path -Parent $Path)) | Out-Null
    [IO.File]::WriteAllText($Path, $Text)
}
function Get-FixtureSnapshot([string]$Directory) {
    $files = @(Get-ChildItem -LiteralPath $Directory -Recurse -File | Sort-Object FullName | ForEach-Object {
        [pscustomobject]@{Path=$_.FullName.Substring($Directory.Length);Hash=(Get-FileHash -LiteralPath $_.FullName).Hash}
    })
    return ($files | ConvertTo-Json -Depth 3 -Compress)
}
function Invoke-ExpectedFailure([scriptblock]$Action, [string]$Message) {
    $caught = $null
    try { & $Action | Out-Null } catch { $caught = $_.Exception.Message }
    Assert-Fixture ($null -ne $caught) 'Expected the operation to fail safely.'
    if ($Message) { Assert-Fixture ($caught.Contains($Message)) "Unexpected failure: $caught" }
    return $caught
}
function Invoke-FixtureCase([string]$Name, [scriptblock]$Action) {
    try {
        $evidence = & $Action
        $results.Add([pscustomobject]@{Name=$Name;Passed=$true;Evidence=$evidence})
        Write-Host "PASS $Name"
    } catch {
        $results.Add([pscustomobject]@{Name=$Name;Passed=$false;Error=$_.Exception.Message;Stack=$_.ScriptStackTrace})
        Write-Host "FAIL $Name`: $($_.Exception.Message)"
    }
}

function New-DisposableWorkspace([string]$Name) {
    $workspace = Join-Path $fixtureRoot $Name
    $tools = Join-Path $workspace 'tools/TCAMP.RuntimeProbe'
    [IO.Directory]::CreateDirectory($tools) | Out-Null
    foreach ($file in @('Run.ps1','Restore.ps1','TestCopyOwnership.ps1')) {
        Copy-Item -LiteralPath (Join-Path $fixtureRoot "source/$file") -Destination (Join-Path $tools $file)
    }
    # Run.ps1 contains this machine's two literal game-copy paths. Redirect only
    # those path expressions in a disposable copy; production logic is unchanged.
    # The observer and evidence paths already derive from the copied script root.
    $run = Join-Path $tools 'Run.ps1'
    $text = [IO.File]::ReadAllText($run)
    $literal = '"Z:\TinyCombatArenaMP\TinyCombatArena[$role]"'
    Assert-Fixture (($text.Split(@($literal), [StringSplitOptions]::None).Count - 1) -eq 2) 'Run.ps1 path layout changed; review the fixture adapter.'
    $text = $text.Replace($literal, '(Join-Path $workspace "TinyCombatArena[$role]")')
    # Successful launches are forbidden. Every fixture is expected to fail the
    # all-copy preflight, before this copied launcher can reach shared storage.
    $text = $text.Replace("`$storage = 'C:\Users\Asser\AppData\LocalLow\TinyCombat\Arena'", "throw 'FIXTURE GUARD: preflight unexpectedly succeeded; no launch is allowed.'`n`$storage = 'unused'")
    Assert-Fixture ($text.Contains('FIXTURE GUARD:')) 'Missing launch guard in disposable Run.ps1.'
    [IO.File]::WriteAllText($run, $text)
    Write-FixtureFile (Join-Path $tools 'bin/Release/net472/TCAMP.RuntimeProbe.dll') 'fixture-probe-source'
    Write-FixtureFile (Join-Path $workspace 'tools/TCAMP.TestIsolation/bin/Release/net472/TCAMP.TestIsolation.dll') 'fixture-isolation-source'
    Write-FixtureFile (Join-Path $workspace 'candidate.dll') 'fixture-build-source'
    return $workspace
}

function New-DisposablePeer([string]$Workspace, [string]$Role) {
    $directory = if ($Role -eq 'Observer') { Join-Path $Workspace 'release/sync-overhaul/game-observer' } else { Join-Path $Workspace "TinyCombatArena[$Role]" }
    # Arena.exe is plain text and cannot run, even if a fixture guard regresses.
    Write-FixtureFile (Join-Path $directory 'Arena.exe') 'THIS IS A DISPOSABLE TEXT SENTINEL, NOT A GAME'
    Write-FixtureFile (Join-Path $directory 'BepInEx/config/com.tcamp.mod.cfg') "Username = original-$Role`nCheckMods = true`n"
    Write-FixtureFile (Join-Path $directory 'BepInEx/plugins/TCAMP.dll') "original-plugin-$Role"
    Write-FixtureFile (Join-Path $directory 'BepInEx/plugins/TCAMouseFlight/TCAMouseFlight.dll') "original-mouse-$Role"
    $managed = Join-Path $directory 'Arena_Data/Managed'
    [IO.Directory]::CreateDirectory($managed) | Out-Null
    Copy-Item -LiteralPath (Join-Path $repository 'libs/Assembly-CSharp.dll') -Destination (Join-Path $managed 'Assembly-CSharp.dll')
    return $directory
}

function New-RestoreReceipt([string]$Name) {
    $workspace = New-DisposableWorkspace $Name
    $peer = New-DisposablePeer $workspace 'Host'
    $runRoot = Join-Path $workspace 'release/sync-overhaul/runs/restore-case'
    $roleRoot = Join-Path $runRoot 'Host'
    Write-FixtureFile (Join-Path $roleRoot 'original.cfg') 'backed-up-config'
    Write-FixtureFile (Join-Path $roleRoot 'original-TCAMP.dll') 'backed-up-plugin'
    Write-FixtureFile (Join-Path $peer 'BepInEx/LogOutput.log') 'fixture evidence to archive'
    $probe = Join-Path $peer 'BepInEx/plugins/TCAMP.RuntimeProbe.dll'
    $isolation = Join-Path $peer 'BepInEx/patchers/TCAMP.TestIsolation.dll'
    $mouse = Join-Path $peer 'BepInEx/plugins/TCAMouseFlight/TCAMouseFlight.dll'
    $disabled = $mouse + '.tcamp-headless-disabled'
    Write-FixtureFile $probe 'owned-probe'
    Write-FixtureFile $isolation 'owned-isolation'
    Move-Item -LiteralPath $mouse -Destination $disabled
    $entry = [pscustomobject]@{
        Role='Host';Pid=$null;StartedUtc=$null;Path=(Join-Path $peer 'Arena.exe');Directory=$peer;Probe=$roleRoot
        OwnershipVersion=1;ProbeSha256=(Get-FileHash -LiteralPath $probe).Hash
        IsolationSha256=(Get-FileHash -LiteralPath $isolation).Hash;MouseFlightSha256=(Get-FileHash -LiteralPath $disabled).Hash
    }
    return [pscustomobject]@{Workspace=$workspace;Directory=$peer;Root=$runRoot;RoleRoot=$roleRoot;Entry=$entry;Probe=$probe;Isolation=$isolation;Mouse=$mouse;Disabled=$disabled;Script=(Join-Path $workspace 'tools/TCAMP.RuntimeProbe/Restore.ps1')}
}
function Save-RestoreReceipt($Fixture) {
    [IO.File]::WriteAllText((Join-Path $Fixture.Root 'processes.json'), ($Fixture.Entry | ConvertTo-Json -Depth 4))
}

try {
    [IO.Directory]::CreateDirectory((Join-Path $fixtureRoot 'source')) | Out-Null
    foreach ($file in @('Run.ps1','Restore.ps1','TestCopyOwnership.ps1')) {
        $sourceHashes[$file] = (Get-FileHash -LiteralPath (Join-Path $sourceTools $file)).Hash
        Copy-Item -LiteralPath (Join-Path $sourceTools $file) -Destination (Join-Path $fixtureRoot "source/$file")
        Assert-Fixture ((Get-FileHash -LiteralPath (Join-Path $fixtureRoot "source/$file")).Hash -eq $sourceHashes[$file]) 'A tool changed while it was being snapshotted; rerun the fixture.'
    }
    . (Join-Path $fixtureRoot 'source/TestCopyOwnership.ps1')

    foreach ($spec in @(
        @{Name='first-peer-preexisting-isolation';Role='Host';Peers=2;File='BepInEx/patchers/TCAMP.TestIsolation.dll'},
        @{Name='later-peer-preexisting-isolation';Role='Client';Peers=2;File='BepInEx/patchers/TCAMP.TestIsolation.dll'},
        @{Name='observer-preexisting-probe';Role='Observer';Peers=3;File='BepInEx/plugins/TCAMP.RuntimeProbe.dll'},
        @{Name='later-peer-disabled-mouse';Role='Client';Peers=2;File='BepInEx/plugins/TCAMouseFlight/TCAMouseFlight.dll.tcamp-headless-disabled'}
    )) {
        Invoke-FixtureCase $spec.Name {
            $workspace = New-DisposableWorkspace $spec.Name
            $roles = if ($spec.Peers -eq 3) { @('Host','Client','Observer') } else { @('Host','Client') }
            $directories = @{}
            $before = @{}
            $afterRun = @{}
            $afterRestore = @{}
            foreach ($role in $roles) { $directories[$role] = New-DisposablePeer $workspace $role }
            $sentinel = Join-Path $directories[$spec.Role] $spec.File
            Write-FixtureFile $sentinel "preexisting-sentinel-$($spec.Name)"
            $sentinelHash = (Get-FileHash -LiteralPath $sentinel).Hash
            foreach ($role in $roles) { $before[$role] = Get-FixtureSnapshot $directories[$role] }
            $runError = Invoke-ExpectedFailure { & (Join-Path $workspace 'tools/TCAMP.RuntimeProbe/Run.ps1') -Run blocked -BuildDll (Join-Path $workspace 'candidate.dll') -Peers $spec.Peers } 'Pre-existing test asset'
            $runRoot = Join-Path $workspace 'release/sync-overhaul/runs/blocked'
            Assert-Fixture (!(Test-Path -LiteralPath (Join-Path $runRoot 'processes.json'))) 'Failed preflight wrote an ownership receipt.'
            foreach ($role in $roles) {
                $afterRun[$role] = Get-FixtureSnapshot $directories[$role]
                Assert-Fixture ($afterRun[$role] -ceq $before[$role]) "Failed preflight altered $role."
            }
            # Exercise a normal finally-style restore even though launch failed.
            $restoreError = Invoke-ExpectedFailure { & (Join-Path $workspace 'tools/TCAMP.RuntimeProbe/Restore.ps1') -Run blocked } ''
            foreach ($role in $roles) {
                $afterRestore[$role] = Get-FixtureSnapshot $directories[$role]
                Assert-Fixture ($afterRestore[$role] -ceq $before[$role]) "Restore after failed preflight altered $role."
            }
            $sentinelAfter = (Get-FileHash -LiteralPath $sentinel).Hash
            Assert-Fixture ($sentinelAfter -eq $sentinelHash) 'Preexisting sentinel was changed or removed.'
            [pscustomobject]@{Peers=$roles;AllPeerTreesUnchanged=$true;SentinelBeforeSha256=$sentinelHash;SentinelAfterSha256=$sentinelAfter;PeerTreesBefore=$before;PeerTreesAfterRun=$afterRun;PeerTreesAfterRestore=$afterRestore;RunFailure=$runError;RestoreFailure=$restoreError;ReceiptCreated=$false}
        }
    }

    foreach ($mode in @('matching','mismatched','missing-hash','absent')) {
        Invoke-FixtureCase "owned-file-helper-$mode" {
            $path = Join-Path $fixtureRoot "helper-$mode/sentinel.dll"
            if ($mode -ne 'absent') { Write-FixtureFile $path 'helper-sentinel' }
            $hash = if ($mode -ne 'absent') { (Get-FileHash -LiteralPath $path).Hash } else { '0' * 64 }
            if ($mode -in @('mismatched','missing-hash')) {
                $expected = if ($mode -eq 'mismatched') { '0' * 64 } else { '' }
                $errorText = Invoke-ExpectedFailure { Remove-TcampOwnedTestFile -Path $path -ExpectedSha256 $expected } 'ownership/hash is unverified'
                $afterHash = (Get-FileHash -LiteralPath $path).Hash
                Assert-Fixture ($afterHash -eq $hash) 'Unowned file was not preserved.'
                [pscustomobject]@{BeforeSha256=$hash;AfterSha256=$afterHash;Failure=$errorText}
            } else {
                Remove-TcampOwnedTestFile -Path $path -ExpectedSha256 $hash
                Assert-Fixture (!(Test-Path -LiteralPath $path)) 'Owned/absent file removal was not idempotent.'
                [pscustomobject]@{FileAbsent=$true}
            }
        }
    }

    Invoke-FixtureCase 'complete-restore-and-repeat' {
        $fixture = New-RestoreReceipt 'complete-restore'
        Save-RestoreReceipt $fixture
        & $fixture.Script -Run restore-case | Out-Null
        Assert-Fixture (([IO.File]::ReadAllText((Join-Path $fixture.Directory 'BepInEx/config/com.tcamp.mod.cfg'))) -ceq 'backed-up-config') 'Config was not restored.'
        Assert-Fixture (([IO.File]::ReadAllText((Join-Path $fixture.Directory 'BepInEx/plugins/TCAMP.dll'))) -ceq 'backed-up-plugin') 'Plugin was not restored.'
        Assert-Fixture (!(Test-Path -LiteralPath $fixture.Probe) -and !(Test-Path -LiteralPath $fixture.Isolation) -and !(Test-Path -LiteralPath $fixture.Disabled)) 'Owned test files remain.'
        Assert-Fixture ((Get-FileHash -LiteralPath $fixture.Mouse).Hash -eq $fixture.Entry.MouseFlightSha256) 'Mouse plugin hash was not restored.'
        Assert-Fixture (([IO.File]::ReadAllText((Join-Path $fixture.RoleRoot 'bepinex.log'))) -ceq 'fixture evidence to archive') 'Evidence log was not archived.'
        Assert-Fixture (Test-Path -LiteralPath (Join-Path $fixture.Root 'restored.txt')) 'Completion receipt is missing.'
        $beforeRepeat = Get-FixtureSnapshot $fixture.Workspace
        & $fixture.Script -Run restore-case | Out-Null
        Assert-Fixture ((Get-FixtureSnapshot $fixture.Workspace) -ceq $beforeRepeat) 'Repeated restore changed files.'
        [pscustomobject]@{OriginalFilesRestored=$true;OwnedFilesRemoved=$true;EvidenceArchived=$true;RepeatedRestoreUnchanged=$true}
    }

    foreach ($mode in @('probe-mismatch','isolation-mismatch','legacy-unknown-isolation','unowned-isolation','mouse-mismatch','mouse-missing-hash','mouse-destination-exists')) {
        Invoke-FixtureCase "restore-$mode" {
            $fixture = New-RestoreReceipt $mode
            $expectedFailure = $true
            switch ($mode) {
                'probe-mismatch' { Write-FixtureFile $fixture.Probe 'unowned-replacement-probe'; $protected = $fixture.Probe }
                'isolation-mismatch' { Write-FixtureFile $fixture.Isolation 'unowned-replacement-isolation'; $protected = $fixture.Isolation }
                'legacy-unknown-isolation' {
                    Remove-Item -LiteralPath $fixture.Probe
                    $fixture.Entry.PSObject.Properties.Remove('OwnershipVersion')
                    $fixture.Entry.PSObject.Properties.Remove('IsolationSha256')
                    $protected = $fixture.Isolation
                }
                'unowned-isolation' { $fixture.Entry.IsolationSha256 = ''; $protected = $fixture.Isolation; $expectedFailure = $false }
                'mouse-mismatch' { Write-FixtureFile $fixture.Disabled 'unowned-replacement-mouse'; $protected = $fixture.Disabled }
                'mouse-missing-hash' { $fixture.Entry.MouseFlightSha256 = ''; $protected = $fixture.Disabled }
                'mouse-destination-exists' { Write-FixtureFile $fixture.Mouse 'new-user-mouse-plugin'; $protected = $fixture.Mouse }
            }
            $protectedHash = (Get-FileHash -LiteralPath $protected).Hash
            $disabledHash = (Get-FileHash -LiteralPath $fixture.Disabled).Hash
            Save-RestoreReceipt $fixture
            if ($expectedFailure) { $errorText = Invoke-ExpectedFailure { & $fixture.Script -Run restore-case } '' }
            else { & $fixture.Script -Run restore-case | Out-Null; $errorText = '' }
            $afterHash = (Get-FileHash -LiteralPath $protected).Hash
            Assert-Fixture ($afterHash -eq $protectedHash) 'An unowned/mismatched sentinel was changed or deleted.'
            if ($mode -like 'mouse-*') { Assert-Fixture ((Get-FileHash -LiteralPath $fixture.Disabled).Hash -eq $disabledHash) 'Disabled mouse sentinel was changed or removed.' }
            Assert-Fixture ((Test-Path -LiteralPath (Join-Path $fixture.Root 'restored.txt')) -eq !$expectedFailure) 'Incorrect restoration completion receipt.'
            [pscustomobject]@{BeforeSha256=$protectedHash;AfterSha256=$afterHash;ExpectedFailure=$expectedFailure;Failure=$errorText}
        }
    }

    if ($ReportPath) {
        [IO.Directory]::CreateDirectory((Split-Path -Parent ([IO.Path]::GetFullPath($ReportPath)))) | Out-Null
        [IO.File]::WriteAllText($ReportPath, (@{Engine=$PSVersionTable.PSVersion.ToString();SourceHashes=$sourceHashes;Results=@($results.ToArray());Adapter='Copied Run.ps1: two machine-specific paths redirected to C:; an unconditional throw immediately after all-copy preflight prevents storage access, deployment and process launch.'} | ConvertTo-Json -Depth 8))
    }
    $failed = @($results | Where-Object { !$_.Passed })
    Write-Host "$($results.Count - $failed.Count)/$($results.Count) ownership fixture cases passed."
    if ($failed.Count) { throw "$($failed.Count) ownership fixture cases failed; inspect the JSON report." }
} finally {
    $resolved = [IO.Path]::GetFullPath($fixtureRoot)
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    if (!$resolved.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($resolved) -notmatch '^TCAMP-CopyOwnershipFixture-[a-f0-9]{32}$') { throw 'Refusing unsafe fixture cleanup.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
