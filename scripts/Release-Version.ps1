[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [string]$Message,

    [string[]]$Closes = @(),

    [switch]$StagedOnly,

    [switch]$RunTests,

    [switch]$NoPush,

    [switch]$Draft,

    [switch]$Prerelease,

    [switch]$AllowNonMain
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

. (Join-Path $PSScriptRoot "ReleaseCommon.ps1")
. (Join-Path $PSScriptRoot "ReleaseSourceSnapshot.ps1")

function Test-LastCommand {
    param([string]$Description)
    if ($LASTEXITCODE -ne 0) {
        throw "$Description failed with exit code $LASTEXITCODE."
    }
}

function Get-IssueReference {
    param([string]$Issue)

    $trimmed = $Issue.Trim()
    if ([string]::IsNullOrWhiteSpace($trimmed)) {
        return $null
    }

    if ($trimmed.StartsWith("#")) {
        return $trimmed
    }

    return "#$trimmed"
}

$root = Get-TcampRepositoryRoot
$sourceSnapshot = $null
Push-Location $root
try {
    $versionInfo = ConvertTo-TcampReleaseVersion -Version $Version
    $tag = $versionInfo.Tag
    $packageVersion = $versionInfo.PackageVersion
    $assemblyVersion = $versionInfo.AssemblyVersion

    $branch = (& git branch --show-current).Trim()
    Test-LastCommand "Reading current branch"
    if (!$AllowNonMain -and $branch -ne "main") {
        throw "Release-Version.ps1 must run on main. Current branch is '$branch'. Pass -AllowNonMain to override."
    }

    & git rev-parse -q --verify "refs/tags/$tag" *> $null
    if ($LASTEXITCODE -eq 0) {
        throw "Local tag $tag already exists."
    }

    $remoteTag = (& git ls-remote --tags origin "refs/tags/$tag")
    Test-LastCommand "Checking remote tag $tag"
    if ($remoteTag) {
        throw "Remote tag $tag already exists on origin."
    }

    if (!$NoPush) {
        Invoke-TcampCheckedCommand -FilePath "gh" -Arguments @("auth", "status")
    }

    $definitionPath = Resolve-TcampRepositoryPath -Path "src/Release.props" -Root $root
    $definition = Get-TcampReleaseDefinition
    if ($versionInfo.Branch -cne $definition.Version.Branch) { throw "Update the verified game target before releasing another branch." }
    $readmePath = Resolve-TcampRepositoryPath -Path "README.md" -Root $root
    $changelogPath = Resolve-TcampRepositoryPath -Path "CHANGELOG.md" -Root $root

    if (!(Test-Path -LiteralPath $changelogPath)) {
        throw "CHANGELOG.md not found. Add release notes under an '## Unreleased' section before releasing."
    }

    $changelogText = [System.IO.File]::ReadAllText($changelogPath)
    $releaseNotes = Get-TcampChangelogSection -Content $changelogText -Heading "Unreleased"
    if (!(Test-TcampMeaningfulChangelogBody -Body $releaseNotes)) {
        throw "CHANGELOG.md needs real notes under '## Unreleased' before releasing $tag."
    }

    # Strip the "Add new changes here" placeholder so it never lands in the
    # release notes or the generated changelog section.
    $releaseNotes = (($releaseNotes -split "\r?\n") |
        Where-Object { $_ -notmatch '^\s*-\s*Add new changes here before running' }) -join "`r`n"
    $releaseNotes = $releaseNotes.Trim()

    $releaseDate = Get-Date -Format "yyyy-MM-dd"
    $escapedTag = [regex]::Escape($tag)
    if ($changelogText -match "(?m)^## $escapedTag(\s|-|$)") {
        throw "CHANGELOG.md already has a section for $tag."
    }

    $definitionText = [System.IO.File]::ReadAllText($definitionPath)
    $definitionText = $definitionText -replace '<TcampVersion>[^<]+</TcampVersion>', "<TcampVersion>$packageVersion</TcampVersion>"
    Write-TcampUtf8NoBom -Path $definitionPath -Content $definitionText

    $readmeText = [System.IO.File]::ReadAllText($readmePath)
    $readmeText = [regex]::Replace($readmeText, '(?m)^(Current development build: \*\*)[^*]+(\*\*)',
        { param($m) $m.Groups[1].Value + $packageVersion + $m.Groups[2].Value })
    $readmeText = [regex]::Replace(
        $readmeText,
        '(current public source release is `)v[^`]+(`)',
        { param($m) $m.Groups[1].Value + $tag + $m.Groups[2].Value })
    $readmeText = [regex]::Replace(
        $readmeText,
        '(first public source release is `)v[^`]+(`)',
        { param($m) $m.Groups[1].Value + $tag + $m.Groups[2].Value })
    Write-TcampUtf8NoBom -Path $readmePath -Content $readmeText

    $newReleaseSection = "## $tag - $releaseDate`r`n`r`n$releaseNotes`r`n`r`n"
    $changelogText = [regex]::Replace(
        $changelogText,
        "(?ms)^## Unreleased\s*\r?\n(?<body>.*?)(?=^## |\z)",
        "## Unreleased`r`n`r`n- Add new changes here before running ``.\scripts\Release-Version.ps1``.`r`n`r`n$newReleaseSection",
        1)
    Write-TcampUtf8NoBom -Path $changelogPath -Content $changelogText

    Invoke-TcampCheckedCommand -FilePath "git" -Arguments @("add", "CHANGELOG.md", "README.md", "src/Release.props")
    if (!$StagedOnly) {
        Invoke-TcampCheckedCommand -FilePath "git" -Arguments @("add", "-A")
    }

    & git diff --cached --quiet
    if ($LASTEXITCODE -eq 0) {
        throw "No staged changes to commit for $tag."
    }
    elseif ($LASTEXITCODE -ne 1) {
        throw "Checking staged changes failed with exit code $LASTEXITCODE."
    }

    Invoke-TcampCheckedCommand -FilePath (Join-Path $PSScriptRoot "AssertPublishable.ps1")

    $sourceTree = (& git write-tree).Trim()
    Test-LastCommand "Recording the staged release source tree"
    $sourceSnapshot = New-TcampReleaseSourceSnapshot -Tree $sourceTree -Root $root
    $packageMetadataPath = Join-Path ([System.IO.Path]::GetTempPath()) "tcamp-release-$([System.Guid]::NewGuid()).json"
    Push-Location $sourceSnapshot.Root
    try {
        & (Join-Path $sourceSnapshot.Root "scripts/PackageRelease.ps1") -Version $tag -MetadataPath $packageMetadataPath -OutputRoot (Join-Path $root 'release')
        if (!(Test-Path -LiteralPath $packageMetadataPath)) {
            throw "Release package metadata was not written by PackageRelease.ps1."
        }
        $package = Get-Content -LiteralPath $packageMetadataPath -Raw | ConvertFrom-Json

        if ($RunTests) {
            Invoke-TcampCheckedCommand -FilePath "dotnet" -Arguments @("test", ".\TCAMP.sln", "-c", "Release")
        }
    }
    finally {
        Pop-Location
        Remove-Item -LiteralPath $packageMetadataPath -Force -ErrorAction SilentlyContinue
    }

    if ([string]::IsNullOrWhiteSpace($Message)) {
        $Message = "Release $tag"
    }

    $commitArgs = @("commit", "-m", $Message)
    foreach ($issue in $Closes) {
        $issueRef = Get-IssueReference -Issue $issue
        if ($issueRef) {
            $commitArgs += @("-m", "Fixes $issueRef")
        }
    }
    $treeBeforeCommit = (& git write-tree).Trim()
    Test-LastCommand "Checking the release index before committing"
    if ($treeBeforeCommit -cne $sourceTree) { throw 'The staged source changed during packaging. No release commit or tag was created; rerun the release.' }
    Invoke-TcampCheckedCommand -FilePath "git" -Arguments $commitArgs

    $releaseCommit = (& git rev-parse HEAD).Trim()
    Test-LastCommand "Reading the release commit"
    $committedTree = (& git rev-parse "$releaseCommit`^{tree}").Trim()
    Test-LastCommand "Checking the committed release source tree"
    if ($committedTree -cne $sourceTree) { throw 'The release commit differs from the packaged source (for example, a commit hook changed it). No release tag was created.' }
    Invoke-TcampCheckedCommand -FilePath "git" -Arguments @("tag", "-a", $tag, $releaseCommit, "-m", $tag)

    if ($NoPush) {
        Write-Host "Created local commit, tag, and package for $tag. -NoPush was set, so nothing was pushed or uploaded."
        return
    }

    Invoke-TcampCheckedCommand -FilePath "git" -Arguments @("push", "origin", $branch)
    Invoke-TcampCheckedCommand -FilePath "git" -Arguments @("push", "origin", $tag)

    # Keep old /releases/latest clients on their existing compatible Stable release.
    $legacyLatest = (& gh api repos/XIVIX134/TCAMultiplayerMod/releases/latest --jq .tag_name).Trim()
    Test-LastCommand "Reading the legacy latest release"
    & gh release view $tag *> $null
    if ($LASTEXITCODE -eq 0) { throw "Release $tag already exists; published assets are immutable." }
    $notesPath = Join-Path ([IO.Path]::GetTempPath()) ("tcamp-notes-" + [Guid]::NewGuid() + ".md")
    try {
        Write-TcampUtf8NoBom $notesPath $releaseNotes
        $releaseArgs = @("release", "create", $tag, $package.ZipPath, $package.DllSha256Path,
            $package.ZipSha256Path, $package.CatalogEntryPath, "--title", $tag, "--notes-file", $notesPath,
            "--verify-tag", "--latest=false")
        if ($Draft) { $releaseArgs += "--draft" }
        if ($Prerelease -or $versionInfo.Branch -eq 'T') { $releaseArgs += "--prerelease" }
        Invoke-TcampCheckedCommand -FilePath "gh" -Arguments $releaseArgs
    } finally { Remove-Item -LiteralPath $notesPath -ErrorAction SilentlyContinue }
    $latestAfter = (& gh api repos/XIVIX134/TCAMultiplayerMod/releases/latest --jq .tag_name).Trim()
    Test-LastCommand "Verifying the legacy latest release"
    if ($latestAfter -ne $legacyLatest) { throw "Legacy latest changed unexpectedly. Restore $legacyLatest before distributing this release." }
    Write-Host "Release assets uploaded. The catalog entry remains unapproved until verified and added to updates.json."

    gh release view $tag --json tagName,url,assets
}
finally {
    Pop-Location
    if ($null -ne $sourceSnapshot) { Remove-TcampReleaseSourceSnapshot $sourceSnapshot }
}
