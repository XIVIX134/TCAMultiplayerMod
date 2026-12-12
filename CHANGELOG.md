# Changelog

All notable changes to TCAMP are tracked here.

## Unreleased

- Add new changes here before running `.\scripts\Release-Version.ps1`.

## v1.1.0-T - 2026-12-12

**Targets Tiny Combat Arena 0.18.2.1T (Steam `testers` branch, build 25143682).** Every player in the lobby must install this update (`v1.0.0-T` through `v1.0.2-T` installs automatically check for updates on launch).

### Added

- **Public Multiplayer Modding API**
  - Mod authors can now add custom rules to **Mission Settings**, give pilots extra options under **Your Aircraft & Loadout**, and display in-flight HUD messages.
  - Create shared objectives, track everyone's progress, and award points on the `TAB` scoreboard.
  - Sync settings and player data with late joiners and reconnecting pilots, and send custom messages that expire when a mission ends, a pilot respawns, or a loadout changes.
  - Track joins, disconnects, respawns and rearms, check aircraft damage, ammo and scores, and request aircraft changes from the host.
  - Plugins can require matching versions and gameplay settings when joining a lobby. Players still install BepInEx plugins separately from Mod Sync.
- **Modding Guide & Example Plugin** — Added a [step-by-step guide](https://github.com/XIVIX134/TCAMultiplayerMod/blob/v1.1.0-T/docs/modding-api.md) to building your first multiplayer plugin. The [Flight Goals example](https://github.com/XIVIX134/TCAMultiplayerMod/blob/v1.1.0-T/examples/FlightGoals/FlightGoals.cs) lets the host choose a `+50` or `+100` point bonus for the pilot who completes a shared Campaign objective.
- **Mod Sync Download Speed & ETA** — The Mod Sync screen now shows your current download speed and estimated time remaining alongside the progress bar.

### Improved

- **Faster Steam & Direct IP Mod Sync**
  - Direct IP now requests several parts of a file at once so high-ping downloads spend less time waiting for the host to respond.
  - Steam hosts now adjust upload speeds separately for each joining player based on their ping and connection quality.
  - Moved file reads, compression and verification into the background. Mod Sync now sends compressed data only when it saves bandwidth.

### Fixed

- **Steam Lobby Join Failures** — Fixed an issue where you couldn't join a valid lobby if Steam hadn't finished looking up the lobby owner.
- **Stalled Mod Sync Downloads After Reconnecting** — Fixed Steam downloads getting stuck after a connection drop. Mod Sync now resumes without downloading the parts it already verified.
- **Cancelled Downloads Restarting** — Fixed delayed messages from an earlier download restarting Mod Sync after you pressed `CANCEL JOIN` or interrupting a new download.
- **Corrupted Mod Cache Files** — Mod Sync now replaces damaged files that previously blocked the download and reuses the repaired files the next time you join.

## v1.0.2-T - 2026-12-02

**Targets Tiny Combat Arena 0.18.2.1T (Steam `testers` branch, build 25143682).** Every player in the lobby must install this update (`v1.0.0-T` and `v1.0.1-T` installs will update automatically on launch).

### Fixed

- **Ejection & Camera-Switching Glitches / Crashes:**
  - Fixed camera text crashes when switching cameras onto remote missiles, destroyed targets, or aircraft without a target component (which previously left all cameras turned off).
  - Fixed the external camera snapping to world origin `(0, 0, 0)` with zero-rotation warnings when ejecting, and safely handled aircraft without a pilot proxy.
  - Fixed repeated camera errors after ejecting or dying while in **Padlock** or **Weapon** camera mode, and blocked Padlock from latching onto an unmanned jet after ejection.
- **Map Respawn Screen Camera & Photo Mode Lockouts:**
  - Blocked `F1`–`F11` camera hotkeys while the Map Respawn or Campaign Briefing screen is open so camera keys can no longer tear down the map view or lock aircraft controls behind the menu.
  - Blocked `Esc` from opening the flight Pause Menu / Photo Mode on top of the Map Respawn or Campaign Briefing menu, and automatically exit Photo Mode before switching to the map, ejecting, or returning to your cockpit on respawn so Photo Mode can never trap you outside your jet.
  - Blocked flight/weapon inputs while on the map screen and reset camera-block and eject latches before attaching your newly spawned jet.
- **Unable to Spawn Back After Ejecting or Stalled Requests:**
  - Fixed a host race where ejecting right after spawning or at the same moment your jet exploded could leave your aircraft loss permanently unconfirmed and reject every respawn attempt.
  - Added a 6-second client respawn request timeout that automatically restores the Map Respawn / Campaign Briefing screen with a clear status message if a request stalls, fixed Campaign zero-pilot denial and stuck loadout-selector state, and added recovery if local respawn fails.
- **Lingering Ejected Pilots Across Lives:** Detached parachuting pilots from previous lives are now cleaned up when you respawn or return to the lobby so they no longer clutter camera cycling.

## v1.0.1-T - 2026-12-02

**Targets Tiny Combat Arena 0.18.2.1T (Steam `testers` branch, build 25143682).** Every player in the lobby must install this update (`v1.0.0-T` installs will update automatically on launch).

### Improved

- **High-Ping Dogfight Gunnery:** Added host-side gun lag compensation and faster clock recovery after latency spikes so cannon bursts aimed accurately at maneuvering enemy jets register reliably even at 150–200+ ms ping, with hit sparks and impact effects playing cleanly on close-range hits.
- **Worldwide & Friends-Only Steam Lobbies:** The Steam Lobby Browser now searches worldwide instead of only nearby regions, lists your Steam friends' active **Friends Only** lobbies, and automatically reconnects directly back to the exact Steam lobby after a Mod Sync restart.
- **Strict Version Matching:** Lobbies now require an exact TCAMP version match so older and newer mod versions cannot mix in the same session.

### Fixed

- **Critical-Burn Ejection & Campaign `START SORTIE` Lockout:** Catching fire (critical burn) no longer yanks you out of the cockpit early before your jet actually goes down — you can now stay in the cockpit to fight or eject to save your campaign pilot, and `START SORTIE` / `Respawn` works on the first click without `"Aircraft loss is still being resolved"` errors.
- **Enemy AI & SAM Shootdown Scoring:** Being shot down by enemy AI aircraft, SAMs, or AAA (even after burning for several seconds before hitting the ground) no longer deducts `-50` points as a self-crash, and now displays the enemy unit and weapon (e.g., `SA9 [9M31]`) in the kill feed. Genuine terrain crashes still incur `-50`.
- **Steam Lobby Browser Version Badge:** Fixed the lobby version pill overflowing across the `PILOTS` and `JOIN / YOUR LOBBY` buttons, and now displays the clean version tag (e.g., `v1.0.1-T`).
- **Simultaneous Rearm & Ammo-Belt Switching:** Changing your loadout and gun ammo belt together at the runway now applies cleanly in a single rearm without dropping or desyncing the belt change.

## v1.0.0-T - 2026-11-30

**Targets Tiny Combat Arena 0.18.2.1T (Steam `testers` branch, build 25143682).** Every player in the lobby must install this update. *(Existing `0.4.2-preview` users need a one-time manual install; automatic updates work from `1.0.0-T` onward.)*

### Added

- **Points System (alongside K/D):**
  - Earn points for air kills (`+100`), forcing an enemy pilot to eject (`+60` + kill credit; the ejecting pilot keeps `+25` for surviving with `0` deaths), and combat assists (`+35`).
  - Earn points for destroying AI & campaign targets (fighters `+60`, bombers/helicopters `+45`, ships/SAMs `+40`, ground units `+25`) and completing campaign objectives (`+150` primary, `+75` secondary, `+200` victory).
  - Earn airmanship points for safe landings and rearming (`+25`, or `+40` when bringing a damaged jet home safely).
  - Lose points for bailing out of an undamaged jet (`-25`), crashing (`-50`), friendly-fire hits (`-15`), and teamkills (`-150`) — scores can go negative.
  - Added live `KILLS | DEATHS | POINTS` HUD chips, floating point pop-ups, an updated kill/points feed, `POINTS | K | A | D` columns and team totals on the `TAB` scoreboard, and full sortie stats on respawn screens.
- **Complete Native UI Redesign:**
  - Redesigned every multiplayer screen (Hub, Host Setup, Direct Connect, Steam Lobby Browser, Lobby, Mod Sync, Loading Progress, Confirmation Dialogs, Respawn/Mission Failed overlays, and in-game HUD/Scoreboard) to match Tiny Combat Arena's native fonts, colors, borders, and stepped `< >` controls.
  - Separated **Mission Settings** from **Your Aircraft & Loadout** in the lobby, added a scrollable squadron roster with clear status and team badges, and added a confirmation prompt before a host closes a live lobby.
  - Added a **Mod Cache** button in the Multiplayer Hub footer so you can check disk usage and clear unused downloaded lobby mods at any time.
- **Mid-Mission Joining & Crash Reconnect:**
  - Hosts can now toggle **Mid-Mission Join** so latecomers can load in while everyone else keeps flying, with live join progress and cancel controls.
  - Disconnected players have a 3-minute reserved slot and a **Reconnect** banner in the Multiplayer Hub to rejoin with their surviving aircraft, damage, ammo, team, and score intact — even after a crash or restart, and even if new mid-mission joins are closed.
- **Safe, Isolated Mod Sync:**
  - Lobby mod downloads now go into an isolated cache instead of touching your personal `Mods` folder, Steam Workshop subscriptions, BepInEx plugins, settings, or saves.
  - Shows a scrollable mod review and download progress bar, reuses already-cached files with zero re-downloads on future visits, and offers a one-click **Normal Mods** button on the Main Menu to switch back.
- **Branch-Aware Automatic Updater:**
  - Checks for updates that match your exact game branch and build, verifies downloads, installs cleanly after game exit, and automatically keeps a backup in case a rollback is needed.

### Changed

- **Overhauled Multiplayer Sync:** Rebuilt combat, damage, parts, countermeasures, ammunition, craters, and campaign vehicles around host authority so every pilot sees consistent hits, damage, and world state — with automatic recovery after lag spikes or packet loss.
- **Upgraded Steam & Direct IP Networking:** Moved Steam multiplayer onto Steam Datagram Relay for better connection stability, improved Direct IP route handling, and added connection-flood protection for Direct IP hosts.
- **Smoother Remote Aircraft:** Reduced stutter and rubber-banding after network hiccups, especially during long sessions and busy campaign missions.
- **Better Lobby & Replay Flow:** Replaying or starting the next campaign mission now keeps your group together in the lobby for a fresh ready check. Removed Prelude's "Island Tour" from co-op since its takeoff/landing goals could only be completed by the host.

### Fixed

- Fixed Steam Lobby Browser layout, scrolling, offline messaging, and version-mismatch join handling.
- Fixed Mod Sync's overflowing scrollbar, stretched loading/cancel buttons, and long-path errors in deeply nested game installs.
- Fixed respawn screens, ammo belt tracking, and rearming so next-life aircraft/loadout choices stay separate from your currently flying jet and ammo persists across reconnects.
- Fixed delayed deaths, timed-fuze flak visibility on clients, multi-barrel gun audio errors, campaign mission failure when the last pilot ejects with no lives left, and stale aircraft or debris left behind after returning to lobby.
- Fixed Direct IP hosting/joining when Steam is offline and improved error messages when a lobby is full.

## v0.4.2 preview - 2026-10-20

### Added

- **Support for Tiny Combat Arena 0.18.2.1T (Steam testers build).** Everyone in the lobby must use this game version and the updated preview.
- **SA-2 sites in campaign co-op** â€” radar warnings, launcher reloads, missile booster stages, and site visuals now stay in sync between players.

### Changed

- New dogfight sessions now default to the new Sand Island.
- Campaign missiles follow the same flight path and target changes on other players' screens.
- Automatic update checks are disabled for this preview.

### Fixed

- Fixed missile and bomb synchronization with the updated game.
- Fixed SAM missiles failing to track the host player or update their target correctly on other players' screens.
- SAM missiles now lose guidance when their radar is destroyed and self-destruct after losing their target, once armed.
- Fixed incorrect shooter attribution for campaign missiles.
- Fixed duplicate campaign missile explosions and missiles reappearing after being destroyed.

## v0.4.1 - 2026-07-06

### Added

- Campaign kills now count: destroying campaign AI aircraft, SAMs, and other enemy units in co-op credits the kill to the player who landed the fatal blow, on every player's scoreboard.
- The scoreboard now shows a kill feed of the most recent kills in the match.

### Changed

- Ejecting no longer counts as a death â€” if your pilot gets out, you lose the aircraft but keep the pilot, and your death count stays put. A death is only recorded when the pilot actually goes down with the plane.
- Rearming at the runway now refreshes your weapons, fuel, and ammo on other players' machines too, even when you keep the same loadout.

### Fixed

- Kills by campaign AI, SAMs, or the environment can no longer be miscredited to a player â€” the host now validates who actually caused each hit.
- Wings and other parts shot off an aircraft now reliably disappear on other players' screens, including duplicate-named parts and after respawns.
- Cleaned up leftover mission-event hooks between campaign missions that could cause errors after a mission ended.

## v0.4.0 - 2026-07-05

### Added

- **Campaign co-op multiplayer** â€” the host can pick a campaign mission in the lobby and play it with friends against the AI. Everyone shares the same battlefield: ground and sea units, mission objectives, tickets, time of day, and the pilot pool stay in sync for all players.
- Campaign briefings and dogfight death screens now use the game's own map menu â€” review the map, change your aircraft and loadout, and take off again from one screen.
- Joining a session while a match is running now shows a "game in progress" notice in the lobby, so you can wait for the host to return instead of being dropped into the middle of a match.

### Changed

- Smoother movement for other players' aircraft and campaign vehicles, with noticeably lower network bandwidth during busy fights.
- Better performance in large battles â€” fewer stutters and less frame-time cost from bullets, explosions, and the scoreboard.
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

- **Steam multiplayer** â€” host and join games over Steam with no port forwarding (NAT traversal runs through Steam's relay network), plus a built-in lobby browser that lists open TCAMP sessions by server name, map, and player count for one-click joining.
- Choice of Steam or Direct IP when hosting or joining, selectable in the multiplayer menu.
- Steam host options: lobby visibility (Public or Friends Only) and a toggle to require clients to run matching mods.

### Changed

- Aircraft and loadout pickers now reflect host-enabled availability in the lobby and respawn screen, so players can't select options the host hasn't enabled.
- Mod sync now covers Steam Workshop mods â€” the host's enabled Workshop mods are included in the compatibility check and sync, and extra Workshop mods on a client are disabled to match the host.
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
