# Session overhaul — 2026-10-23

This extends the unified implementation in `fix/preview-udp-receive`. The local
candidate remains **1.0.0-T**, for TCA **0.18.2.1T**, Steam testers build
**25143682**. Network revision **7** requires every peer to update. No release,
update catalog or installation in the normal game has been published by this work.

The subsequent [reconnect fix](reconnect-recovery-validation.md) removes the wait
for an old connection to time out after a process restart. Its measurements and
newer test/build receipts are separate from this session-overhaul milestone.

## Player behavior

- Hosts have an **Allow joining during a mission** toggle, enabled by default and
  remembered in their host configuration. It controls new entrants. Players who
  already participated in the current mission can still return during their
  three-minute reservation. Turning the toggle off does not eject an entry that
  the host has already admitted.
- A late arrival verifies mods, chooses a permitted aircraft/team and presses
  **Join mission**. Their game loads separately, applies the host's current world,
  then receives permission to enter. The other pilots keep flying. Campaign
  arrivals see the current briefing before starting their sortie.
- Catch-up includes damage, stores, destroyed campaign units, map changes,
  objectives, tickets and the shared pilot pool. Receiving network data is not
  sufficient: required native replicas must actually be created/applied.
- A disconnected player retains their identity, team, score and current aircraft
  life for three minutes. The host retains the aircraft and it remains vulnerable.
  Rejoining restores its current position, damage and ammunition. A dead pilot
  returns to the normal respawn/briefing rules; reconnecting cannot grant a free
  resurrection or reset campaign pilot losses.
- If an entry was cancelled after a life was granted but before the aircraft
  arrived, that unused life is ended. A retry gets a newer host-issued life so
  delayed commands from the abandoned entry cannot take effect.
- **Reconnect to last session** is available after leaving or losing a connection.
  A short-lived recovery record in `BepInEx/cache/TCAMP/SessionRecovery` also
  survives a process restart, including a Mod Sync activation restart. It contains
  private admission proof, not saved battlefield authority. The live host decides
  whether the reservation is still valid. It is not copied to rosters or logs.
- Loading shows the current stage and the players still loading. A host can cancel
  a group start; a joining client can cancel only their own entry or leave. Initial
  group loading and individual joins have bounded waits. Native loads finish their
  cleanup before another operation can reuse the scenes.
- Replays and the next campaign mission keep the group connected in a shared
  lobby. Selections are retained where valid and players ready up again. The last
  mission does not silently switch to another campaign. Session scores remain
  session scores, consistent with the preceding implementation.

## Shared-system implementation

`ConnectionAdmission` is part of the existing `ConnectionManager`. It maps a new
transport connection to the reserved logical player only after a private
session-bound proof. A valid returning player can replace an active connection;
the old route is revoked and its normal departure cleanup completes before the
new route is installed. Direct UDP allows at most two pending handshakes beyond
transport capacity so this proof can be checked. These are not extra player slots.
Admission timeouts remain bounded, and it never routes an offline logical ID to another player's
numerically identical transport ID. Network housekeeping uses unscaled time.

`LobbySessionFlow` is part of `LobbyManager`. Admission/loading/catch-up/entry
messages carry session, match and random operation identity. Readiness is checked
again before entry. The normal session state machine has a `CatchingUp` phase;
it permits replica application while excluding local flight/combat admission.
The existing `SceneLoadSequence` still owns cancellation and scene lifetime.

`WorldSyncChannel` captures a normal world inventory and queues canonical records
through its existing bounded, coalescing delivery. `NativeWorldJoining` checks the
inventory versions and actual adapter application; newer records and authoritative
removals satisfy the same baseline. Returning local aircraft are restored after the
host grant and before controls are attached. No second damage/ammo/world ledger was
added. Terminal campaign state stays in the shared world for late arrivals.
`NativeWorldScores` captures the existing `ScoreTracker` totals into the same world
inventory. Clients apply these snapshots, while kill notifications remain feed
presentation and do not increment restored totals. Team credit from players who
have left is retained. Score records cannot create session membership.

Native testing reproduced a separate Mod Sync filesystem fault at the observer
installation: the final load-order path was **226 characters**, but appending its
temporary suffix made it **263**. Mono rejected that path and restored normal mods.
`ModStoragePaths.WriteAtomic` now uses a sibling temporary filename (**245**
characters in this case) and deletes only a temporary file it created. The native
rerun and a focused atomic create/replace regression cover this correction.

