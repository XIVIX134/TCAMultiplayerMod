# Sync overhaul: measured changes, 2026-10-21

This records the `/4` sync milestone. Subsequent `/5` connection changes and
their validation are in [connection-stability-validation.md](connection-stability-validation.md).

The Preview sync overhaul is implemented in `fix/preview-udp-receive` and remains
uncommitted and unpublished. The final automated suite passes **588 tests, zero
failures, zero skips**. Native checks used up to three real game processes on
one Windows PC over localhost Direct UDP. This establishes local regression
results, not Internet performance or competitive readiness.

## Exact builds

- Game: TCA `0.18.2.1T`, Steam Testing build `25143682`.
- Game assembly SHA256: `5DA3CCAAF1E10502EED0812A20BBE255B2C8B2566672D79193661441A80D9D8B`.
- Frozen baseline: prior `/3` reliability candidate, **538 tests**, plugin SHA256
  `096DC92FFC94D2E198580C5FC07D1543FC599119CDC9A37795230EFB38A1D571`.
- Final `/4` plugin SHA256:
  `59AC167C6D31EE363635890208A2F011DBAFE401511C995E3F349EBF4EF73708`.
- Base commit: `6fe8063d303e93c9130cbe0b49129ebb02f9f12e`. The frozen source also
  includes the earlier uncommitted reliability fixes; a comparison against this
  commit alone is not the before/after used below.

Local evidence lives in `release/sync-overhaul/`. The frozen DLL, source and
source hashes are under `before/`; each native run has `build.json`, process
records, individual command/response JSON, snapshots and archived logs. The
candidate DLL and source/evidence hashes are preserved under `candidate/`.

## Failures reproduced on the frozen old build

The state comparison was repeated on both exact DLLs with the same current
probe, held flight motion, game data, headless graphics, pre-start input blocking
and FMOD `NOSOUND`. It invokes native actions; it does not implement sync itself.

| Scenario | Old measured result | New measured result | Evidence relative to `release/sync-overhaul/` |
| --- | --- | --- | --- |
| Client deploys one flare and one chaff | Client had 1/1 objects; host had 0/0. Client ammo was 149/29; host replica still 150/30. | Both had 1/1 objects and 149/29 ammo. | `runs/baseline-03/state-scenarios.json` and `runs/candidate-state-03/state-scenarios.json`, `deployed` |
| Host loses a wing tip | Both showed six remaining parts, but owner HP was 475 and client replica HP was 500. | Both showed six parts and 475 HP. | Same files, `damaged` |
| Delete the client's copy of that damaged host aircraft | Still missing after five seconds. | Recreated after the same wait, with 475 HP and six parts. | Same files, `recovered` |
| 2.5-second bidirectional UDP blackout overlaps a gun-stop | Host kept firing: 164 rounds consumed versus the owner's 47. After recovery, host/client ammo stayed 136/253. | Host accepted 17 shots and did not invent further fire. After recovery, both had 283 rounds. Local unaccepted predictions were reconciled. | `runs/baseline-outage-01/wire-outage.json` and `runs/new-outage-01/wire-outage.json`, `settled`; this pair used an earlier `/4` development DLL recorded in each run |
| Load campaign T04 | All three peers' runtime snapshots contained zero objectives. | All three contained `DestroyArmorColumn`, `ProtectStaging`, `NoBlueLosses`. | `runs/baseline-campaign-01/campaign-recovery.json` and `runs/campaign-03/campaign-recovery.json`, `before` |

The campaign cause was `InitializeArenaRuntime` calling cleanup that cleared
`_missionParams`, then failing to restore that reference. The fix also restores
the source of home-base, aircraft and loadout defaults; those individual defaults
were not exhaustively asserted by this objective test.

Two further before/after regressions ran through production packet handlers:

- A third player's part-loss notification count was **0 instead of 1** because
  the host relay's sender-validation switch omitted `PartDestroyed`. It now
  delivers once and rejects a forged victim. See `part-relay-regression-before.log`
  and `part-relay-regression-after.log`. The final production path uses canonical
  damage records, so this event relay is no longer its authority mechanism.
- A delayed campaign-start packet changed the next match's stored clock to
  **12,345 seconds**. Session/match validation now rejects it. See
  `campaign-scope-before.log` and `campaign-scope-after.log`.

## What the implementation changed

- `ReplicatedWorld`, `WorldSyncChannel` and `NativeWorldReplication` assign shared
  identities and versions, publish host records, compare complete inventories,
  and retry native creation when objects or dependencies are missing.
- Session/match, aircraft life and loadout epoch checks reject stale work.
  The host grants exact lives; clients do not invent independent counters.
- Native host bullets, munitions and countermeasures decide combat outcomes.
  Client weapon predictions are presentation and are reconciled to accepted
  records. Per-shot commands replace a persistent remote gun-firing flag.
- Damage records preserve HP and exact part identities; actor records preserve
  ammunition and stores. Map placement distinguishes otherwise identical named
  structures. Cluster children receive independent object IDs.
- Rearm, radar, score and sortie paths use the new authority/lifecycle rules.
  Abandoned native loads complete cleanup before a later load can commit.

Local flight remains owner-driven. This is not a server flight-model rewrite or
an anti-cheat system. Online player aircraft use standard native ammo/damage
limits; individual single-player unlimited-ammo/damage preferences do not set
different online budgets. Actual rearming remains available.

