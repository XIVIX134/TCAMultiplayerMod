# Changelog

All notable changes to TCAMP are tracked here.

## Unreleased

- Add new changes here before running `.\scripts\Release-Version.ps1`.

## v1.0.0-T - 2026-11-30

### Highlights

- **Points System (alongside K/D):** Added a host-authoritative scoring system synced through canonical world snapshots and live HUD overlays:
  - Air-to-air kills (+100), forced combat ejections (+60 attacker + kill credit; +25 pilot survival with 0 deaths), healthy-jet bailout penalty (-25), and combat assists (+35).
  - Tiered AI & campaign kills (fighters +60, bombers/helicopters +45, ships/SAMs +40, ground units +25) plus campaign primary (+150), secondary (+75), and mission victory (+200) bonuses.
  - Airmanship rewards for safe landings (+25) and damaged returns (+40) with anti-farm guards, plus friendly-fire (-150 kill, rate-limited -15 hit) and self-crash (-50) penalties (scores can go negative).
  - Live top-center `KILLS | DEATHS | POINTS` HUD chips, floating point toasts, kill/points feed, `TAB` scoreboard with `POINTS | K | A | D` and team totals, and respawn/sortie performance summaries.
- **Complete Native UI Redesign:** Rebuilt all multiplayer menus, lobby, Mod Sync, loading progress, confirmation dialogs, respawn/mission-failed overlays, and in-game HUD/scoreboard around Tiny Combat Arena's native fonts (`Hyperspace` and `ChakraPetch`), emerald phosphor palette (`#00FF64`), stepped `< >` controls with segment bars, scrollable squadron rosters, and anchored bottom footers. Fixed Steam Lobby Browser layout/scroll/offline states, Mod Sync scrollbar overflow and stretched cancel buttons, exposed **MOD CACHE** management cleanly in the Multiplayer Hub footer, added host leave-lobby confirmation, and improved `Escape`/Enter keyboard handling.
- **Unified World Synchronization & Stability:** Replaced fragmented legacy combat sync with host-authoritative world state, object lifetimes, replica recovery, Direct IP cookie flood protection (network revision `/12`), isolated zero-transfer Mod Sync caching, mid-mission joining, 3-minute crash reconnects, and a branch-aware atomic updater.

### Detailed Engineering Notes

- Remove the pre-world combat systems and paths the unified world sync replaced: the old gun, damage and part-loss sync, host packet relay and event-ID dedup, legacy explosion/crater/building and collision broadcasts, the old aircraft-state/aircraft-changed/end-sortie/rearm packets, the client-side campaign entity and runtime-snapshot packet paths, packet-silence replica expiry, client score mutation from kill notifications, and the old kill/death confirmation receivers. Their packet codecs and the tests that only exercised them are removed; legacy Mod Sync reference code is kept. Behavior under world authority is unchanged.
- Remove about 2,900 lines of unused code: the never-constructed missile/bomb sync systems and remote munition spawner, an unused transport factory, the compile-only API verification file, and unused helpers, properties and write-only reflection caches. Behavior is unchanged.
- Protect Direct IP hosts from connection flooding: a new player must answer an address-bound host cookie before a lobby slot is reserved, one address can hold at most two unfinished joins, handshake replies are rate-limited, and a forged old-style CONNECT can no longer downgrade or keep alive a connected player. Hosts refuse pre-token clients with an update message. Network revision `/12`; every peer must update.
- Smooth remote aircraft after network stalls (limit how much a stall winds up the render-clock correction), give player aircraft poses their own per-frame update budget ahead of campaign vehicles, and use double-precision time for remote presentation so long sessions keep exact physics steps.
- Remove Prelude's "Island Tour" from co-op: its takeoff/landing goals could only be completed by the host.
- Review round 4 (no network revision change). Keep a late campaign joiner's life while they wait on the briefing; reject malformed admission and recovery data instead of throwing; keep the host's view of a firing player moving after a short packet gap; stop the host's copy of another player from adding contact damage the owner never took; let distance-loaded map content wait instead of disconnecting a player; show timed-fuze flak bursts on clients.
- End a campaign mission when the last flyer ejects after the pilot pool is empty; apply a mission's player ticket cost to every player; never publish the host's own aircraft as a campaign AI unit during repair; stop radar adopting an AI aircraft while the player has none.
- Recognize mods loaded before a catalog-approved late start; keep update failure records readable under Windows PowerShell; always validate small Mod Sync offers. Make reliable de-duplication constant-time, recover the host clock estimate after a stalled first exchange, and keep world delivery running if one coverage publisher fails. Fix respawn-screen shortcut and stuck loadout-selector cases. See `docs/code-review-r4-2026-10-28.md`.

