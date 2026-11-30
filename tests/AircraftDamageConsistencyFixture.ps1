[CmdletBinding()]
param([string]$DamageSourcePath, [Parameter(Mandatory=$true)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$DamageSourcePath) { $DamageSourcePath = Join-Path $repo 'src/Sync/NativeWorldDamage.cs' }
$destination = [IO.Path]::GetFullPath($OutputDirectory)
if ([IO.Path]::GetPathRoot($destination) -ine 'C:\') { throw 'All fixture output must be on C:.' }
if (Test-Path -LiteralPath $destination) { throw 'Choose a new fixture evidence directory.' }
New-Item -ItemType Directory -Path $destination | Out-Null

# Reuse the established complete-adapter terminal fixture without editing it.
# The only additions to its native doubles are explicit mutation refusal and a
# living campaign identity. Existing terminal and canonical-reason cases run too.
$runner = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'TerminalDamageCaptureFixture.ps1'))
$runner = $runner.Replace('$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ''..''))', ('$repository = ''' + $repo.Replace("'", "''") + "'"))
$runner = $runner.Replace("'tests/TerminalDamageCaptureTests.cs', 'tests/CanonicalExplosionPresentationTests.cs'", "'tests/TerminalDamageCaptureTests.cs', 'tests/CanonicalExplosionPresentationTests.cs', 'tests/AircraftDamageConsistencyFixtureTests.cs'")
$runner = $runner.Replace("'/target:exe',", "'/target:exe', '/main:AircraftDamageConsistencyFixtureTests',")
$injection = @'
$doublePath = Join-Path $fixtureRoot 'TerminalDamageCaptureTests.cs'
$double = [IO.File]::ReadAllText($doublePath)
$double = $double.Replace('public bool IsDestroyed, IsInvincible;', 'public bool IsDestroyed, IsInvincible, RefuseImpact;')
$double = $double.Replace('            Impacts++;', '            if (RefuseImpact) return; Impacts++;')
$double = $double.Replace('=> new CampaignEntity();', '=> new CampaignEntity { EntityId = 31, IsAlive = true };')
[IO.File]::WriteAllText($doublePath, $double)
'@
$runner = $runner.Replace('$dotnet = (Get-Command dotnet -CommandType Application).Source', $injection + "`n" + '$dotnet = (Get-Command dotnet -CommandType Application).Source')
$runnerFile = Join-Path $destination 'run.ps1'
[IO.File]::WriteAllText($runnerFile, $runner)
Copy-Item -LiteralPath $PSCommandPath -Destination $destination
& $runnerFile -DamageSourcePath $DamageSourcePath -OutputDirectory (Join-Path $destination 'fixture')
exit $LASTEXITCODE