## Evidence

The frozen starting source/DLL and passing **696-test** baseline are under
`release/session-overhaul/before/`. Focused and full automated results are under
`release/session-overhaul/`; the final suite is `session-final-scores.trx`: **720 passed, zero failures, zero skips**. The release build has zero warnings/errors.

Automated coverage includes loss/duplication/reordering, host toggle enforcement,
pending native application, cancellation racing entry grants, stale scopes,
mission completion during catch-up, death overtaking a returning-player grant,
identity restoration across a new transport and process, expired reservations,
private recovery-file corruption and game mismatch, fresh replay readiness,
personal/team score restoration and late kill-notification deduplication.
The existing stale-life, rearm, damage and replica-recovery suites remain enabled.

Final DLL SHA256: `22af137534502c188d2112edb2e2f5b5aeb37b9ea1de487e02c25594b6a4093f`.

Native evidence is under `release/sync-overhaul/runs/`. Every run records its exact
DLL hash in `build.json`; development runs must not be described as tests of a
different later DLL.

| Scenario | Evidence |
| --- | --- |
| Late dogfight entry; existing host damage; living rejoin with unchanged life, HP and flares | `session-join-02/session-flow.json` |
| Dead-player rejoin preserves life/deaths and returns to respawn | `session-join-02/dead-reconnect.json` |
| Late campaign objectives, tickets, pilot pool and destroyed vehicles; next mission and replay | `session-release-campaign/session-campaign.json` |
| Blocked catch-up cancellation leaves two existing aircraft unchanged; retry; reserved aircraft takes further damage before reconnect; historical team scores match after rejoin | `session-release-three-02/session-three-peer.json` |

The Mod Sync restart integration also passed on the preceding candidate, before
the score-only extension: `session-mod-restart/mod-sync-scenario.json`. Initial
content transfer was **1,048,778 bytes**, repeated preparation **0 additional bytes**,
and restart/rejoin **0 content bytes**. The client kept logical player ID **2**,
loaded the two approved fixture mods and restored **nine** normal loaded mods.
That run records DLL hash `7de462b3a8c4151ce5e7a4e86af5be6f07713179c56b9d2fb4bc175714dc09df`.

The initial campaign-next test incorrectly expected another mission after T04,
which is the last available mission in that campaign. The retained failure shows
the intended last-mission guard. The corrected test selects the preceding mission
and verifies next-mission selection and loading. An earlier controlled-hit probe
omitted its required attacker argument; its corrected continuation is recorded.
These were test-driver errors, not failed gameplay assertions hidden by retries.

All native tests use isolated copies, Null graphics, pre-start input blocking,
batch mode and FMOD NOSOUND. Config/plugin restoration is recorded per run.
All owned test game processes were stopped. **3,102 personal mod/load-order files**
across the three test copies matched their pre-integration hashes. Shared
Settings/Profiles/Persistence matched the snapshot taken before the first session
run. The normal game installation was not replaced.

On the final three-peer build, the returning pilot kept **life 1**, **119 flares**,
and the additional damage received while disconnected (**495 -> 490 HP**, restored
at **490 HP**). After a subsequent team kill, host and returning observer both
reported **team totals [1, 0, 0, 0]**, host **1 kill**, and victim **1 death**.

The local experimental package is
`release/session-overhaul/package/TCAMP-v1.0.0-T-plugin.zip`, SHA256
`5e4edd67981189fc64d71efd6fdfd4eb232955a53d04a0eb2f4ca4a7046dd93b`.
It contains only `TCAMP.dll` and installation notes. Its catalog entry is unapproved
and unpublished. `release/session-overhaul/final-verification.json` records the
package, native-build receipts, automated totals and cleanup checks.

## Remaining limits

These are automated tests and native local checks, not account-to-account Steam
or Internet validation. Two logged-in Steam accounts on separate PCs, real WAN
latency/router behavior, eight-player performance and ordinary rendered UI/flight
feel still require playtesting. No performance percentage or universal-mod
compatibility claim follows from these checks. Host migration and restoring an
entire mission after the host process exits are not implemented; reconnecting
targets an existing host session.
