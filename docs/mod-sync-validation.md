# Mod Sync implementation and validation — 2026-10-22

Mod Sync is implemented in the local **1.0.0-T** development candidate. The wire
revision is now **6**; every peer must use the new build. No release was published
and the normal game installation was not replaced. The previous local candidate
and its evidence remain intact.

Scope is **game mods only**. The production mirror/delete installer has been
removed. Its source and baseline tests remain under `tests/Legacy` as reference
material and are not compiled into TCAMP.dll.

## Player behavior

- Joining compares the actual active game content and order. Already compatible
  loaded content is accepted without a download or restart.
- A mismatch shows a scrollable mod list, source/version information where
  available, personal extras that will be inactive, and the missing download size.
  The player approves preparation of a separate lobby setup.
- Personal mod files, normal load order, Workshop files/subscriptions, BepInEx
  plugins and user settings are not rewritten by the sync installer.
- Verified files are cached under `BepInEx/cache/TCAMP/ModSync`, shared across
  lobby profiles by content hash. Cache entries survive disconnects and restarts.
  Different mod versions coexist. Only missing/damaged/different files are requested.
- Transfers use existing reliable transport, bounded range requests, per-range
  hashes and disk-backed progress. Cancelling keeps verified data for a later retry.
- Preparation writes only managed files. Completed downloads do not mark a peer
  Ready. Restart and rejoin loads the selected profile and checks the native loaded
  list, order, paths, errors and file hashes before accepting the peer.
- Returning to normal mods restarts without a profile activation token. Downloads
  remain cached. An ordinary future launch selects the normal setup.
- Cache management displays size and limit and clears only unused managed data.
  Live-process leases protect active profiles and in-progress transfers. A pending
  restart also protects its profile. Personal directories are outside cleanup.

The old `Host.CheckMods` bypass is deprecated. Required game-content verification
is always enforced. Extra mods of unknown compatibility are kept installed but
excluded from the isolated lobby setup. No automatic cosmetic-safety classifier
was added.

## Implementation

`ModProfileManifest` captures an ordered content snapshot, stable identities,
file/chunk hashes, game identity and optional explicit `TCAMP.Dependencies`.
Native TCA does not provide a dependency schema, so absent dependency metadata
is not guessed. Mod.json identity and declared assets are validated before
activation. Executable files are never included in a transfer.

`ModContentStore` imports and verifies files using 64 KiB buffers, stores verified
partial ranges, prepares complete profile directories, checks space/quotas, and
validates cache integrity again before use. The default storage limit is 8 GiB,
configured through `ModSync.CacheLimitMiB`; a larger file no longer has the old
64 MiB file / 128 MiB package restriction. Current explicit bounds are 2 GiB per
file, 8 GiB per declared setup, and 4 MiB of manifest metadata. Storage must cover
both cached content and the materialized profile, so the cache limit may be the
tighter bound.

`ModManifestCollector` now uses manifest-first negotiation and a four-range
request window per client. It runs hashing, file reads/writes and large manifest
parsing on workers. Transfers are tied to the existing session, actual runtime
wire/game identity, host offer, approved manifest and client operation. Wrong,
cancelled, duplicated or stale work cannot activate a setup. The host verifies
its own loaded inventory as well; lobby start checks include the host.

`ModProfileRuntime`, `ModActivationJournal` and the narrow `ModProfilePatch`
adapters select profile-specific local discovery and load-order files, exclude
unselected Workshop discovery, and reuse the game's own mod loader. The adapter
checks the expected native IL shape and refuses an incomplete patch. One-use
activation tickets require the old process to exit and the game identity to
match. The native loader's completion/errors are checked, and file watchers
invalidate content changed after loading. Update installation and mod-profile
activation are kept out of each other's restart paths.

Mod Sync does not hot-reload game data. The shared multiplayer synchronization,
host combat authority and owner-driven flight remain the gameplay architecture.
Mod JSON parsing/serialization is isolated from other plugins' global JSON
settings; incoming type metadata cannot activate arbitrary CLR types.

## Measured automated results

**696 tests passed, zero failures/skips.** Release build: zero warnings/errors.
Evidence: `release/mod-sync-validation/mod-sync-release.trx`.

The new production tests cover:

- Persistent cache reuse across new store/session instances and different servers;
  no content resend on a valid cache hit; a one-file update transfers that file.
- Loss, duplication and reordering through the existing reliable transport;
  cancelling one of two simultaneous joiners leaves the other transfer working.
- Retained verified ranges after cancellation/reconnection; corrupt ranges are
  discarded and repaired. Unsolicited/stale chunks do not become cached payloads.
- Changed host data revokes compatibility. Prepared but unloaded content cannot
  mark a joining player verified.
- A **130 MiB file** is processed using bounded chunks, exceeding the former package
  limit. This is an I/O test, not a measured WAN transfer-rate claim.
