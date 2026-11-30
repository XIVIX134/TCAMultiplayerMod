[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$EntryPaths,
    [Parameter(Mandatory)][string]$OutputPath,
    [string]$ExistingCatalog,
    [string[]]$Approve = @()
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'ReleaseCommon.ps1')
$records = [ordered]@{}
if ($ExistingCatalog) {
    $catalog = Get-Content -LiteralPath $ExistingCatalog -Raw | ConvertFrom-Json
    if ($catalog.Schema -ne 1) { throw 'Unsupported catalog schema' }
    foreach ($entry in $catalog.Packages) {
        if ($records.Contains($entry.Version)) { throw 'Duplicate release in existing catalog' }
        $records.Add($entry.Version, $entry)
    }
}
foreach ($path in $EntryPaths) {
    $entry = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    $version = ConvertTo-TcampReleaseVersion $entry.Version
    if ($entry.Version -cne $version.PackageVersion -or $entry.Branch -cne $version.Branch -or
        $entry.PackageName -cne "TCAMP-$($version.Tag)-plugin.zip" -or
        $entry.PackageSha256 -notmatch '\A[a-fA-F0-9]{64}\z' -or $entry.PluginSha256 -notmatch '\A[a-fA-F0-9]{64}\z' -or
        $entry.PackageSize -le 0 -or $entry.PackageSize -gt 67108864 -or
        $entry.PackageUrl -notmatch '\Ahttps://' -or $entry.Readiness -cnotin @('recommended', 'experimental') -or
        $entry.MinimumUpdater -lt 1 -or @($entry.Games).Count -eq 0) { throw "Invalid catalog entry: $path" }
    foreach ($game in $entry.Games) {
        $moduleId = [guid]::Empty
        if (!$game.Version -or ![guid]::TryParse($game.ModuleId, [ref]$moduleId) -or $moduleId -eq [guid]::Empty -or
            $game.Sha256 -notmatch '\A[a-fA-F0-9]{64}\z' -or $game.SteamBuild -notmatch '\A[1-9][0-9]*\z') {
            throw "Invalid game fingerprint: $path"
        }
    }
    if ($records.Contains($entry.Version)) {
        $old = $records[$entry.Version]
        if ($old.PackageSha256 -ne $entry.PackageSha256 -or $old.PluginSha256 -ne $entry.PluginSha256 -or
            $old.PackageSize -ne $entry.PackageSize -or $old.PackageUrl -ne $entry.PackageUrl) {
            throw "Published package $($entry.Version) is immutable; assign changed files a new version."
        }
    }
    $records[$entry.Version] = $entry
}
foreach ($version in $Approve) {
    if (!$records.Contains($version)) { throw "Cannot approve missing release $version" }
    if ($records[$version].Revoked) { throw "Cannot approve revoked release $version" }
    $records[$version].Approved = $true
}
$result = [ordered]@{ Schema = 1; Packages = @($records.Values) }
Write-TcampUtf8NoBom ([IO.Path]::GetFullPath($OutputPath)) ($result | ConvertTo-Json -Depth 10)
Write-Host "Catalog written locally: $OutputPath. No files were published."
