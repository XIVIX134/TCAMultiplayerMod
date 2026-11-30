# Mod Sync overhaul plan

Status: implemented in the local 1.0.0-T candidate on 2026-10-22. See
[implementation and measured validation](mod-sync-validation.md) for completed
behavior, evidence and remaining live-network checks. This document retains the
original design and acceptance matrix. Scope confirmed by the user: **game mods
only**. BepInEx plugins, including mouse-flight, are outside discovery, transfer,
activation and cleanup.

The product rule is: **joining a lobby must not rewrite the player's normal mod
setup.** TCAMP prepares a separate, verified lobby setup and uses it only for that
session. Reliability is demonstrated through fault tests and native loading checks;
the plan does not promise that arbitrary third-party mods can never fail.

## What the current implementation actually does

These are the original planning-stage source findings. The old implementation
and its reference tests now live under `tests/Legacy`; they are not production
wiring. Current tests and native results are recorded in the validation report.

| Finding | Evidence in this checkout | Consequence for the plan |
| --- | --- | --- |
| Host sync emits deletions for client-only files, writes into the ordinary Mods folder, and disables extra Workshop entries. | `ModFileManifest.cs:473`, `:583`, `:594`, `:606`, `:951`; `MultiplayerMenu.cs:30`; `ModFileManifestTests.cs:440`. | Remove mirroring of user-owned storage. Backups alone do not meet preservation requirements. |
| Compatibility ignores extra files and the shared load-order file's differences. Disabled local mods are still scanned from the Mods tree. | `ModFileManifest.cs:105`, `:384`, `:1697`. | Compare the effective active gameplay set, required order and conflicts, rather than the entire library or an unrestricted subset. |
| The approved manifest hash is checked, but payload writes/deletions are applied before the resulting directory is compared. Extra files do not fail that comparison. | `ModFileManifest.cs:524`, `:538`, `:559`, `:583`, `:609`. | Validate every operation against the exact reviewed plan and content hashes before any activation. A matching manifest hash is not permission for additional writes. |
| Apply uses ordinary file writes and in-process rollback. A write is recorded only after it returns. | `ModFileManifest.cs:575`, `:587`, `:615`, `:787`. | Test partial-write failure and process termination; use durable staging and a commit record rather than an in-memory undo list. |
| Packages and chunks are held in memory; stalled transfers are discarded. There is no persistent resume record. Current limits are 64 MiB per file and 128 MiB per package. | `ModFileManifest.cs:26`, `:436`; `ModManifestCollector.cs:450`, `:480`, `:602`, `:636`, `:688`. | Stream verified files to disk, preserve reusable completed chunks and enforce explicit storage/memory budgets. |
| Collection can wait up to 30 seconds for prewarming; package creation/application run from packet handlers. | `ModFileManifest.cs:1244`; `ModManifestCollector.cs:423`, `:450`, `:606`. | Keep filesystem work off the game thread. Report actual stage/progress while work runs. |

Keep the protections already present: approval pinned to a host manifest, transfer
identity checks, rejection of unsolicited/cancelled chunks, bounded input, path
checks, executable blocking, reliable-transfer flow control, verdict retries and
restart requirements. The new work extends the existing Compatibility subsystem,
ConnectionManager and lobby admission checks. It does not replace the unified
world/authority system or add another combat synchronization path.

## Native loader constraint, checked against the current game

The local `libs/Assembly-CSharp.dll` hash is
`5DA3CCAAF1E10502EED0812A20BBE255B2C8B2566672D79193661441A80D9D8B`.
Read-only inspection of that exact assembly confirms:

- `Falcon.Constants.Directories` defines fixed Mods and ModLoadOrder.json paths.
- `GameData.LoadAllGameData` discovers local directories and subscribed Workshop
  items, resolves duplicates by mod name, enables previously unlisted mods, and
  saves the load order when it discovers new entries.
- It loads and merges enabled mods in sequence. It can reject a mod for data or
  asset-path errors. Equal downloaded files alone do not prove an equal loaded game.

Inspection evidence is local-only in `release/mod-sync-plan/reference/`; the
decompiled game source must not be included in release artifacts.