- Full-disk preflight, locked files, cancelled preparation, wrong identities,
  missing dependencies, path attacks, undeclared profile files and out-of-root assets.
- Same-size/same-timestamp content changes, different cached versions, and cleanup
  protection for active downloads and recovery references.
- One-use activation, stale tokens, changed game identity, an original process
  still running, and a failed atomic activation-record write.

Baseline legacy tests are included in the full count; they are historical
reference checks, not evidence that the old installer remains a production path.

## Measured native results

Tools used: `tools/TCAMP.RuntimeProbe`, the pre-start input/audio isolation patcher,
and hidden batch/no-graphics game processes. Native checks assert `Null` graphics,
FMOD `NOSOUND`, and the isolation receipts across the restart flow.

The initial isolation proof loaded exactly two selected test mods while leaving
all **1,034 host personal mod/load-order files** unchanged. Evidence:
`release/sync-overhaul/runs/mod-profile-isolated-01` and
`release/mod-sync-validation/personal-before.json`.

The complete final two-process run is
`release/sync-overhaul/runs/mod-sync-release/mod-sync-scenario.json`:

| Step | Measured result |
| --- | --- |
| First preparation | **1,048,778 mod-content bytes** received. |
| Repeat preparation using the persistent cache | **0 additional mod-content bytes**. |
| Restart, load profile and rejoin the existing host | **0 mod-content bytes** received by the new client process; peer became verified. |
| Native loaded lobby setup | Exactly the two approved mods, in the expected order and managed paths. |
| Return to normal | Profile inactive; the original nine successfully loaded normal mods returned. A pre-existing invalid folder remains preserved. |
| Personal files after the full flow | Both test copies' original files/load order match their pre-run hashes; no personal mods were replaced or deleted. |

This run uses valid synthetic game-mod definitions and data files to isolate
the transfer/activation behavior. It does not establish compatibility of every
third-party mod combination.

### Failure found and fixed during native testing

The normal game loader automatically rewrote the client test copy's load-order
file when returning to normal, adding an entry for a pre-existing incomplete
mod directory. The new adapter suppresses that automatic startup save specifically
for a normal-profile restoration; explicit user changes after loading still save.
The exact original test-copy file was recovered from an existing backup and
verified against its pre-run SHA256 before rerunning the scenario. Subsequent
restoration left the original file byte-identical. Inactive failed normal mods
are not advertised as required lobby content; a failed required lobby mod still
blocks verification.

## Packaging and remaining limits

Package: `release/mod-sync-validation/package/TCAMP-v1.0.0-T-plugin.zip`.
DLL SHA256: `7fab4688ee0a66d20eff6814c7a2aa1c50b57829f53157eea45e07b119db7612`.
ZIP SHA256: `d63630c5ce46f6fa72e463e41b56a32bf98e55236a02eed58c05004033039e07`.
The generated update-catalog entry is unapproved and unpublished.

Real account-to-account Steam delivery, Internet-scale performance, multi-gigabyte
downloads and destructive power-cut testing remain unverified. Automated fault
tests and native local checks are reported above separately. Existing unsupported
game builds remain unsupported. Mod Sync cannot guarantee correctness of arbitrary
game mods or unrelated BepInEx plugins.

Owned test plugins/configurations were restored by the test launcher. Restarted
test-process IDs were tracked before cleanup. Final verification confirms all
**2,068 personal mod/load-order files** and shared Settings/Profiles/Persistence
match the pre-test snapshots. Test-created caches and default settings were
archived at `Z:/TinyCombatArenaMP/release/mod-sync-evidence-2026-10-22`, leaving
their original locations restored. Evidence: `release/mod-sync-validation/final-verification.json`.
The ordinary game installation was not updated by these checks.


## Session integration follow-up — 2026-10-23

The report above records the revision-6 milestone. The current session-overhaul
candidate uses revision **7**; see [session validation](session-flow-validation.md).
Its real restart/rejoin check is
`release/sync-overhaul/runs/session-mod-restart/mod-sync-scenario.json`: the client
retained logical player **2** across profile activation, downloaded **1,048,778**
content bytes initially, then transferred **0 additional bytes** for repeated
preparation and **0 bytes** on restart/rejoin. Nine normal loaded mods returned.

A three-peer native run also reproduced a Windows/Mono path-limit failure:
a 226-character load-order path became a 263-character temporary path. The shared
atomic writer now uses a 245-character sibling temporary path for that installation.
`ModStorageLongPathTests` covers create/replace at the observed depth, and
`session-release-three-02` verified actual native profile activation at that path.
No personal Mods, Workshop or plugin synchronization policy changed. The complete
session follow-up verified 3,102 personal mod/load-order files unchanged across
three isolated copies; shared Settings/Profiles/Persistence also matched.
