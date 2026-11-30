Set-StrictMode -Version Latest

function Get-TcampRepositoryRoot {
    return [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
}

function Resolve-TcampRepositoryPath {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,

        [string]$Root = (Get-TcampRepositoryRoot)
    )

    if ([System.IO.Path]::IsPathRooted($Path)) {
        return [System.IO.Path]::GetFullPath($Path)
    }

    return [System.IO.Path]::GetFullPath((Join-Path $Root $Path))
}

function ConvertTo-TcampReleaseVersion {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Version
    )

    $raw = $Version.Trim()
    if ([string]::IsNullOrWhiteSpace($raw)) {
        throw "Version cannot be empty."
    }

    $tagVersion = if ($raw.StartsWith("v", [System.StringComparison]::OrdinalIgnoreCase)) {
        $raw.Substring(1)
    }
    else {
        $raw
    }

    if ($tagVersion -cnotmatch '\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)-([ST])\z') {
        throw "Version '$Version' is invalid. Use Major.Minor.Hotfix-S or -T, for example 1.0.0-T."
    }
    $branch = $Matches[4]
    $numericVersion = "$($Matches[1]).$($Matches[2]).$($Matches[3])"
    foreach ($part in $numericVersion.Split('.')) {
        if ([long]$part -gt 65534) { throw 'Version components must fit the assembly metadata (0..65534).' }
    }

    return [pscustomobject]@{
        Tag = "v$tagVersion"
        TagVersion = $tagVersion
        PackageVersion = $tagVersion
        NumericVersion = $numericVersion
        Branch = $branch
        AssemblyVersion = "$numericVersion.0"
    }
}

function Get-TcampReleaseDefinition {
    param([string]$Root = (Get-TcampRepositoryRoot))
    [xml]$definition = Get-Content -LiteralPath (Join-Path $Root 'src/Release.props')
    $properties = $definition.Project.PropertyGroup
    $version = ConvertTo-TcampReleaseVersion $properties.TcampVersion
    if ($version.Branch -cne $properties.TcampSupportedBranch) { throw 'Release suffix does not match the verified game branch.' }
    return [pscustomobject]@{
        Version = $version
        GameVersion = [string]$properties.TcampGameVersion
        SteamBuild = [string]$properties.TcampSteamBuild
        GameModuleId = [string]$properties.TcampGameModuleId
        GameSha256 = [string]$properties.TcampGameSha256
        NetworkRevision = [string]$properties.TcampNetworkRevision
    }
}

function Write-TcampUtf8NoBom {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,

        [Parameter(Mandatory = $true)]
        [string]$Content
    )

    $encoding = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($Path, $Content, $encoding)
}

function Get-TcampChangelogSection {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Content,

        [Parameter(Mandatory = $true)]
        [string]$Heading
    )

    $escapedHeading = [regex]::Escape($Heading)
    $match = [regex]::Match(
        $Content,
        "(?ms)^## $escapedHeading\s*\r?\n(?<body>.*?)(?=^## |\z)")

    if (!$match.Success) {
        return $null
    }

    return $match.Groups["body"].Value.Trim()
}

function Test-TcampMeaningfulChangelogBody {
    param([string]$Body)

    if ([string]::IsNullOrWhiteSpace($Body)) {
        return $false
    }

    $lines = $Body -split "\r?\n" |
        ForEach-Object { $_.Trim() } |
        Where-Object { $_ -and $_ -notmatch '^-\s*Add new changes here before running' }

    return @($lines).Count -gt 0
}

function Invoke-TcampCheckedCommand {
    param(
        [Parameter(Mandatory = $true)]
        [string]$FilePath,

        [string[]]$Arguments = @()
    )

    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$FilePath $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
    }
}