**First implementation gate:** prove that narrow, version-checked adapters can
redirect mod discovery, Workshop selection and load-order reads/writes to a
lobby profile before the native loader runs. Reuse the game's actual loader and
merging logic. Do not fork it or mutate readonly globals as an assumed solution.
Validate startup timing and any async loader hooks against the actual game.
Redirecting just the local Mods root is insufficient: Workshop discovery and
automatic load-order saving also need isolation.

If this cannot be demonstrated, redesign activation before enabling automatic
installation. Do not silently fall back to overwriting the normal Mods folder.
The current updater supports a single TCAMP DLL; needing a separate preloader
would also require an explicit packaging/updater migration, not an unnoticed
extra DLL that the updater cannot install.

## Player experience

1. Join a lobby. TCAMP compares the host's fixed, active setup with the player's
   loaded setup and locally available content. Already compatible means join
   directly, without a download or restart.
2. Show a mod-level review: names, source, versions, download size, which lobby
   versions will be used, and which personal mods will be inactive for this
   lobby. Explain any dependency, duplicate-name, load-order or asset conflict.
   Offer **Prepare lobby mods** and **Cancel**. Show that normal mods are preserved.
3. Download only missing verified content into TCAMP-managed storage. Show
   Checking / Downloading / Verifying / Ready to restart, with bytes and a useful
   failure reason. Cancellation leaves the normal setup untouched.
4. When the loaded content must change, offer **Restart and rejoin**. Save only
   the join destination and scoped resume intent needed for that operation.
   After restarting, verify the actual loaded mods before allowing Ready.
5. After leaving, show **Return to my normal mods**. If unloading safely requires
   a restart, say so and perform restoration on that restart. Do not claim that
   a pointer change has already unloaded assets. A normal subsequent launch uses
   the normal profile unless the user deliberately resumes a lobby profile.

A temporary network interruption keeps the active lobby setup available for
reconnection. It must not trigger profile changes or restart the game. If the
lobby closes or changes its required setup, explain the change and re-plan; do
not silently join a different host or activate changed requirements.

## Persistent caching and rejoining

Explicit user requirement: **rejoining a server must not resend unchanged mods
that are already verified in the local cache.** This applies after disconnecting,
leaving the lobby, restarting the game and returning on a later day.

- Exchange the small current requirement manifest first. Compare its content
  hashes with the local verified cache before the host builds or sends payloads.
  When every required file is present and valid, mod-content transfer is zero;
  ordinary connection, manifest and compatibility messages still occur.
- Cache package versions and their files by content hash, not just server name,
  mod name, version label or timestamp. Reuse identical verified content across
  servers. A server address/name change alone does not trigger a download.
- Request only missing, changed or damaged files. If one file changes in a mod,
  reuse its unchanged files instead of resending the whole mod or lobby package.
  A changed asset bundle may require that whole file; general binary-delta
  compression is not required for this implementation.
- Keep older cached versions alongside newer ones when referenced by another
  profile. Switching between servers using different versions must not repeatedly
  overwrite and redownload each other's copies.
- Persist verified partial-transfer ranges separately. Resume an interrupted
  download from reusable verified ranges, with a new scoped transfer agreement;
  never treat an incomplete or corrupt file as a valid complete cache entry.
- A cache hit saves transfer, not compatibility checks. Validate cache integrity,
  the current requirements and the actual loaded profile before Ready. A load-order
  change can require profile activation/restart without any mod-file download.
  A game update requires compatibility revalidation, not automatic cache deletion.
- Do not clear the cache on disconnect, normal-profile restoration or restart,
  and do not expire it merely because time passed. Provide a visible cache size,
  storage limit and clear-unused action. If the configured limit requires eviction,
  remove only unused TCAMP-owned entries, preserving active/recovery references;
  explain when an evicted or manually cleared file must be downloaded again.

## Ownership and compatibility rules

- Personal mod files, personal load order, Workshop subscriptions/downloads,
  settings and saves remain owned by the player. TCAMP never deletes or replaces
  them as part of sync. A different host version is stored alongside the original.
- TCAMP manages only its own cached content, profiles, staging and recovery records.
  Cleanup can remove only unreferenced TCAMP-owned data. Never edit an old backup
  automatically or use it as permission to overwrite a newer user edit.
- Host and clients use the same frozen effective lobby definition. Only active
  required game content is shared, including necessary dependencies. Disabled or
  unrelated library content is not a requirement merely because it exists on disk.
