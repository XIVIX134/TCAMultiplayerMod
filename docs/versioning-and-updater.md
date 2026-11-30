# Versioning and updater

This report records the updater milestone. The later Mod Sync candidate advances
the wire revision to 6; see [current Mod Sync validation](mod-sync-validation.md)
for the latest package and full-suite results. The updater evidence below remains
the record of its own implementation checks.

The development build is **1.0.0-T**. Implementation, local packages and validation
are complete; no commit, push, release publication or normal-game installation
was performed. The default catalog URL currently returns HTTP 404 because the
catalog has not been published. This leaves the installed mod unchanged.

## Release identity

`Major.Minor.Hotfix-S/T` is the public label. S targets Stable; T targets the
Test game. Hotfixes increment the third number, feature updates the second,
and major overhauls the first. Reset lower numbers when increasing a higher one.
Each changed published payload needs a new full version. Promotion to Stable
may keep the three numbers after verifying and packaging the S variant.

`src/Release.props` is the single source for version and verified game metadata.
MSBuild generates the C# constants and numeric assembly/BepInEx versions from it.
The build and packager reject a suffix that disagrees with the verified branch.
Multiplayer uses `TCAMP/<protocol revision>/<actual game version>/<actual game module ID>`, independent of the
public label. Increment the protocol revision when interoperability changes.
The unified multiplayer architecture remains the gameplay implementation.

## Selection and detection

The updater reads an HTTPS catalog at:

`https://github.com/XIVIX134/TCAMultiplayerMod/releases/download/updater-catalog/updates.json`

`UpdateCatalogUrl` replaces the old `UpdateApiUrl`; an existing `/releases/latest`
configuration is ignored. `AllowExperimentalUpdates` defaults to false. Test game
membership does not automatically opt a player into experimental mod packages.

The independent startup component reads the game version, module identity and
on-disk SHA256 without referencing game-specific types. When available, it also
reads Steam's beta name/build ID and the matching installation manifest. Only
the public and `testers` branches map to S/T. Conflicting evidence or a game
installation still changing is ineligible. Without Steam/manifest evidence, the
catalog must map the exact files unambiguously to one branch.

The selector validates catalog schema, canonical labels, explicit branch agreement,
unique identities, exact assets, checksums and game fingerprints. It then filters
by verified game compatibility, approval, revocation, updater support, experimental
preference and prior failures before comparing the three numbers numerically.
S/T has no version precedence. An identical package does nothing; an equal-version
hash mismatch is an explained repair. A compatible newer install is not downgraded.
Changing game branches offers an explained compatibility switch, including when
the matching package has the same or a lower number.

Gameplay can initialize offline against the compiled, exact supported fingerprint.
The catalog can authorize unchanged installed bytes for an additional verified
game build. Unsupported gameplay remains disabled while the updater checks.
Checks, downloads and prompts cannot replace files during a multiplayer session.
Destroyed updater instances cancel outstanding network work.

## Installation and recovery

The current payload is deliberately one DLL. A separate gameplay/updater DLL
layout is unnecessary for atomic replacement of this package. The bootstrap is
isolated from native gameplay initialization inside TCAMP.dll; an external helper
also watches the restarted process, covering a plugin that cannot initialize at all.
Unknown multi-file payload layouts are rejected instead of partially installed.

Downloads are bounded while reading. The catalog is refreshed before staging;
package size/SHA256, the single exact DLL entry, DLL SHA256 and assembly identity
are checked. The current game and plugin are checked again before staging.
Staging never overwrites the live DLL. A persisted transaction resumes after a
later launch, so choosing Later does not lose the download.

The hidden PowerShell helper waits for the original process identity to exit,
then rechecks the game hash, Steam installation identity, pending DLL and installed
DLL. `File.Replace` atomically installs the DLL and retains `.previous`. Literal
paths and data files replace interpolated batch commands; paths containing quotes,
spaces, brackets, percent signs, exclamation marks and ampersands are tested.

A receipt remains until gameplay initialization reports success. Failed starts
can stage a compatible backup for an explained restart. If the relaunched process
exits before initialization succeeds, the external helper restores a verified,
still-compatible backup after exit. It never terminates a running game to roll
back. A failed package/game pair is remembered to prevent repeated offers.
Backups incompatible with a changed game remain disabled. The helper observes
startup for up to 30 minutes; backups and receipts remain available afterwards.
An unreadable original plugin installed manually still requires manual repair.

## Packaging and publication

Build and package locally:

```powershell
dotnet test tests/TCAMP.Tests.csproj -c Release
./scripts/PackageRelease.ps1 -Version 1.0.0-T -OutputRoot release/my-release
./scripts/BuildUpdateCatalog.ps1 `
  -EntryPaths release/my-release/TCAMP-v1.0.0-T-plugin.entry.json `
  -OutputPath release/updates.json
```

Packaging checks the compiled version and game reference hash, generates the
README, ZIP/DLL hashes and catalog entry, and refuses to overwrite an existing
package. Entries start **unapproved**. `BuildUpdateCatalog.ps1` merges entries
with `-ExistingCatalog`, rejects changed bytes under an existing identity, and
can approve explicitly listed versions with `-Approve 1.0.0-T` after verification.
Approval is release publication work, not a consequence of generating a package.

Upload immutable assets first and verify the downloaded bytes. Then publish the
reviewed catalog as `updates.json` on the dedicated `updater-catalog` release.
The catalog is the mutable pointer; versioned package assets stay immutable.
The local catalog generated in this task is intentionally unapproved.

The release script uses `--latest=false`, marks Test releases as GitHub prereleases,
refuses to overwrite existing release assets, and verifies the legacy `/latest`
tag remains unchanged. Keep the catalog release out of `/latest` too. Existing
Stable clients still use that endpoint and are not branch-aware. Do not advertise
a Stable bridge until it has been built and tested on the actual Stable game.
Existing Preview users must manually install this first updater-capable package;
their current updater is disabled. No compatible Stable binary was invented here.

## Validation

- Release build: zero warnings/errors. Full suite: **655 passed, zero failed/skipped**,
  including 39 updater cases. Evidence: `release/updater-validation/updater-final.trx`.
- The real hidden PowerShell installer ran against temporary files: successful
  replacement/backup, game changes, corrupted staging, changed installed files,
  locked targets, compatible rollback, incompatible rollback refusal, and startup
  failure recovery through a stub process. No ordinary game restart was triggered.
- Seven release-tooling checks passed. The production C# catalog parser/selector
  accepted the generated package: unapproved withheld, approved T selected, S
  refused, extracted DLL hash verified. Published bytes were not fetched.
- Native startup: the isolated, silent, input-blocked game loaded the updater,
  gameplay and new version label. A build fixture overriding only the supported
  game version withheld gameplay patches while still checking for updates.
  That fixture is evidence of the startup boundary, not support for another game.
- Native evidence: `release/sync-overhaul/runs/updater-native-final` , `updater-unsupported-02` and
  the final two-peer lobby run `updater-final-peers`; test plugins/configurations were restored afterwards. Shared game storage matches its pre-test snapshot.
- Network delivery of a future published catalog/package and account-to-account
  Steam play remain unverified. A normal launch currently gets catalog HTTP 404
  and continues running its verified compatible installation.

Local candidate: `release/updater-validation/package-final/TCAMP-v1.0.0-T-plugin.zip`.
DLL SHA256: `a4d7dd9ce93897b834dc53dbae7f8aea39ed2dccca7fc48c36b2b0b8f199b2cc`.
