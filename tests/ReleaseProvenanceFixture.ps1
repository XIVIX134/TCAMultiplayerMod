[CmdletBinding()]
param([string]$BaselineReleaseScript, [string]$ReportPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('TCAMP-ReleaseFixture-' + [Guid]::NewGuid().ToString('N'))
if ([IO.Path]::GetPathRoot($fixtureRoot) -ine 'C:\') { throw 'Run the disposable release fixtures on C:.' }
New-Item -ItemType Directory -Path $fixtureRoot | Out-Null
$results = [Collections.Generic.List[object]]::new()
$previousFixtureRepo = $env:TCAMP_FIXTURE_REPOSITORY
$previousMode = $env:TCAMP_FIXTURE_MODE
$previousHooks = $env:GIT_CONFIG_COUNT
$previousHookKey = $env:GIT_CONFIG_KEY_0
$previousHookValue = $env:GIT_CONFIG_VALUE_0

function Assert-Fixture($Condition, [string]$Message) { if (!$Condition) { throw $Message } }
function Invoke-FixtureGit([string[]]$Arguments) {
    $output = & git @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Fixture git $Arguments failed: $output" }
    return $output
}
function Write-FixtureFile([string]$Path, [string]$Text) { [IO.File]::WriteAllText($Path, $Text) }

# Commands that might contact GitHub or perform real builds must stay stubbed.
function gh { throw 'A release fixture attempted to contact GitHub.' }
function dotnet {
    if ($args[0] -eq 'build' -and $env:TCAMP_FIXTURE_MODE -eq 'real-packager') {
        $project = [IO.Path]::GetFullPath($args[1])
        Assert-Fixture (!$project.StartsWith($env:TCAMP_FIXTURE_REPOSITORY + '\')) 'The real packager built the dirty working project.'
        Assert-Fixture (([IO.File]::ReadAllText((Join-Path (Split-Path $project) 'Code.cs'))) -eq 'staged-code') 'The real packager did not select staged source.'
        Write-FixtureFile (Join-Path $env:TCAMP_FIXTURE_REPOSITORY 'build-called.txt') $project
        throw 'Fixture deliberately stopped the real packager before compilation.'
    }
    if ($args[0] -ne 'test') { throw "Unexpected build command in release fixture: $args" }
    Assert-Fixture ((Get-Location).Path -ne $env:TCAMP_FIXTURE_REPOSITORY) 'Tests ran in the dirty working copy.'
    Assert-Fixture (([IO.File]::ReadAllText((Join-Path (Get-Location) 'src/Code.cs'))) -eq 'staged-code') 'Tests did not use staged source.'
    Write-FixtureFile (Join-Path $env:TCAMP_FIXTURE_REPOSITORY 'tests-ran.txt') (Get-Location).Path
    $global:LASTEXITCODE = 0
}

try {
    # Isolate from global hooks and inherited alternate-index/worktree settings.
    if ($env:GIT_INDEX_FILE -or $env:GIT_WORK_TREE -or $env:GIT_DIR -or $previousHooks) {
        throw 'Run release fixtures without inherited Git index/worktree/config overrides.'
    }
    $env:GIT_CONFIG_COUNT = '1'
    $env:GIT_CONFIG_KEY_0 = 'core.hooksPath'
    $env:GIT_CONFIG_VALUE_0 = Join-Path $fixtureRoot 'empty-hooks'
    New-Item -ItemType Directory -Path $env:GIT_CONFIG_VALUE_0 | Out-Null
    $remote = Join-Path $fixtureRoot 'origin.git'
    Invoke-FixtureGit @('init', '--bare', $remote) | Out-Null
    $cases = if ($BaselineReleaseScript) { @('partial') } else {
        @('partial', 'skip-worktree', 'assume-unchanged', 'unstaged-attributes', 'all-source', 'tests', 'real-packager', 'index-changed', 'hook-changed', 'package-failed', 'linked-tree')
    }
    foreach ($case in $cases) {
        $repo = Join-Path $fixtureRoot $case
        New-Item -ItemType Directory -Path (Join-Path $repo 'scripts'), (Join-Path $repo 'src'), (Join-Path $repo 'libs') -Force | Out-Null
        Push-Location $repo
        try {
            Invoke-FixtureGit @('init', '-b', 'main') | Out-Null
            Invoke-FixtureGit @('config', 'user.name', 'TCAMP fixture') | Out-Null
            Invoke-FixtureGit @('config', 'user.email', 'fixture@invalid.example') | Out-Null
            Invoke-FixtureGit @('config', 'commit.gpgSign', 'false') | Out-Null
            Invoke-FixtureGit @('config', 'tag.gpgSign', 'false') | Out-Null
            Invoke-FixtureGit @('config', 'core.autocrlf', 'false') | Out-Null
            Invoke-FixtureGit @('remote', 'add', 'origin', $remote) | Out-Null
            Copy-Item -LiteralPath (Join-Path $repository 'scripts/ReleaseCommon.ps1'), (Join-Path $repository 'scripts/ReleaseSourceSnapshot.ps1') -Destination (Join-Path $repo 'scripts')
            $releaseScript = if ($BaselineReleaseScript) { $BaselineReleaseScript } else { Join-Path $repository 'scripts/Release-Version.ps1' }
            Copy-Item -LiteralPath $releaseScript -Destination (Join-Path $repo 'scripts/Release-Version.ps1')
            Copy-Item -LiteralPath (Join-Path $repository 'src/Release.props') -Destination (Join-Path $repo 'src/Release.props')
            Write-FixtureFile (Join-Path $repo 'README.md') 'Current development build: **1.0.0-T**'
            Write-FixtureFile (Join-Path $repo 'CHANGELOG.md') "# Changes`n`n## Unreleased`n`n- Fixture release notes.`n"
            Write-FixtureFile (Join-Path $repo '.gitignore') "release/`nobj/`nlibs/*.dll`nsrc/Ignored.cs`ntests-ran.txt`n"
            Write-FixtureFile (Join-Path $repo '.gitattributes') "* -text`n"
            Write-FixtureFile (Join-Path $repo 'src/Code.cs') 'old-code'
            Write-FixtureFile (Join-Path $repo 'src/Deleted.cs') 'tracked-dependency'
            Write-FixtureFile (Join-Path $repo 'scripts/AssertPublishable.ps1') '$global:LASTEXITCODE = 0'
            Write-FixtureFile (Join-Path $repo 'scripts/PackageRelease.ps1') @'
param($Version, $MetadataPath, $OutputRoot = 'release')
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (![IO.Path]::IsPathRooted($OutputRoot)) { $OutputRoot = Join-Path $root $OutputRoot }
if ($env:TCAMP_FIXTURE_MODE -eq 'package-failed') { throw 'Fixture packaging failed.' }
New-Item -ItemType Directory -Path $OutputRoot -Force | Out-Null
$artifact = [ordered]@{
    Code = [IO.File]::ReadAllText((Join-Path $root 'src/Code.cs'))
    New = Test-Path -LiteralPath (Join-Path $root 'src/New.cs')
    Ignored = Test-Path -LiteralPath (Join-Path $root 'src/Ignored.cs')
    Deleted = Test-Path -LiteralPath (Join-Path $root 'src/Deleted.cs')
    OldOutput = Test-Path -LiteralPath (Join-Path $root 'obj/old.dll')
    Reference = [IO.File]::ReadAllText((Join-Path $root 'libs/fixture.dll'))
    Root = $root
}
[IO.File]::WriteAllText((Join-Path $OutputRoot 'artifact.json'), ($artifact | ConvertTo-Json))
[IO.File]::WriteAllText($MetadataPath, '{}')
if ($env:TCAMP_FIXTURE_MODE -eq 'index-changed') {
    [IO.File]::WriteAllText((Join-Path $env:TCAMP_FIXTURE_REPOSITORY 'src/Code.cs'), 'changed-during-build')
    & git -C $env:TCAMP_FIXTURE_REPOSITORY add -- src/Code.cs
    if ($LASTEXITCODE -ne 0) { throw 'Could not mutate fixture index.' }
}
'@
            if ($case -eq 'real-packager') {
                Copy-Item -LiteralPath (Join-Path $repository 'scripts/PackageRelease.ps1') -Destination (Join-Path $repo 'scripts/PackageRelease.ps1') -Force
            }
            Invoke-FixtureGit @('add', '-A') | Out-Null
            Invoke-FixtureGit @('commit', '-m', 'fixture base') | Out-Null
            $baseCommit = Invoke-FixtureGit @('rev-parse', 'HEAD')
            Write-FixtureFile (Join-Path $repo 'src/Code.cs') 'staged-code'
            Invoke-FixtureGit @('add', 'src/Code.cs') | Out-Null
            if ($case -ne 'all-source') { Write-FixtureFile (Join-Path $repo 'src/Code.cs') 'unstaged-code' }
            Write-FixtureFile (Join-Path $repo 'src/New.cs') 'untracked-code'
            Write-FixtureFile (Join-Path $repo 'src/Ignored.cs') 'ignored-code'
            New-Item -ItemType Directory -Path (Join-Path $repo 'obj') | Out-Null
            Write-FixtureFile (Join-Path $repo 'obj/old.dll') 'old-build-output'
            Write-FixtureFile (Join-Path $repo 'libs/fixture.dll') 'local-reference'
            Remove-Item -LiteralPath (Join-Path $repo 'src/Deleted.cs')
            if ($case -in @('skip-worktree', 'assume-unchanged')) {
                Invoke-FixtureGit @('update-index', "--$case", 'src/Code.cs') | Out-Null
            }
            if ($case -eq 'unstaged-attributes') {
                Invoke-FixtureGit @('config', 'filter.fixture.smudge', 'sed s/staged-code/smudged-code/') | Out-Null
                Write-FixtureFile (Join-Path $repo '.gitattributes') "* -text`nsrc/Code.cs filter=fixture`n"
            }
            if ($case -eq 'hook-changed') {
                # Git runs this local fixture hook through its own sh, without a window.
                Write-FixtureFile (Join-Path $env:GIT_CONFIG_VALUE_0 'pre-commit') "#!/bin/sh`nprintf 'hook-code' > src/Code.cs`ngit add -- src/Code.cs`n"
            }
            if ($case -eq 'linked-tree') {
                $blob = 'linked-target' | & git hash-object -w --stdin
                Invoke-FixtureGit @('update-index', '--add', '--cacheinfo', "120000,$blob,source-link") | Out-Null
            }
            $env:TCAMP_FIXTURE_REPOSITORY = $repo
            $env:TCAMP_FIXTURE_MODE = $case
            $failure = $null
            try { & (Join-Path $repo 'scripts/Release-Version.ps1') -Version 1.0.1-T -NoPush -StagedOnly:($case -ne 'all-source') -RunTests:($case -eq 'tests') | Out-Null }
            catch { $failure = $_.Exception.Message }
            $tags = @(Invoke-FixtureGit @('tag', '--list'))
            if ($case -in @('index-changed', 'hook-changed', 'package-failed', 'linked-tree', 'real-packager')) {
                Assert-Fixture ($null -ne $failure) "$case should fail closed."
                Assert-Fixture ($tags.Count -eq 0) "$case created a release tag."
                if ($case -ne 'hook-changed') { Assert-Fixture ((Invoke-FixtureGit @('rev-parse', 'HEAD')) -eq $baseCommit) "$case created a release commit." }
                if ($case -eq 'real-packager') {
                    Assert-Fixture (Test-Path -LiteralPath (Join-Path $repo 'build-called.txt')) 'The real packager never selected a build project.'
                    Assert-Fixture ($failure -eq 'Fixture deliberately stopped the real packager before compilation.') 'The real packager failed before the build stub.'
                }
            }
            else {
                Assert-Fixture ($null -eq $failure) "$case failed: $failure"
                $artifact = Get-Content -LiteralPath (Join-Path $repo 'release/artifact.json') -Raw | ConvertFrom-Json
                $taggedSource = Invoke-FixtureGit @('show', 'v1.0.1-T:src/Code.cs')
                if ($BaselineReleaseScript) {
                    Assert-Fixture ($artifact.Code -ne $taggedSource) 'Baseline no longer reproduces the source/artifact mismatch.'
                }
                else {
                    Assert-Fixture ($artifact.Code -eq $taggedSource -and $artifact.Code -eq 'staged-code') 'Artifact and tagged source differ.'
                    Assert-Fixture ($artifact.New -eq ($case -eq 'all-source')) 'Untracked source selection was incorrect.'
                    Assert-Fixture (!$artifact.Ignored -and !$artifact.OldOutput) 'Ignored working inputs leaked into the build.'
                    Assert-Fixture ($artifact.Deleted -eq ($case -ne 'all-source')) 'Working deletion selection was incorrect.'
                    Assert-Fixture ($artifact.Reference -eq 'local-reference') 'Local references were not copied.'
                    Assert-Fixture (!(Test-Path -LiteralPath $artifact.Root)) 'Temporary source snapshot was not cleaned.'
                    if ($case -eq 'tests') { Assert-Fixture (Test-Path -LiteralPath (Join-Path $repo 'tests-ran.txt')) 'Optional tests did not run.' }
                }
            }
            Assert-Fixture (!$env:GIT_INDEX_FILE) 'Snapshot leaked its alternate-index setting.'
            Assert-Fixture (!$env:GIT_WORK_TREE) 'Snapshot leaked its alternate worktree setting.'
            $results.Add([pscustomobject]@{ Case = $case; Result = 'passed'; Detail = $failure })
            Write-Host "PASS release provenance: $case"
        }
        finally {
            $hook = Join-Path $env:GIT_CONFIG_VALUE_0 'pre-commit'
            if (Test-Path -LiteralPath $hook) { Remove-Item -LiteralPath $hook }
            Pop-Location
        }
    }
}
finally {
    $env:TCAMP_FIXTURE_REPOSITORY = $previousFixtureRepo
    $env:TCAMP_FIXTURE_MODE = $previousMode
    $env:GIT_CONFIG_COUNT = $previousHooks
    $env:GIT_CONFIG_KEY_0 = $previousHookKey
    $env:GIT_CONFIG_VALUE_0 = $previousHookValue
    if ($ReportPath) { $results | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $ReportPath }
    $resolved = [IO.Path]::GetFullPath($fixtureRoot)
    $parent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
    if ([IO.Path]::GetDirectoryName($resolved) -cne $parent -or [IO.Path]::GetFileName($resolved) -cnotmatch '^TCAMP-ReleaseFixture-[0-9a-f]{32}$') {
        throw 'Refusing to remove an unowned release fixture.'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