- Identify packages by source identity (including Workshop ID when present),
  native mod identity and content hash. Names/folder names are not unique IDs.
  Resolve native name collisions explicitly; the loader cannot safely load both
  conflicting packages just because TCAMP assigned them different IDs.
- Gameplay-affecting content and its effective order must agree. Verified harmless
  personal presentation mods may stay active when compatible. Unknown extra mods
  remain installed and can be left inactive in the lobby profile after review;
  never assume all extras are harmless because the host owns combat outcomes.
- Do not infer cosmetic safety from an extension, display name or an unchecked
  host/author flag. Initially require the same active content unless a concrete
  compatibility rule has been validated. Player controls/accessibility settings
  outside game-mod content are not synchronized.
- Discover declared dependencies and loader conflicts. Missing metadata is
  reported as unknown, not invented. Check native loading for references or asset
  conflicts the metadata cannot predict.
- Treat installed Workshop content as read-only. Prefer a matching local copy;
  otherwise use Steam acquisition when available or the existing host data-transfer
  path into managed storage. Steam's newest Workshop version is not automatically
  the host's version. A wrong hash cannot be accepted or written over the user's copy.
- Never transfer or activate executable/plugin files. No BepInEx plugin management
  or implicit plugin installation is part of this feature.

## Implementation shape

Keep one production flow in `src/Compatibility`, separating the current large
scanner/installer class only where ownership and recovery need clear boundaries.

**Inventory and planning:** capture the native active set on the game thread;
perform filesystem discovery/hashing on workers. Record package identity, exact
files, hashes, sizes, sources, required order, dependency/conflict information,
game identity and a manifest-format version. Build a local, immutable review plan.
Bound parsing, reject duplicate/case-colliding paths and do not skip unreadable
required files then report success. Size/mtime caches are an optimization, not
final proof that changed content still matches.

**Managed content and profiles:** keep immutable verified package snapshots and
small profile definitions outside ordinary mod discovery. Reuse cached packages
across profiles when their hashes match. Avoid hard links to personal or Workshop
files, since writing one link can change the other. The native adapter chooses
only profile-approved sources and routes profile load-order saves separately.
Profiles are keyed to game compatibility as well as content; a game/branch update
invalidates activation until compatibility is checked again.

**Transfers:** extend existing mod-sync messages and shared reliability/backpressure
with a session-scoped transfer ID, approved plan/manifest hash, per-file identity,
chunk ranges and hashes, cancellation and resume negotiation. Persist verified
progress. Stream to staged files with bounded per-peer buffers and total quotas;
do not keep another complete copy of a large package in memory. Disk space is
checked for staging, final content and recovery before downloading. Schedule
fairly across joiners and preserve lobby/gameplay traffic; do not introduce a
parallel UDP/Steam connection system.

Cancellation stops both sender scheduling and receiver writes. Late completions
from an old session, host, manifest or cancelled operation cannot alter the new
one. Reconnection can reuse verified cached data, but fresh session approval is
required before activation. Interrupted or corrupt ranges are retried within
bounds; valid ranges are retained. Host files changing during snapshot creation
abort that snapshot. A live lobby never silently changes its manifest epoch.

**Activation and recovery:** validate the entire approved file set before making
it selectable. Reject unlisted writes, deletes, executable content, traversal,
Windows path aliases, case collisions and reparse-point escapes. Use a persisted
transaction with Prepared / Activation pending / Loaded verified / Reverted
states. The only activation commit is a small atomic profile selection after
safe exit; recovery runs before native mod loading. An interruption must leave
either the prior complete selection or the new complete selection available.

Use the existing after-exit restart mechanics where appropriate, but do not treat
a multi-file mod profile as the updater's single-DLL replacement. Serialize
updater and profile activation; recheck game identity if an update intervenes.
Never change active loaded content during a match. Returning to normal restores
the normal selection, not an old whole-folder snapshot over current user files.

**Verification/admission:** compare required hashes and order with the mods the
native loader actually enabled and loaded successfully, including errors,
duplicates and asset collisions. Verify the host too. Bind the Ready verdict to
the current game, actual wire protocol, session and manifest epoch. Files
downloaded, queued, present on disk or acknowledged by transport are not enough.
Route the new result into the existing `IsModsVerified`/lobby start gate.
Use the connection's actual runtime game/protocol identity consistently; the
collector currently still reads compile-time `PluginMetadata.NetworkVersion`.
Keep any developer bypass visibly unverified; it cannot claim these guarantees.

