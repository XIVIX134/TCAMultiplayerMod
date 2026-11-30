function Assert-TcampTestFilesAvailable {
    param([Parameter(Mandatory)][string]$Directory, [bool]$Headless = $true)
    $forbidden = @('BepInEx/plugins/TCAMP.RuntimeProbe.dll')
    if ($Headless) {
        $forbidden += 'BepInEx/patchers/TCAMP.TestIsolation.dll'
        $forbidden += 'BepInEx/plugins/TCAMouseFlight/TCAMouseFlight.dll.tcamp-headless-disabled'
    }
    foreach ($relative in $forbidden) {
        if (Test-Path -LiteralPath (Join-Path $Directory $relative)) {
            throw "Pre-existing test asset; restore its owning run before launch: $relative"
        }
    }
}

function Remove-TcampOwnedTestFile {
    param([Parameter(Mandatory)][string]$Path, [string]$ExpectedSha256)
    if (!(Test-Path -LiteralPath $Path)) { return }
    if (!$ExpectedSha256 -or (Get-FileHash -LiteralPath $Path).Hash -ne $ExpectedSha256) {
        throw "Test file ownership/hash is unverified; leaving it intact: $Path"
    }
    Remove-Item -LiteralPath $Path -Force
}
