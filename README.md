# TCAMP

TCAMP (Tiny Combat Arena Multiplayer) is a BepInEx/Harmony mod for Tiny Combat
Arena that adds Direct IP and Steam multiplayer support for dogfighting and
campaign co-op, with shared combat/world state, lobby mod profiles, late joining
and returning-player recovery.

This repository contains the mod source only. It does not redistribute Tiny
Combat Arena, Unity, BepInEx, Harmony, or other third-party/game assemblies.

## Current Status

Current development build: **1.1.0-T**

This build targets **Tiny Combat Arena 0.18.2.1T**, Steam's `testers` branch,
**build 25143682**. Startup verifies the actual game files before multiplayer
patches load. Unsupported builds can still check for a compatible update.
The host and all players must use the same TCAMP build. This release uses
network revision `14`.
Dogfight (Free-for-All & Team), Campaign Co-op, and SA-2 radar/launcher/missile
synchronization are supported.

### New in 1.1.0-T

- **Mod Sync** adapts downloads to each connection and shows download speed
  and estimated time remaining. See the [transfer measurements](docs/transfer-and-api-validation.md).
- **[Modding API 2](docs/modding-api.md)** lets plugin authors add lobby
  settings, custom rules and shared objectives. The [Flight Goals example](examples/FlightGoals/FlightGoals.cs)
  shows how to award a Campaign bonus through the scoreboard.

### Multiplayer features

- **Unified Host-Authoritative World Sync:** Shared object identities, host-owned
  combat outcomes, damage, countermeasures, ammunition, and automatic repair of
  missing world state. The automated suite passes **1,312+ tests**, backed by
  isolated 2- and 3-peer local native-game verification.
- **Points System (alongside K/D):** Host-authoritative scoring for air kills,
  forced ejections vs. pilot survival, assists, tiered AI/campaign targets,
  campaign objectives, safe landings/rearms, and friendly-fire/self-crash penalties,
  displayed on live HUD chips, floating point toasts, kill/points feed, `TAB`
  scoreboard, and respawn screens.
- **Native Tiny Combat Arena UI:** Redesigned multiplayer menus, Steam lobby
  browser, two-column squadron lobby, isolated Mod Sync review/progress, respawn
  overlays, and in-game HUD built with TCA's own fonts, borders, and stepped controls.

See [the measured before/after sync report](docs/sync-overhaul-validation.md) and
[session validation](docs/session-flow-validation.md) for local verification evidence;
live Internet/Steam playtesting remains recommended before Stable promotion.

Steam connections now use SteamNetworkingSockets and Steam Datagram Relay through
the game's existing Facepunch library. Direct UDP follows Windows routing without
pinning an automatically chosen adapter. See
[connection changes and validation](docs/connection-stability-validation.md) for
the routing regressions, lobby/recovery checks and remaining live Steam testing.

Versions use `Major.Minor.Hotfix-S/T`: S targets Stable; T targets Test. The
updater matches the branch and verified game build before comparing the three
numbers. Downloads are verified and applied after exit with a compatible backup.
The independent startup path remains available if gameplay cannot initialize.
BepInEx uses numeric loader version `1.0.0`.