- Fix respawn grants arriving after newer rosters, and retire unused respawn lives when a player disconnects before their first pose.
- Protect reconnect admission from delayed host data, ACKs and rejection messages; advance the network revision to `/9` so all peers use the scoped transport messages.
- Preserve runtime game identity through manual Direct IP/Steam connection paths, including catalog-approved additional game builds.
- Keep campaign kill credit after source-aircraft destruction or replica repair; preserve normal rearm defaults and separately queued choices.
- Restore client aircraft/loadout changes after a normal return to the lobby while retaining reserved-aircraft protection during active missions.
- Fix Direct IP Host/Join and shutdown when Steam is unavailable; preserve Steam lobby ownership across cancelled/replaced connection attempts.
- Initialize fresh aircraft camera direction before attaching the native camera, and prevent the same landing-gear debris from receiving duplicate physics/cleanup setup.
- Remove the unused "Select Next Mission" button from the multiplayer menu and expose Mod Cache inspection/cleanup cleanly from the Multiplayer Hub footer.
- Fix multi-barrel gun sound failures interrupting damage updates, respawn and session cleanup. Use the canonical shooter, gun and barrel for remote weapon effects.
- Recover local death and respawn when terminal state is delayed, arrives during aircraft restoration, or is overtaken by removal. Reject delayed death events for older aircraft lives.
- Preserve the selected ammo belt, mixed-belt progression and ammunition through replica repair and reconnects. Keep next-flight aircraft/loadout choices separate from the aircraft currently flying.
- Reset returning-player motion/radar ordering through the existing canonical aircraft stream; preserve owner simulation time and improve interpolation clock recovery.
- Preserve pylon-point velocity on client weapon releases and prioritize native projectile creation over settled map records.
- Bound fragmented-message and raw UDP receive storage. Give explicit reconnects a fresh transport identity; reject delayed old connection/departure packets and detect one-way timeout loss.
- Repair stale airfield choices, large-cache accounting, staged-release source provenance, and per-copy native log diagnosis. Preserve personal game-mod content and verify test-copy restoration.
- Advance the current candidate to network revision `/8`; every peer must update. Repair evidence and validation limits are recorded in `docs/overhaul-repair-validation.md`.

- Honor the live-test launcher's Direct IP/Steam choice without rewriting saved preferences, preserve Mod Sync's recovery transport, and restore the native menu if automatic connection fails.
- Let a returning player with valid private session proof replace their old connection immediately, including at full capacity. Retire old routing before admitting the replacement; preserve the existing aircraft and death rules. See `docs/reconnect-recovery-validation.md` for measured crash-recovery times.
- Keep pending recovery handshakes bounded and separate from gameplay, clean up their reliable sends on expiry, and let existing Steam lobby members reconnect when the lobby is full.
- Report a full Direct IP lobby through the existing connection-rejection message, including guidance for a recently restarted player, instead of falling through to a misleading unreachable-host timeout.
- Expand local stress coverage for concurrent admission, wire faults, repeated missions, multiple active interfaces and abrupt process recovery. See `docs/testing-pass-2026-10-24.md`.

- Add host-controlled **Allow joining during a mission** (enabled by default). Late arrivals load and catch up independently while the other pilots keep flying.
- Verify native battlefield application before allowing entry, including existing damage, destroyed campaign units, objectives, tickets and the shared pilot pool.
- Restore personal and team scores through the shared world snapshots. Delayed kill notifications update the feed without counting restored kills or deaths again.
- Reserve disconnected players for three minutes. Reconnect with the same identity, team, score and surviving aircraft life; preserve damage/ammunition and continue enforcing death and respawn rules. Returning players may reconnect when new mid-mission joins are disabled.
- Keep private recovery information across game restarts, including Mod Sync activation. Add a **Reconnect to last session** control; bind returning-player proof to the host session rather than a name or network interface.
- Show loading/catch-up progress, waiting players and cancellation controls. Scope entry to a single operation and retire abandoned spawn grants so delayed messages cannot create duplicate lives.
- Keep the group together for replays and the next campaign mission. Return to a shared lobby for fresh ready checks instead of bypassing readiness on a retry.
- Fix Mod Sync atomic writes exceeding the native Windows path limit in deeply nested installations.
- The session-flow milestone introduced network revision `/7`. See `docs/session-flow-validation.md` for its behavior and measured checks.