## Native checks on the final DLL

| Check | Observed result | Run/evidence |
| --- | --- | --- |
| Three-peer campaign | Exact objectives; damaged M113 restored at HP95; missed vehicle destruction recovered; tickets, objectives, clock and strategic targets converged. | `campaign-03/campaign-recovery.json` |
| End and restart a sortie | All three mark the pilot no longer flying, then agree on life 2; no death or pilot-pool charge. Native results/Sortie buttons exercised. | Same file |
| Actual client gun hit on host | Native bullets collide and produce exactly one additional kill/death on all peers; ammo converges. No direct damage injection in this test. | `radar-projectiles-01/radar-projectile-regression.json` |
| Actual host gun hit on client | Native bullets produce exactly one additional kill/death on all three peers. | Same file |
| Radar and respawn | Lock, unlock and victim RWR agree; old target-life lock is rejected; fresh lock works after native UI respawn. | Same file |
| Cancel during loading | Two native loading cancellations, subsequent successful starts and lobby teardowns; no duplicate scene names, aircraft or world records left in the lobby. | `radar-projectiles-01/scene-transitions.json` |
| Rejoin | New observer peer 4 agrees exactly with host lives `(1,8), (2,6), (4,1)`. | Same file |

The first repeat of the new gun test assumed score totals reset on lobby return.
The game retains session scores. Its failed probe assertion is preserved as
`probe-score-assumption-failure.json`; the corrected test checks a one-point
increase. This was a test-driver defect, not a mod defect.

## Additional native evidence collected during the overhaul

These ran on earlier `/4` development builds; their hashes are retained. They
were not all repeated on the final DLL. Their corresponding automated tests are
included in the final suite where the behavior can be exercised outside Unity.

| Check | Result | Run |
| --- | --- | --- |
| Three-peer wire faults | 80 ms configured delay, 65 ms jitter, 12% loss and 15% duplication; 589 datagrams dropped, 704 duplicated, 3,324 reordered during the fault window. HP, parts, ammo and stores converged after replica deletion. | `mixed-wire-02/mixed-wire-faults.json` |
| Host loses a living player's replica | Rebuilt with same life, score, HP475, six parts, gun/flare ammo and consumed missile. Earlier new-build failure had incorrectly published zero HP. | `host-recovery-01` (failure), `host-recovery-02/host-replica-loss.json` (fixed) |
| Bomb and cluster | Same bomb ID; deleted bomb rebuilt; 103 independently identified cluster children agreed on all peers; deleted child rebuilt; terminal cleanup completed. | `host-recovery-02/bomb-cluster.json` |
| Map changes | All peers agreed on 448 object identities; missed building damage recovered. Crater overflow converged to 1,023 slots with zero position difference. | `three-peer-04/map-state-scenarios.json`, `crater-capacity.json` |
| Rearming | Native menu refill/loadout change; old-epoch flare rejected, fresh flare accepted. Empty gun stayed empty when triggered. | `rearm-02/native-rearm.json`, `lifecycle-01/changed-loadout-old-epoch.json`, `depleted-gun.json` |
| Critical loss/ejection | Early respawn denied while critical loss was incomplete; completed death counted once; ejection/re-sortie did not charge a pilot death. | `lifecycle-01/critical-respawn-after.json` |

Application-level suppression tests deliberately discard selected messages after
transport ACK. Those test state repair. The outage and mixed-wire proxy tests
drop actual UDP datagrams before ACK; the two mechanisms are not interchangeable.
Proxy socket errors occurred later during shutdown, outside the passing fault
window; that window's saved snapshot reports zero socket errors.

## Verification and limits

```powershell
dotnet test tests/TCAMP.Tests.csproj -c Release --no-restore --verbosity minimal --logger 'trx;LogFileName=final-sync-overhaul.trx' --results-directory release/sync-overhaul/evidence
git diff --check
```

Both pass. Full results: `final-suite.log` and
`evidence/final-sync-overhaul.trx`. See
[`tools/TCAMP.RuntimeProbe/README.md`](../tools/TCAMP.RuntimeProbe/README.md) for
repeating native scenarios and restoring the test copies.

Unverified: real Internet/NAT/Steam-account sessions; larger player counts;
long-duration campaign load; all aircraft/maps/content; visual/audio quality;
moving-target combat at WAN latency; missile seeker/countermeasure hit-or-miss
correctness; repeatable frame-time/bandwidth before/after benchmarks. A final-DLL
AIM82B release was observed to miss a held target; that probe had no asserted
seeker acquisition, so it proves neither correct guidance nor a guidance defect.
No FPS improvement or competitive-readiness claim is made.

Final native runs had no TCAMP error/exception entries in their BepInEx logs.
Standalone Unity startup logs contain `SteamApi_Init returned false`; Direct UDP
continued. These tests do not establish Steam functionality. Older failed runs,
including initialization errors found and fixed during repair, remain archived.

The test processes/proxies are stopped. Original test-copy DLLs/configs were
restored and hash-verified; probe/preloader files were removed and the mouse-flight
plugin restored. Pre-existing shared settings/profile/persistence content was
unchanged; four default settings files generated by this turn's test startup were
archived separately to restore the prior file set. The primary game installation
and the root WIP source were not modified by this work. Every peer must use `/4`
to play this candidate; `/3` is incompatible.
