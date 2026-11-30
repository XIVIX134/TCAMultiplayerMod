[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [string]$Configuration = 'Release',
    [string]$ProjectPath = 'src/TCAMP.csproj',
    [string]$OutputRoot = 'release',
    [string]$MetadataPath,
    [ValidateSet('recommended', 'experimental')][string]$Readiness = 'recommended',
    [switch]$NoBuild
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseCommon.ps1')
$root = Get-TcampRepositoryRoot
$definition = Get-TcampReleaseDefinition
$versionInfo = ConvertTo-TcampReleaseVersion $Version
if ($versionInfo.PackageVersion -cne $definition.Version.PackageVersion) { throw 'Requested version does not match src/Release.props.' }
$project = Resolve-TcampRepositoryPath $ProjectPath
$output = Resolve-TcampRepositoryPath $OutputRoot
if (!$NoBuild) { Invoke-TcampCheckedCommand 'dotnet' @('build', $project, '-c', $Configuration) }
$dllPath = Join-Path (Split-Path -Parent $project) "bin/$Configuration/net472/TCAMP.dll"
if (!(Test-Path -LiteralPath $dllPath)) { throw "Missing build: $dllPath" }
$fileInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($dllPath)
if (($fileInfo.ProductVersion -split '\+')[0] -cne $versionInfo.PackageVersion -or $fileInfo.FileVersion -ne $versionInfo.AssemblyVersion) {
    throw 'Built DLL version does not match the release definition. Rebuild before packaging.'
}
$gameDll = Join-Path $root 'libs/Assembly-CSharp.dll'
if ((Get-FileHash -LiteralPath $gameDll).Hash -ne $definition.GameSha256) { throw 'Build references do not match the verified game fingerprint.' }
$packageName = "TCAMP-$($versionInfo.Tag)-plugin"
$packageDir = Join-Path $output $packageName
$zipPath = Join-Path $output "$packageName.zip"
$dllShaPath = Join-Path $output "$packageName.dll.sha256"
$zipShaPath = "$zipPath.sha256"
$entryPath = Join-Path $output "$packageName.entry.json"
foreach ($path in @($packageDir, $zipPath, $dllShaPath, $zipShaPath, $entryPath)) {
    if (Test-Path -LiteralPath $path) { throw "Refusing to overwrite an immutable package: $path. Use a new output directory for local rebuilds." }
}
$plugins = Join-Path $packageDir 'BepInEx/plugins'
New-Item -ItemType Directory -Path $plugins -Force | Out-Null
Copy-Item -LiteralPath $dllPath -Destination (Join-Path $plugins 'TCAMP.dll')
$branchName = if ($versionInfo.Branch -eq 'T') { 'Test (Steam testers)' } else { 'Stable (Steam public)' }
$readme = @"
TCAMP $($versionInfo.PackageVersion)

Game: Tiny Combat Arena $($definition.GameVersion), $branchName, Steam build $($definition.SteamBuild).
Network compatibility: TCAMP/$($definition.NetworkRevision)/$($definition.GameVersion)/$($definition.GameModuleId).
Every player must use a compatible game build and network protocol.

Install BepInEx, then copy this package's BepInEx folder into the game directory.
Existing 0.4.2-preview users need this one-time manual install: their updater is disabled.
This updater matches S/T and verified game files before comparing version numbers.
It uses the approved compatibility catalog, and never GitHub's global latest release.
Updates are verified, staged, and applied after game exit with a backup.

Only TCAMP.dll is included. No game, Unity, BepInEx, Harmony, or other third-party assemblies are redistributed.
"@
Write-TcampUtf8NoBom (Join-Path $packageDir 'README.txt') $readme
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
# Write explicit POSIX forward-slash ZIP entries so Windows PowerShell 5.1
# does not emit backslash entry names rejected by strict ZIP consumers.
$zipStream = [IO.File]::Create($zipPath)
try {
    $archive = [IO.Compression.ZipArchive]::new($zipStream, [IO.Compression.ZipArchiveMode]::Create, $false)
    try {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $plugins 'TCAMP.dll'), 'BepInEx/plugins/TCAMP.dll', [IO.Compression.CompressionLevel]::Optimal) | Out-Null
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $packageDir 'README.txt'), 'README.txt', [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
    finally { $archive.Dispose() }
}
finally { $zipStream.Dispose() }
$dllHash = (Get-FileHash -LiteralPath $dllPath).Hash.ToLowerInvariant()
$zipHash = (Get-FileHash -LiteralPath $zipPath).Hash.ToLowerInvariant()
Write-TcampUtf8NoBom $dllShaPath "$dllHash  TCAMP.dll`n"
Write-TcampUtf8NoBom $zipShaPath "$zipHash  $packageName.zip`n"
$entry = [ordered]@{
    Version = $versionInfo.PackageVersion; Branch = $versionInfo.Branch
    Approved = $false; Revoked = $false; Readiness = $Readiness; MinimumUpdater = 1
    NetworkRevision = $definition.NetworkRevision
    Games = @([ordered]@{ Version = $definition.GameVersion; ModuleId = $definition.GameModuleId
        Sha256 = $definition.GameSha256; SteamBuild = $definition.SteamBuild })
    PackageName = "$packageName.zip"
    PackageUrl = "https://github.com/XIVIX134/TCAMultiplayerMod/releases/download/$($versionInfo.Tag)/$packageName.zip"
    PackageSize = (Get-Item -LiteralPath $zipPath).Length
    PackageSha256 = $zipHash; PluginSha256 = $dllHash
}
Write-TcampUtf8NoBom $entryPath ($entry | ConvertTo-Json -Depth 8)
$metadata = [pscustomobject]@{
    Tag = $versionInfo.Tag; PackageVersion = $versionInfo.PackageVersion; AssemblyVersion = $versionInfo.AssemblyVersion
    DllPath = $dllPath; ZipPath = $zipPath; DllSha256Path = $dllShaPath; DllSha256 = $dllHash
    ZipSha256Path = $zipShaPath; ZipSha256 = $zipHash; CatalogEntryPath = $entryPath
}
if ($MetadataPath) { Write-TcampUtf8NoBom (Resolve-TcampRepositoryPath $MetadataPath) ($metadata | ConvertTo-Json) }
$metadata
