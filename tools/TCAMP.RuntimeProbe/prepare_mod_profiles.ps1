param([string]$Evidence = 'release/mod-sync-validation', [switch]$ClearClient, [switch]$EmptyAll, [switch]$IncludeObserver,
    [string]$FixtureNonce = '',
    [ValidateSet('Host','Client','Observer')][string]$OnlyRole)
$ErrorActionPreference = 'Stop'
$workspace = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $workspace 'libs/Newtonsoft.Json.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $workspace 'src/bin/Release/net472/TCAMP.dll'))
$game = '0.18.2.1T/483b3962-4275-468c-8379-68682a482c9a'
$results = @()
# Unique, still-valid JSON whitespace makes each cold-transfer fixture new content
# without deleting any pre-existing cache. Empty nonce preserves older fixtures.
$nonceWhitespace = -join ([Text.Encoding]::UTF8.GetBytes($FixtureNonce) | ForEach-Object {
    for ($bit = 0; $bit -lt 8; $bit++) { if ($_ -band (1 -shl $bit)) { "`t" } else { ' ' } }
})
$profileRoles = @('Host','Client')
if ($IncludeObserver) { $profileRoles += 'Observer' }
if ($OnlyRole) { $profileRoles = @($OnlyRole) }
foreach ($role in $profileRoles) {
    $gameRoot = if ($role -eq 'Observer') { Join-Path $workspace 'release/sync-overhaul/game-observer' } else { "Z:\TinyCombatArenaMP\TinyCombatArena[$role]" }
    $cacheRoot = Join-Path $gameRoot 'BepInEx/cache/TCAMP/ModSync'
    $existed = Test-Path -LiteralPath $cacheRoot
    $store = [TCAMultiplayer.Compatibility.ModContentStore]::new($cacheRoot, 8589934592)
    if ($role -eq 'Client' -and $ClearClient) {
        $original = Get-Content -LiteralPath (Join-Path $workspace "$Evidence/initial-native-profile-tokens.json") -Raw | ConvertFrom-Json
        if (($original | Where-Object Role -eq 'Client').Existed) { throw 'Refusing to clear pre-existing client cache' }
        $store.ClearUnused([Collections.Generic.HashSet[string]]::new())
    }
    $sources = [Collections.Generic.List[TCAMultiplayer.Compatibility.ModProfileSource]]::new()
    if ($role -eq 'Host' -and !$EmptyAll) {
        foreach ($name in @('TCAMP isolated Alpha','TCAMP isolated Beta')) {
            $source = Join-Path $cacheRoot "probe-source/$name"
            [IO.Directory]::CreateDirectory((Join-Path $source 'Data/Database')) | Out-Null
            [IO.File]::WriteAllText((Join-Path $source 'Mod.json'), (@{Name=$name;Description='Isolated native profile verification';Assets=@()} | ConvertTo-Json -Compress))
            $count = if ($name.EndsWith('Alpha')) { 524288 } else { 524295 }
            [IO.File]::WriteAllText((Join-Path $source 'Data/Database/TCAMPVerification.json'), ('[]' + $nonceWhitespace + (' ' * $count)))
            $entry = [TCAMultiplayer.Compatibility.ModProfileSource]::new()
            $entry.Id = "native:$name"; $entry.Name = $name; $entry.Root = $source; $entry.Source = 'Native verification'
            $sources.Add($entry)
        }
    }
    $manifest = [TCAMultiplayer.Compatibility.ModProfileManifest]::Capture($game, $sources, $store, [Threading.CancellationToken]::None)
    [void]$store.BuildProfile($manifest, [Threading.CancellationToken]::None)
    $ticket = [TCAMultiplayer.Compatibility.ModActivation]::new()
    $ticket.Token = [Guid]::NewGuid().ToString('N'); $ticket.Profile = $manifest.Hash; $ticket.Game = $game
    $ticket.CreatedUtc = [DateTime]::UtcNow; $ticket.ParentPid = [int]::MaxValue
    [IO.File]::WriteAllText((Join-Path $cacheRoot 'activation.json'), [Newtonsoft.Json.JsonConvert]::SerializeObject($ticket))
    $results += [pscustomobject]@{Role=$role;Token=$ticket.Token;Profile=$manifest.Hash;Cache=$cacheRoot;Existed=$existed;Bytes=$manifest.TotalBytes}
}
$results | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $workspace "$Evidence/native-profile-tokens.json")
$results | Format-Table
