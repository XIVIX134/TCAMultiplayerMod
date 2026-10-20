# v0.4.2 preview: tester build compatibility

This port starts at TCAMP tag `v0.4.1` (commit `3b2403d`). It targets the
installed Steam `testers` build, not the public/stable game branch.

| Identifier | Value |
| --- | --- |
| Game version | `0.18.2.1T` |
| Steam app / build | `1347550` / `25143682` |
| Assembly-CSharp module ID | `483b3962-4275-468c-8379-68682a482c9a` |
| Assembly-CSharp SHA256 | `5da3ccaaf1e10502eed0812a20bbe255b2c8b2566672d79193661441a80d9d8b` |
| Mod display name | `v0.4.2 preview` |
| Mod package version | `0.4.2-preview` |
| Multiplayer wire revision | `0.4.2-preview/2` |

The version was read from the game's `globalgamemanagers` asset, the Steam
build/branch from `appmanifest_1347550.acf`, and the API identity from the
installed managed assembly. Runtime checks verify the version and module ID
before applying Harmony patches. A rebuild with the same version text but a
different module ID is intentionally rejected.

## Game changelog reviewed

The supplied `changelog.txt` lists 0.18.2.1 (September 5, 2026) and 0.18.1.1
(August 24, 2026) as the latest updates. The older test game is 0.17.2.3.

- Sand Island was replaced with the new island, with more strike missions and
  fixes to strategic target names and targetability. The changelog says the old
  island is hidden; this tester build's MapList still marks it selectable, so
  the mod preserves the game data while defaulting new dogfights to ActionIsland2.
- SA-2 sites now coordinate radar and launcher vehicles, limit supported
  missiles, redirect guidance and self-destruct missiles after losing targets.
- Strike missions gained configurable air, ground and air-defense slots, and
  ground formations use hand-placed spawn points.
- Vehicle turret JSON moved `Turret.Munition` to `Turret.Launcher.Missile`.
  Existing third-party content may need its own updates.
- The game lists chaff having no effect, AI aircraft not reacting to SA-2, and
  some ground targeting/SA-2 path visuals as known issues.

## Port scope

The port retains v0.4.1's dogfight and campaign co-op modes. The required compile-time
API change is `Munition.OnDestroyed` becoming `Action<Munition>`; all four local
and remote missile/bomb subscriptions and the API verification fixture were
updated. Map defaults now use the new island. Existing authored campaign maps
are preserved. Stable-release update checks are disabled for this preview.

Campaign missiles carry the actual weapon owner independently of the forwarding
peer. Clients replay host trajectory samples through the existing interpolation
buffer, while preserving native missile registration, motor effects, booster
separation, and threat-warning data. They do not independently acquire targets,
collide, or inflict campaign missile damage. Host damage packets remain the
authority. Target loss and retargeting update both the native target and seeker.
Reliable terminal snapshots carry the final pose; completed missile IDs prevent
late launches from recreating removed missiles. Explosion effects are emitted
once through the terminal path.

Vehicle snapshots now include loaded launcher counts and radar activity/lock
targets even when idle. Clients mirror reloads and RWR locks without running the
vehicle AI. Externally controlled launchers read the shared `TargetingOverride`.
Air-defense leaders also replicate their formation name to instantiate the
game's own ground decoration.

The exact tester build has a target-loss bug in `Turret2.Update`: its idle branch
returns when `Launcher == null`, skipping the radar controller's shared active
missile list. A campaign-host-only postfix performs that cleanup after native
arming. Single-player and client turret behavior are unchanged by this fix.

The new `StrikeData` slot counts, `StrikeOptions.EnemyAirDefenseFormations`, and
hand-placed `StrategicTarget2.InstantAction*` spawn slots are consumed by native
`FlightGame.RunStrike`. They are specific to Instant Action. As requested, this
preview keeps the existing multiplayer modes rather than introducing strike
co-op. Campaign missions on the new map continue using their authored objectives
and native host spawning; newly spawned SA-2 groups participate in campaign sync.

This does not introduce new multiplayer mission modes or separately port other
installed mods. The package contains only TCAMP.dll and installation notes.

## Validation

- Release build, including the native API verification source: passed.
- NUnit suite: 496 passed, zero failed/skipped. Includes tester-build rejection,
  new packet fields, idle radar/launcher state, and a relay test rejecting client
  impersonation of a campaign launcher while preserving player missile traffic.
- Local direct-UDP host/client: exact tester build accepted, Harmony patches
  installed, both players spawned, remote aircraft synchronized on ActionIsland2.
- Campaign T04 (Anti-Armor): both players started sorties on the new island;
  host campaign vehicles appeared as client puppets.
- Temporary test plugin launched AIM9L and Mk82 on both peers, verified the new
  destruction callback argument, and confirmed remote missile/bomb spawning.
  The test plugin is not part of the release or final installed plugins.
- A native seven-unit SA-2 formation in campaign T04 exercised acquisition,
  the two-missile cap, target loss before and after arming, retargeting to each
  player, radar locks/RWR, launcher reloads, booster separation/second-stage burn,
  and guidance loss after radar destruction. Local harness and logs are retained
  under `release/smoke-harness` and `release/sam-smoke` in the preview checkout.
- Native V-750 impacts produced host damage packets delivered to the client
  with the SA-2 launcher's campaign entity ID. Test aircraft were made invincible
  to keep the scenario running; this checks damage delivery/attribution, not a
  final pilot kill. Terminal packets carried final positions and destruction
  reasons. The SA-2 ground decoration appeared on the client.
- Original third-party content was disabled for these checks and restored
  afterward. Two existing numeric client mod folders have no Mod.json and emit
  native game loader errors even when disabled; their contents were preserved.
- Repository publication hygiene and whitespace checks: passed.

These were local smoke tests. Steam P2P across separate accounts, Internet play,
complete campaign progression, and third-party content compatibility were not
tested. Both peers must install this update because its wire revision differs
from the initial preview.
