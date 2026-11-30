# Session log repairs — 2026-10-24

The three issues identified in the latest play logs are fixed in the local
`1.0.0-T` candidate. Network revision remains **8**; no wire format changed.
All source changes remain uncommitted and unpublished on `main`.

## What changed

- Steam transports remember the account identity of their connection attempt.
  Cleanup no longer asks an uninitialized or stopped Steam API for its identity.
  Late lobby callbacks retain the correct attempt's identity and cannot leave a
  replacement transport's owned lobby. Manual Host/Join transport replacement
  now uses the menu's existing exception/status handling, and logging does not
  read an unavailable Steam ID.
- Fresh local aircraft initialize their native Viewable cache before both initial
  camera attachment and respawn attachment. Existing initialized caches, camera
  settings, input, physics, lives and flight authority remain native.
- F-15A GearBackR and MainWheelR's collateral reference the same GearMainBaseR
  object. Native wing destruction physicalizes it, then the wheel callback does
  so again. A narrow native prefix reuses only detached debris that already has
  its completed native DebrisPart marker and Rigidbody. The first native setup,
  original velocity, angular velocity, mass, drag, colliders, fire trail and
  cleanup timer are preserved. No packet or damage deduplication workaround was
  added; this repeated native call does not require duplicated network data.
- The log checker now detects the bare native duplicate-Rigidbody and zero-vector
  rotation messages. These messages can bypass Application.logMessageReceived;
  native tests inspect each process's Unity log as well as the probe counters.
- AGENTS.md records the user's instruction to fix verified bugs found during
  requested log checks/reviews without another permission question.

## Exact builds and evidence

Frozen input logs:
`C:/Users/Asser/.t3/archives/TinyCombatArenaMP/user-play-2026-10-24-0952`.
They describe two Host process incarnations and one Client; their different
Unity/BepInEx files must not be treated as a single process.

Repair evidence/reviews:
`C:/Users/Asser/.t3/archives/TinyCombatArenaMP/session-fixes-2026-10-24`.

- Frozen before DLL: `6d7b479893e39478937be701b48dca7b9e993295ee41b0ef42297f03912ca9df`.
- Corrected DLL: `cfdf2ce93c4438693de2546562bac45db96ec600612186b64cdf4d5d6156e7ae`.
- Game DLL: `5da3ccaaf1e10502eed0812a20bbe255b2c8b2566672d79193661441a80d9d8b`.

Native runs below are under `release/sync-overhaul/runs`. Each retains exact
build/process receipts, commands/responses, separate Unity logs and restoration.

| Check | Before | After | Evidence |
| --- | --- | --- | --- |
| Manual menu Host/Join with default Steam and Steam unavailable | Both actual menu handlers throw during Steam cleanup; repeated shutdown throws too | Both copies reach a verified Direct UDP lobby twice, with fresh nonzero matching session IDs and peer 2; shutdown produces no null-reference exceptions | `session-manual-before`, `session-manual-after` / `manual-connection.json` |
| F-15A initial/respawn and F-16C 50 initial camera attachment | Cached forward/up vectors are zero at native chase attachment; six rotation messages across those attachments | Cached basis matches actual aircraft transform; correct native player/view/chase/cockpit bindings; zero rotation messages | `session-native-before-02`, `session-native-after` / `camera-spawn.json` |
| F-15A right main gear destruction | One duplicate-Rigidbody error on each peer, two collider/cleanup initializations, second native return is null | Zero duplicate errors; both helper invocations resolve the same completed body and retain its original effects/timer; damage/parts converge with unchanged primary HP, life, epoch, ammo and scores | Same native runs / `gear-physicalization.json` |

The camera scenario ends in the lobby; the gear scenario then starts another
mission. Thus the combined before logs contain ten camera messages (six in the
camera scenario and four at the gear scenario's two spawns), versus zero after.

The first gear fixture attempt relied on the probe event counter and missed the
native error despite observing duplicate initialization. Its failure remains
under `session-native-before`; the corrected fixture reads actual Unity logs.
The subsequent matched before/after assertions pass; no diagnostic was silenced.

## Verification

- Combined C# suite excluding the unchanged large-cache filesystem fixture:
  **1,102 passed, zero failures/skips** (`evidence/session-fixes-core-01.trx`).
- Steam isolated matched harness: frozen source **17 failed / 9 passed**;
  corrected source **26 passed**, including actual uninitialized Steamworks
  identity access and real local UDP admission through ConnectionManager.
- Debris isolated fixture: **9/9 passed**, plus compilation against the real
  native reference metadata. Native F-15A assertions above supply game evidence.
- Camera native-IL replay: two invalid-direction calls become zero in both chase
  roll modes; five focused C# cases also pass in the combined suite.
- Log checker: **25/25 cases passed in PowerShell 5.1 and 7**.
- Independent review: `reviews/final-review.md` found no concrete residual defect
  in the reviewed production fixes. Source/hash evidence and limits are retained.
- Final Release build: zero warnings/errors, matching the native-tested hash.

Tests stayed headless, silent from startup and isolated from physical input.
Owned games were stopped, original test-copy files restored, temporary probe and
isolation assets removed, and 3,109 personal files checked against a fresh baseline.
The exact corrected DLL is installed in both launcher copies. The two removed UI
buttons remain removed. The local package is experimental and its catalog entry
is unapproved; nothing was published.

These runs verify unavailable-Steam cleanup and local Direct IP behavior. They do
not establish real two-account Steam/Internet connectivity, rendered camera
appearance, audio quality or larger-session performance. Steam's native startup
warning can still report unavailable Steam; it no longer blocks Direct IP cleanup.
