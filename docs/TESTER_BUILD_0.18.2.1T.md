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
| Mod package / network version | `0.4.2-preview` |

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

The port retains v0.4.1 behavior and protocol features. The required compile-time
API change is `Munition.OnDestroyed` becoming `Action<Munition>`; all four local
and remote missile/bomb subscriptions and the API verification fixture were
updated. Vehicle turret snapshots use `TargetingOverride` when the new SAM
group controller supplies the target. Map defaults now use the new island. Existing authored campaign maps
are preserved. Stable-release update checks are disabled for this preview.

This does not introduce new multiplayer mission modes or separately port other
installed mods. The package contains only TCAMP.dll and installation notes.

## Validation

- Release build, including the native API verification source: passed.
- NUnit suite: 490 passed, zero failed/skipped. Includes rejection of stable,
  workshop, older, and same-version/different-module game builds.
- Local direct-UDP host/client: exact tester build accepted, Harmony patches
  installed, both players spawned, remote aircraft synchronized on ActionIsland2.
- Campaign T04 (Anti-Armor): both players started sorties on the new island;
  host campaign vehicles appeared as client puppets.
- Temporary test plugin launched AIM9L and Mk82 on both peers, verified the new
  destruction callback argument, and confirmed remote missile/bomb spawning.
  The test plugin is not part of the release or final installed plugins.
- Original third-party content was disabled for these checks and restored
  afterward. Two existing numeric client mod folders have no Mod.json and emit
  native game loader errors even when disabled; their contents were preserved.
- Repository publication hygiene and whitespace checks: passed.

These were local smoke tests. Steam P2P across separate accounts, Internet play,
complete campaign progression, and a full SA-2 engagement were not tested.