TCAMP `1.0.0-T` and later check for compatible updates on launch by default.
Players on `0.4.2-preview` need to [install the testers build manually](https://github.com/XIVIX134/TCAMultiplayerMod/releases/tag/v1.1.0-T)
once because that preview has automatic updates disabled. See [versioning, updater operation and
release migration](docs/versioning-and-updater.md).

Mod Sync now prepares separate lobby setups, keeps verified game-mod content
cached across sessions, and downloads only missing or changed files. Personal
mods, Workshop content and plugins are preserved. Restart/rejoin verifies the
actual loaded setup; returning to normal mods keeps the downloads for later.
See [Mod Sync behavior and validation](docs/mod-sync-validation.md) for measured
zero-byte cached rejoins, recovery checks and remaining WAN/Steam validation.

Hosts can now allow joining a running mission. New arrivals load and catch up
without reloading everyone else. Returning players have a three-minute reservation
and keep their identity, score and surviving aircraft, including damage and ammunition.
Turning off new mid-mission joins still permits these returning players. Reconnect
information survives a game restart in the mod's own recovery storage. Loading has
progress/cancellation controls; replays and the next campaign mission keep the group
in a shared lobby with fresh ready checks. See [session behavior and evidence](docs/session-flow-validation.md).

Returning players can now replace their old connection after a crash without
waiting for its timeout, including when the lobby is full. See the
[reconnect fix and measurements](docs/reconnect-recovery-validation.md) and the
[preceding stress-testing report](docs/testing-pass-2026-10-24.md) for local results
and the remaining Steam/Internet testing limits.

For this machine's Host/Client game copies, the
[local multiplayer launcher](docs/local-test-launcher.md) builds this unified
main checkout and verifies the installed version. `-DeployOnly` installs without
starting the games.

## Requirements

- Windows
- Tiny Combat Arena **0.18.2.1T**, `testers` branch, Steam build **25143682**
- BepInEx installed in the game
- .NET SDK capable of building `net472` projects
- Visual Studio 2022 or Build Tools with .NET Framework 4.7.2 targeting pack

## Local Reference Assemblies

The project needs compile-time DLL references from your own game and BepInEx
install. These DLLs live in `libs/` locally and are ignored by git.

Populate them with:

```powershell
.\scripts\CopyReferenceAssemblies.ps1 -GamePath "C:\Program Files (x86)\Steam\steamapps\common\Tiny Combat Arena"
```

If BepInEx is not installed under the game folder, pass its root folder:

```powershell
.\scripts\CopyReferenceAssemblies.ps1 `
  -GamePath "C:\Program Files (x86)\Steam\steamapps\common\Tiny Combat Arena" `
  -BepInExPath "C:\path\to\game-or-bepinex-root"
```

Do not commit files from `libs/`.

## Build

```powershell
dotnet restore .\TCAMP.sln
dotnet build .\TCAMP.sln -c Release
```

The built plugin is:

```text
src\bin\Release\net472\TCAMP.dll
```

Copy it into the game's `BepInEx\plugins` folder.

## Tests

```powershell
dotnet test .\TCAMP.sln -c Release
```

The tests still require the local reference assemblies because the mod project
references game/runtime types.

## Repository Checks

Before publishing or opening a pull request, run:

```powershell
.\scripts\AssertPublishable.ps1
```

This catches accidentally tracked DLLs, logs, local game copies, decompiler
output, and build artifacts.

## Test package

Build and package locally with:

```powershell
dotnet test .\TCAMP.sln -c Release
.\scripts\PackageRelease.ps1 -Version 1.0.0-T
```

The output is `release\TCAMP-v1.0.0-T-plugin.zip`, ZIP/DLL SHA256 checksums and
an unapproved catalog entry. Existing package paths are never overwritten.
The package contains only the plugin, not the game or BepInEx loader.
See [tester build notes](docs/TESTER_BUILD_0.18.2.1T.md) for the game changes and
compatibility scope. Publish with tag `v1.0.0-T` and `--latest=false`; follow the
[catalog publication and migration steps](docs/versioning-and-updater.md).

## Release

Run releases from a local machine that already has `libs/` populated and the
GitHub CLI authenticated:

```powershell
.\scripts\Release-Version.ps1 -Version 1.0.0-T -Message "Release 1.0.0-T" -RunTests
```

The release helper updates `src\Release.props` and this README, stages all
non-ignored changes, promotes the `CHANGELOG.md`
`Unreleased` section into the new version, builds `TCAMP.dll`, creates
the branch-labeled package, commits, tags, pushes `main` and the tag, and creates
the GitHub release with notes, ZIP, checksums and an unapproved catalog entry.
It keeps GitHub's legacy latest release unchanged. Approve and publish the
catalog separately after verifying uploaded assets.

Before running it, replace the placeholder under `CHANGELOG.md` `Unreleased`
with the release notes for the next version.

Use this helper instead of manually pushing a release tag. GitHub-hosted runners
do not have the local Tiny Combat Arena, Unity, or BepInEx reference DLLs needed
to build the plugin, so the workflow only validates repository hygiene on tag
pushes.

Useful options:

- `-StagedOnly` commits only your already staged changes plus the version bump.
- `-Closes 39,40` adds `Fixes #39` and `Fixes #40` to the release commit.
- `-RunTests` runs `dotnet test .\TCAMP.sln -c Release` before committing.
- `-NoPush` creates the local commit, tag, and zip without pushing or uploading.

## Project Layout

- `src/Core` - session state, config, logging, and connection orchestration
- `src/Transport` - UDP and Steam transport abstractions
- `src/Protocol` - packet types, serialization, routing, reliability helpers
- `src/Game` - lobby, spawning, score, map/loadout/airfield helpers
- `src/Sync` - local state reads, interpolation, remote aircraft management
- `src/Combat` - gun, missile, bomb, radar, damage, explosion, collision sync
- `src/Patches` - Harmony patches into the base game
- `src/UI` - multiplayer menu, scoreboard, respawn UI
- `tests` - NUnit protocol/session/unit tests
- `scripts` - repo setup and publication checks

## License

No open-source license has been selected yet. Choose and add a license before
publishing this repository publicly.
