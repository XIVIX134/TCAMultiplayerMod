# Local multiplayer launcher

On this PC, `Z:/TinyCombatArenaMP/RunMultiplayerTest.bat` calls the adjacent
`RunLiveTest.ps1`. These are local scripts excluded from Git, not release assets.
The Host and Client game copies remain beside that launcher.

The launcher now builds the unified implementation directly in `Z:/TinyCombatArenaMP`
on `main`. It verifies `src/Release.props`, reference/game DLL
fingerprints, plugin version and installed hashes before starting the games.
An explicit `-SourceRoot` must also contain the unified implementation. Missing
source is an error; there is no fallback to a separate development worktree.

`RunMultiplayerTest.bat -DeployOnly` builds and installs both copies without
starting games. Add `-NoBuild` to use the existing compatible build, or add both
`-NoBuild -NoDeploy` to verify the existing installations. The ordinary launcher
remains a manual playtest entry point; agent-run game tests must still use the
silent, headless, input-isolated RuntimeProbe workflow.

On 2026-10-24 the old launcher was found to have built and installed **0.4.3** from
the root WIP. After correcting source selection, the actual batch entry point
built and installed **1.0.0-T** into both test copies. Both hashes match the
reconnect-tested candidate:
`d524c625a5a045481e245a61fcf575fd49dfb7b5251757d2f564e0d7a751d492`.
That first repair rejected the then-obsolete root source. No game was launched
during that deployment check; both configurations and the root WIP build were
unchanged. The subsequent [main consolidation](main-consolidation.md) replaced
that old root implementation, retired the extra worktrees and moved the launcher's
default source to main. The newer DLL and validation are recorded in that report.

Before/after script copies, original installed DLLs and the installation receipt
are retained under `release/launcher-fix-2026-10-24/`. This deployment intentionally
leaves the new plugin installed in the two test copies. It is separate from the
temporary RuntimeProbe installations restored after automated tests.