- Replace destructive Mod Sync folder matching with isolated lobby profiles. Preserve personal mods, Workshop files, plugins and normal load order.
- Persist verified game-mod files and partial transfers across sessions. Reuse identical content across servers, download only missing/changed files, and resume verified ranges after interruption.
- Add a detailed, scrollable requirements review, download-size checks, cache management, safe restart/rejoin and return-to-normal controls. Ready requires the actual loaded content and order to match.
- Scope transfers to the current session, manifest and operation; use bounded worker I/O and protect active/recovery cache data. The Mod Sync milestone introduced network revision `/6`.
- Adopt `Major.Minor.Hotfix-S/T`; the current development build is `1.0.0-T`. Generate loader, display and assembly versions from `src/Release.props`.
- Match automatic updates to the actual game branch, game assembly fingerprint and Steam build before comparing versions. Use an approved compatibility catalog instead of GitHub's global latest release; explain repairs and compatibility switches instead of silently downgrading.
- Keep update checks available when the multiplayer build is unsupported or fails initialization. Verify package and DLL checksums, stage updates, recheck the game after exit and atomically replace the plugin with a backup.
- Recover compatible backups after failed initialization, remember failed packages, and preserve staged updates for a later restart. Protect old Stable clients during publishing and require a manual bridge install for old Preview clients.
- Move Steam connections to SteamNetworkingSockets/Steam Datagram Relay using the game's existing library. Join and validate Steam lobby membership before publishing game state.
- Preserve player identity during bounded Steam recovery; retry failed joins, handle delayed membership, reject stale connection callbacks and clean up cancelled lobby operations.
- Let automatic direct UDP follow Windows route changes. Remove guessed VPN/address-family routing and honor valid explicit client binds across routed subnets.
- Publish connection failures in the menu and allow Steam its configured setup/recovery window. The connection milestone introduced revision `/5`.
- Use shared session/match/object identities and host-issued aircraft lives, with inventory-based recovery of missing state.
- Make the host simulate weapon impacts, damage, countermeasures and ammunition; reconcile client presentation to accepted shots and releases.
- Restore damaged aircraft and campaign vehicles with their authoritative health, parts and stores; synchronize map destruction and crater slots.
- Scope respawn, radar, campaign, and loadout changes to the current match/life; serialize abandoned scene-load cleanup before a new start.
- Preserve campaign mission parameters during initialization so objectives and mission defaults remain available.
- Add isolated native-game regression tools and a measured before/after report in `docs/sync-overhaul-validation.md`.
- Recover from transient UDP receive errors; report fatal receiver failures on the main thread and allow reconnecting.
- Keep the join timeout until the lobby welcome is validated; clear cached packet callbacks on disconnect.
- Prevent late aircraft state packets from recreating remote aircraft in the host lobby after flight teardown (reproduced and checked in the actual game).
- Tag start/loading/spawn/return controls with a match ID so reordered controls cannot start the wrong match.
- Respect Steam's unreliable frame limit and fragment reliable messages accordingly.
- Accept mod-sync data only for an approved, pinned transfer; expire or cancel abandoned transfers. Installed content now requires a game restart before reconnecting.
- Retain campaign entity identity and packet ordering across temporary update gaps. Reserve terminal IDs for confirmed destruction/despawn until match reset.
- Require the selected remote aircraft type instead of substituting another model. Throttle failed spawn retries and require matching vehicle types when binding campaign replicas.
- Refresh gun collider caches on damageable lifecycle changes, with a sparse fallback for hierarchy changes; skip idle-gun safety scans and unchanged ignore lists.
- Reduce cosmetic turret aiming work for idle/distant campaign vehicles while keeping firing, radar, launcher state and vehicle pose updates at full rate.

The automated test suite passes **1,312+ tests** with zero failures or skips, alongside headless multi-peer native game verification for combat, points, UI, Mod Sync, mid-mission join, and reconnect recovery. Sync evidence is in `docs/sync-overhaul-validation.md`; connection evidence is in `docs/connection-stability-validation.md` and `docs/reconnect-recovery-validation.md`; updater results are in `docs/versioning-and-updater.md`; Mod Sync results are in `docs/mod-sync-validation.md`. Live Internet/Steam playtesting remains recommended before promoting to Stable.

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
