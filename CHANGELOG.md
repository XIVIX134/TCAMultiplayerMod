# Changelog

All notable changes to TCAMP are tracked here.

## Unreleased

- Add new changes here before running `.\scripts\Release-Version.ps1`.

## v0.4.2 preview - 2026-10-20

### Requirements

- **For Tiny Combat Arena 0.18.2.1T only: Steam's `testers` branch, build 25143682.** Other game builds are rejected before multiplayer patches load.
- Based on [v0.4.1](https://github.com/XIVIX134/TCAMultiplayerMod/releases/tag/v0.4.1), with dogfight and campaign co-op as the available multiplayer modes.
- **Every player must install this updated preview.** Network revision `0.4.2-preview/2` is incompatible with the initial preview and older releases.

### Added

- SA-2 support in campaign co-op: radar locks appear on client RWR, launcher ammunition and reloads stay synchronized, and sites show their ground decoration.
- Campaign missiles follow the host's trajectory and target changes on clients, including booster separation, motor stages, and their final destruction position.

### Changed

- New dogfight sessions default to the new Sand Island. Campaign missions retain their authored maps.
- Updated missile and bomb callbacks for the tester game's API.
- The in-game version is `0.4.2 preview`; the release tag and package version are `v0.4.2-preview` and `0.4.2-preview`.
- Stable-release update checks are disabled in this tester-only preview.

### Fixed

- Campaign missiles retain their actual launcher or aircraft identity instead of being attributed to the hosting player.
- Missiles can correctly target the host player, switch targets, and lose guidance when their radar is destroyed.
- Fixed the tester game's radar-only target-loss cleanup path during hosted campaigns. Missiles wait for their native arming time before self-destructing.
- Prevented duplicate campaign missile explosion effects and late launch packets recreating terminated missiles.
- Rejected client attempts to claim ownership of campaign launchers.

### Validation and scope

- **496 automated tests passed.** Live checks used two simultaneous game instances on one PC over direct UDP.
- Tested dogfight and campaign startup, player missile/bomb synchronization, and a native seven-unit SA-2 site: acquisition, the two-missile limit, retargeting, arming-safe target loss, reloads, radar destruction, RWR, motor stages, and site visuals.
- Native V-750 damage packets reached the client with the launcher's identity. Test aircraft were invincible to keep the scenario running; this did not verify a final pilot kill.
- Three or more players, separate computers, Internet/Steam P2P, full campaign progression, and third-party content compatibility have not been tested.
- Instant Action strike co-op is not included. The base game's documented chaff and AI-versus-SA-2 issues remain.

### Installation

Install BepInEx, then extract `TCAMP-v0.4.2-preview-plugin.zip` into the matching game folder, replacing `BepInEx/plugins/TCAMP.dll`. The attached `.dll.sha256` file verifies that DLL. The package includes no game files or mod loader.

## v0.4.1 - 2026-07-06

### Added

- Campaign kills now count: destroying campaign AI aircraft, SAMs, and other enemy units in co-op credits the kill to the player who landed the fatal blow, on every player's scoreboard.
- The scoreboard now shows a kill feed of the most recent kills in the match.

### Changed

- Ejecting no longer counts as a death — if your pilot gets out, you lose the aircraft but keep the pilot, and your death count stays put. A death is only recorded when the pilot actually goes down with the plane.
- Rearming at the runway now refreshes your weapons, fuel, and ammo on other players' machines too, even when you keep the same loadout.

### Fixed

- Kills by campaign AI, SAMs, or the environment can no longer be miscredited to a player — the host now validates who actually caused each hit.
- Wings and other parts shot off an aircraft now reliably disappear on other players' screens, including duplicate-named parts and after respawns.
- Cleaned up leftover mission-event hooks between campaign missions that could cause errors after a mission ended.

## v0.4.0 - 2026-07-05

### Added

- **Campaign co-op multiplayer** — the host can pick a campaign mission in the lobby and play it with friends against the AI. Everyone shares the same battlefield: ground and sea units, mission objectives, tickets, time of day, and the pilot pool stay in sync for all players.
- Campaign briefings and dogfight death screens now use the game's own map menu — review the map, change your aircraft and loadout, and take off again from one screen.
- Joining a session while a match is running now shows a "game in progress" notice in the lobby, so you can wait for the host to return instead of being dropped into the middle of a match.

### Changed

- Smoother movement for other players' aircraft and campaign vehicles, with noticeably lower network bandwidth during busy fights.
- Better performance in large battles — fewer stutters and less frame-time cost from bullets, explosions, and the scoreboard.
- More reliable respawning and spawn placement at airfields.
- Fairer scorekeeping: friendly fire no longer grants kill credit, and kill/death tracking is more reliable across respawns.
- Verbose logging and the deep performance profiler are now off by default; both can be re-enabled in the mod's config file.

### Fixed

- Fixed the rearm/refuel screen going blank when a loadout contains missing or modded weapon data.
- Fixed campaign bases endlessly producing vehicles when their unit data is missing on your machine.
- Fixed a flood of errors (and a stalling HUD) when your radar or target selection still pointed at a unit that had already been destroyed in multiplayer.
- Many smaller multiplayer stability fixes across radar locks, kill confirmation, and returning to the lobby.

## v0.3.2 - 2026-06-23

- Added multiplayer Discord Rich Presence updates for lobbies, loading, gameplay, downed, and respawn states, including map/aircraft display names and a stable match timer.
- Improved damage sync so critical-hit settings, hit collider paths, and weapon categories are preserved when remote damage is serialized and applied.
- Fixed remote damage mirroring so non-local victim clones can show replicated hits without being destroyed by another player's damage packet.
- Improved multiplayer menu sizing for host setup and confirmation dialogs so longer labels and warning text fit more reliably.
- Improved Direct IP hosting and joining so the default port is automatic, custom ports live behind an advanced control, pasted `address:port` values are handled, and timeout messages explain the default/custom port path.

## v0.3.1 - 2026-06-20

- Improved Direct IP routing so hosts listen on all IPv4 adapters while clients dynamically choose the correct local route for LAN, VPN/tunnel, or public IP joins.
- Fixed host relay validation for radar lock-lost packets so client unlock events can reach other peers.
- Tightened lobby packet handler cleanup so disposing the lobby only removes its own router handlers.

## v0.3.0 - 2026-06-17

Thanks to @1w7g0 for the Steam Integration PR that provided the Steam multiplayer transport, lobby browser, and related hosting/joining improvements in this release.

### Added

- **Steam multiplayer** — host and join games over Steam with no port forwarding (NAT traversal runs through Steam's relay network), plus a built-in lobby browser that lists open TCAMP sessions by server name, map, and player count for one-click joining.
- Choice of Steam or Direct IP when hosting or joining, selectable in the multiplayer menu.
- Steam host options: lobby visibility (Public or Friends Only) and a toggle to require clients to run matching mods.

### Changed

- Aircraft and loadout pickers now reflect host-enabled availability in the lobby and respawn screen, so players can't select options the host hasn't enabled.
- Mod sync now covers Steam Workshop mods — the host's enabled Workshop mods are included in the compatibility check and sync, and extra Workshop mods on a client are disabled to match the host.
- Joins now time out after 15 seconds instead of hanging on an unresponsive host.
- More reliable aircraft spawning, with airfield/player-slot-based spawn positions and clearer handling of spawn failures.

### Internal

- Mod load-order handling no longer depends on game internals, making it more robust and unit-testable (no change to in-game behavior).
- Added developer documentation and tests across the new transport, selection, and mod-sync code.

## v0.2.3 - 2026-06-15

- Added an optional in-game updater that checks the latest GitHub release on launch.
- Added update staging with DLL verification, backup/pending files, and a restart prompt that applies the new plugin and relaunches the game.
- Changed release packaging to publish a `TCAMP.dll` SHA256 asset instead of a zip checksum, matching the updater's DLL-based hash check.
- Added a Mods folder backup before client mod sync.
- Added the loaded TCAMP version beside the game's native bottom-left version label on the main menu.
- Improved confirmation popup sizing and text autosizing so longer warnings are not cut off.
- Added updater tests for release version comparison, GitHub asset selection, SHA256 parsing, and plugin DLL extraction from release zips.
- Bumped package, assembly, plugin, and README version metadata to `0.2.3`.

## v0.2.2 - 2026-06-15

- Added host/client TCAMP version checks so mismatched builds are rejected with a clear status message.
- Added Mods folder compatibility checks before clients can ready up or mutate lobby selections.
- Added one-click client mod sync from the host for safe mod data files, including chunked transfer progress and game-data reload after sync.
- Added a red confirmation warning before mod sync overwrites changed mod files or removes extra sync-safe files.
- Added an in-game updater that checks GitHub releases at launch, verifies SHA256 checksums, stages changed plugin files, and prompts for a restart.
- Added lobby UI states for mod verification, sync progress, sync cancellation, and blocked/unsyncable mod mismatches.
- Improved direct UDP connection diagnostics with user-facing route/status messages, RTT/traffic snapshots, and version-rejection reporting.
- Improved direct UDP reliability on VPN/TUN and unstable links with automatic local route selection, endpoint refresh handshakes, reconnect grace handling, and low-bandwidth transport presets.
- Added adaptive aircraft-state send rates that back off when reliable queues, retransmits, RTT, or receive gaps indicate poor network quality.
- Improved FlightGame scene teardown and UI rebuild handling when returning to lobby or starting a new session.
- Fixed lobby flow so verified clients announce their configured player name and selections after mod checks complete.
- Added tests for mod file manifest safety/sync behavior, packet serialization, reliability retransmit throttling, lobby verification gates, and transport reconnect behavior.
- Bumped package, assembly, plugin, and README version metadata to `0.2.2`.

## v0.2.1 - 2026-06-11

- Fixed the in-flight/menu cursor state so the pointer hides in flight and returns in menus.
- Fixed Return To Lobby so host/client sessions tear down the flight scene, clear aircraft/clones, and reopen the lobby cleanly.
- Added a reconnect grace window for direct UDP peers to prevent brief dropouts from removing players and desyncing remote damage visuals.
- Prevented late aircraft-state packets from recreating remote clones after returning to the lobby.

## v0.2 - 2026-06-11

- Synced damageable part hits and destroyed parts.
- Mirrored remote aircraft swing wings, spinners, and formation lights.
- Improved remote death/ejection VFX, including burning wrecks and pilot ejection.
- Reset player flight input on respawn to prevent stale ejection state.
- Added respawn-screen aircraft/loadout changes for the next life.
- Added multiplayer Esc menu support with host return-to-lobby and client leave-session flows.
- Bumped package metadata to `0.2.0`.

## v0.1 - 2026-06-04

- First public source release.
