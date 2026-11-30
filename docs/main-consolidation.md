# Main consolidation and local launch repair — 2026-10-24

The user explicitly requested moving the complete unified implementation into
`Z:/TinyCombatArenaMP` on **main**, overwriting the older unfinished implementation,
and cleaning up the codebase. Main is now the only registered Git worktree.
The work remains uncommitted and unpublished.

## Migration and recovery

- Copied and hash-verified **281** source, tool, documentation and local reference
  files from the unified checkout. Removed **247** obsolete code/build files from
  the destination, preventing old untracked classes from remaining in compilation.
- Preserved the older root work and the complete unified source in verified ZIP
  snapshots, hash manifests, diffs and status records under
  `C:/Users/Asser/.t3/backups/TinyCombatArenaMP/main-consolidation-2026-10-24`.
- Archived and retired both the former development worktree and the clean older
  `release/v0.4.2-source` reference worktree. Branch history was not rewritten.
- Copied and verified **11,295** historical evidence files on C:. Main's historical
  `release/` subfolders link to that archive, including the observer test copy.
  The former development path retains only a README and an evidence link so older
  report/package links still work; it contains no active source or Git worktree.
- Updated `AGENTS.md`, the local test/build launchers and documentation to use main.
  The game installations, mouse-flight project, personal mods, settings and saves
  were outside code replacement and cleanup.

The local reference DLLs remain ignored and are not redistributed. The game
fingerprint is still the verified TCA **0.18.2.1T**, Steam testers build **25143682**.

## Startup failure shown in the screenshots

The logs established that `--tca-live-transport=DirectIP` was ignored while the
saved setting remained Steam. The host failed with **Steam is unavailable** and
the client attempted to treat `127.0.0.1` as a Steam identity. Autostart had already
hidden the native menu, leaving its background visible after the exception.

The launcher option now selects the requested transport without changing the
saved preference. A Mod Sync restart retains its approved session transport.
If autostart throws, the native menu buttons are restored.

Nine new tests cover explicit transport selection, ordinary-launch defaults,
managed restart precedence and invalid choices. The complete suite on main passed
**777 tests with zero failures/skips** (`release/main-consolidation-2026-10-24/main-final.trx`).

Two real native checks also passed, with graphics disabled, FMOD NOSOUND from
startup and physical input isolated:

- `main-direct-launch`: both copies kept their saved Steam setting, used Direct
  UDP from the command-line override, reached the same lobby and verified their
  normal loaded game mods.
- `main-menu-recovery`: an owned socket deliberately occupied the host port.
  The resulting bind failure restored the native menu, including its enabled
  **MULTIPLAYER** button, rather than leaving only the background.

Evidence is under `release/sync-overhaul/runs/<name>/live-launch.json`, with exact
build receipts, native logs and restoration records. Both runs were restored;
no game process was left running. All **3,105** checked personal mod/load-order
and shared-storage files matched the fresh pre-test hashes.

The screenshot's separate missing-`Mod.json` warnings refer to client folders
`Mods/3433449845` and `Mods/3433472232`. Inspection found directory skeletons with
no files. Native loading still verified the normal mods. These personal Mods
paths were left intact; this migration does not claim to repair those warnings.

## Installed build and package

Both Host and Client test copies now contain the main-built **1.0.0-T** DLL:
`d1d70942348d63588ffe6c660134aea093564b3dd193394a8aaeca3e8eaa112b`.
This installation followed native restoration and intentionally remains installed.
`RunMultiplayerTest.bat -NoBuild -DeployOnly` verified it without starting games.

The matching local experimental package is
`release/main-consolidation-2026-10-24/package/TCAMP-v1.0.0-T-plugin.zip`.
It contains only the plugin and README; its catalog entry is unapproved.
`release/main-consolidation-2026-10-24/final-verification.json` records hashes,
test counts, native results, file preservation and space measurements.

## Cleanup status and tooling limit

The final verification measured approximately **71.95 MiB more free space on Z:**
than at the start of the migration. Free space was **258.67 MiB** at that check.
These are filesystem snapshots; other processes can change the available space.

A further **301.26 MiB** of obsolete files have verified copies under
`C:/Users/Asser/.t3/archives/TinyCombatArenaMP/main-consolidation-2026-10-24`:
the **229.31 MiB** game archive and **71.95 MiB** of old logs, decompiler output,
review artifacts and obsolete local plans. Their originals remain on Z:.

Automatic approval review rejected removing those originals with **blocked by
policy**, including after the user explicitly approved removal of the game
archive. Those removals were not performed through another tool or shell.
`Finish-Cleanup.ps1` in the backup directory is prepared for direct user execution
in PowerShell 7. It verifies both copies of every listed file before removing
anything, supports `-WhatIf`, and targets no game installation, mod, save or config.

Live account-to-account Steam, Internet/NAT and rendered-performance checks remain
outside this single-PC validation. Historical crash timing belongs to the exact
builds recorded in the reconnect report, not a new measurement of this DLL.