## Delivery order and completion gates

| Phase | Deliverable | Required proof |
| --- | --- | --- |
| 1. Protect storage and prove native isolation | Stop host-directed deletion/overwriting of personal data; demonstrate profile-specific discovery, order and Workshop filtering. | Personal files and load order hash-identical before/after; normal and lobby profiles both load correctly on the supported native game. |
| 2. Describe and review the actual requirements | Package inventory, effective order, conflict/dependency checks and exact local change plan. | Different names/paths with the same content resolve correctly; identical names with different content remain distinct; unsafe extras and wrong order cannot pass. |
| 3. Cache and transfer to managed staging | Persistent content cache, manifest-first file requests, worker I/O, streaming, quotas, cancellation, retained progress and bounded retries on existing transports. | Rejoining with a valid complete cache sends zero mod-content bytes; a one-file change sends only that file. Also test multiple clients, loss/reordering/disconnection, large bundles, corruption and full disks. No partial activation. |
| 4. Activate, restart and recover | Durable profile selection, native loaded-state verification, rejoin and return-to-normal flow. | Kill the process at each transaction boundary; recover without modifying originals. Host/game/manifest changes invalidate stale activation. |
| 5. Finish UI and validate the release | Clear mod-level review, progress, retry/restart actions and diagnostics; retire the old mirror installer. | End-to-end supported-game checks and real Steam/direct-network trials pass before reliability claims are made. |

Each phase extends the same implementation. Do not keep the old destructive
installer as an automatic fallback. Existing backups stay intact; previously
synced files with unknown ownership are treated as personal, not auto-cleaned.
Protocol/manifest changes need a deliberate wire revision change and clear
mixed-version rejection. This planning task does not change the build number.

## Acceptance matrix

- Same active content: immediate verification, zero unnecessary writes/downloads.
- Rejoin with cached content after leaving, restarting and returning later:
  instrument sender/receiver payload counters and require zero mod-content bytes.
- Join another server requiring identical content, or change only load order:
  no content resend; activation and loaded-state checks still apply.
- Change one file in a cached mod: transfer that file only. Alternate between two
  retained versions: reuse each version. Corrupt/delete one cached file: repair
  only that file. Eviction never removes active/recovery data or personal mods.
- Required mod missing, changed, disabled, or in a different order: correct review
  and loaded result; missing native data never receives a Ready verdict.
- Personal extras, custom edits, disabled library mods, Workshop duplicates and
  identically named packages: preserve originals and resolve conflicts explicitly.
- Workshop updates mid-check/download/session: no silently mixed versions and no
  modification to Steam's managed directory or subscriptions.
- Disconnect at 10/50/99%, resume, duplicate/reordered/old chunks, changed host
  snapshot and multiple joiners: retained verified data and bounded resource use.
- Cancel before download, during writes, after verification and before restart:
  no activation without the current approval; cancellation does not delete mods.
- Disk full, antivirus/file locks, permission failure, truncated file, corrupt
  metadata, deceptive paths and interrupted commit: clean recovery and useful reason.
- Same size/timestamp but changed bytes; files changed by the user after review:
  final verification detects the change and preserves the user's newer data.
- Native load failure, duplicate-name suppression, unresolved assets and wrong
  order after restart: stay unverified; offer return to the normal setup.
- Steam unavailable, host disappeared, game updated, TCAMP updated, or a different
  host selected after restart: no guessed compatibility or stale auto-join.
- Restore normal setup after disconnect, clean exit and crash. No profile can
  silently remain active for a later ordinary single-player launch.
- BepInEx plugins, settings and saves are byte-identical before/after all sync,
  cancellation, activation and restoration cases.

Use the isolated tools in `tools/TCAMP.RuntimeProbe/README.md` for native proof:
headless, silent from startup, hardware input blocked, owned test copies restored.
Keep automated, native-local and real Internet/Steam results separately reported.

## Boundaries

No new plugin manager, Steam subscription manager, hosting backend, generic mod
marketplace, automatic cosmetic classifier or hot reload of loaded game data.
These are not prerequisites for safe game-mod synchronization. The native profile
adapter was the first unproven integration item during planning. Its isolation
proof and the subsequent transfer/restart results are now in the validation report.
