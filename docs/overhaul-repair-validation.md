# Overhaul repair validation — 2026-10-24

Repairs are integrated on uncommitted `main` in `Z:/TinyCombatArenaMP`. This
document records measured checkpoints; it is not release approval. Version remains
`1.0.0-T`, network revision **8**, for TCA `0.18.2.1T` / Steam testers `25143682`.
All peers need the matching protocol. Nothing has been published.

## Evidence and exact checkpoint builds

The repair evidence is under `release/overhaul-repair-2026-10-24`, a junction to
`C:/Users/Asser/.t3/archives/TinyCombatArenaMP/overhaul-repair-2026-10-24`.
Native runs are under `release/sync-overhaul/runs/`; every run retains its DLL
hash, commands, responses, per-process logs and restoration receipt.

- Pre-update released source: `6fe8063d303e93c9130cbe0b49129ebb02f9f12e`.
- Pre-repair source: `current-before.zip` and 289-file hash inventory in
  `C:/Users/Asser/.t3/backups/TinyCombatArenaMP/overhaul-repair-2026-10-24`.
- Reproduced failing DLL: `d1d70942348d63588ffe6c660134aea093564b3dd193394a8aaeca3e8eaa112b`.
- Initial integrated repair DLL:
  `d94f73d503605fca03b75e06b8539dbcbbf97fb4835e975ec23436ad7f7afef1`.
  This checkpoint precedes additional final-review fixes; do not attribute its
  native receipts to a later DLL.
- Required game DLL: `5da3ccaaf1e10502eed0812a20bbe255b2c8b2566672d79193661441a80d9d8b`.
- Final repaired production DLL:
  `e559048cd59a2d15992981d0773ca8d2bd4d66925415fa6e23c45d74ed0dc557`.

## Reproduced failure and repaired native behavior

| Scenario | Frozen failing build | Initial integrated repair |
| --- | --- | --- |
| Su-25 VVS guns stop firing | 169 `StopLoopingFireSound` exceptions | Zero sound exceptions |
| Host applies 5 HP damage to client after firing | Host 695 HP, client 700 HP | Both 695 HP |
| Subsequent death and respawn | Not claimed as a completed old-build result | Exactly one kill/death, normal respawn, life 1 to 2 |
| Return to lobby after firing/death/respawn | Not claimed | Empty world and completed teardown |

Evidence: `su25-overhaul-before/su25-repair.json` and
`su25-overhaul-after-01/su25-repair.json`. The supplied user Unity log had 6,944
matching sound stacks. Its shared/interleaved log cannot reliably assign every
exception to a particular peer.

`repair-three-combat-02` also passed actual client-to-host and host-to-client
bullet kills, matching ammo/scores on three peers, radar lock/unlock and victim
RWR, rejection of an old-life radar request, two native loading cancellations,
subsequent mission starts, clean teardown and observer rejoin with exact lives.
The first attempt (`repair-three-combat-01`) issued a probe command before the
session existed. Its failure is retained; the driver now waits for a session
and verified native mod inventories before starting flight.

All runs used batch mode, Null graphics, verified FMOD `NOSOUND`, zero game
window handles and pre-start hardware input blocking. Completed runs restored
the owned plugin/config/input-plugin files and verified their hashes.

## Final-build native checks

| Check | Measured result | Run |
| --- | --- | --- |
| Terminal removal overtakes final damage/actor state | Both the known-actor and never-received-own-actor cases were stuck InGame on D94F73D5; E559048C enters respawn, counts once and grants exactly the next life | `repair-terminal-before-01`, `repair-terminal-after-01` |
| Native belt-only changes and mixed ammunition | AP and Mixed selections preserve other combat budgets; exact host-native round sequence/cursor survives host/observer replica deletion and a fresh Client process, same life | `repair-belt-02` |
| Moving fresh-process return | Host and third peer continue following the native owner; life 1, damage/ammo and queued F4E preference retained while active AV8B remains canonical; stream 1 becomes 2 | `repair-moving-return-02` |
| Radar after returning | Fresh low-sequence lock/unlock and victim RWR work; old-stream lock/unlock cannot alter the new stream | Same moving-return run |
| Settled crater backlog | 1,023 canonical/native crater slots agree; bullets/flares actually materialize and retire on both receivers at requested 60/30/15 FPS; observed creation in the receipt frame, maximum 0.64 ms after receipt | `repair-release-inventory-01` |
| Angular pylon release | Actual native host/client launch arguments and resulting initial velocity match the pylon point velocity; approximately 4.8 m/s rotation contribution is retained | Same release/inventory run |
| Nonempty Mod Sync and restart | 1,048,971 content bytes for new fixtures; repeated preparation and fresh-process rejoin each transfer zero additional content bytes; two selected mods load, then nine normal mods return | `repair-mod-sync-01` |
| Final Su-25 repeat | Zero sound exceptions, both peers at 695 HP after the controlled hit, one death/kill, life 1 to 2, clean lobby | `repair-final-su25` |
| Final combat and scene repeat | Three-peer native hits, radar/RWR, ammo/scores, stale-life rejection, two loading cancellations, subsequent starts and observer rejoin all pass | `repair-final-combat` |
| Final campaign repeat | Late entry inherits objectives, pilot pool, tickets and destroyed vehicles; next mission preserves the connected group and fresh readiness | `repair-final-campaign` |
| Final adverse UDP run | Two fault rounds, complete 45-second outage and rejoin preserve identity/life/damage/ammo/scores; 10,498 dropped, 1,077 duplicated, 7,255 reordered datagrams; zero proxy socket errors | `repair-wire-final` |

The movement driver imposes a native Rigidbody/Transform path; it does not
generate replacement network state or simulate aerodynamic flight. At owner
simulation rates 0.825 and 1.2, observed receiver positions stay within 0.403 m
of the intended path at their actual interpolation timestamps. A 350 ms
application-dispatch gap is included before the restart. This is not a measured
Internet latency or rendered smoothness result.

The first belt run froze the aircraft before its wheels contacted the runway.
The corrected driver lets native suspension settle and verifies real rearm
eligibility before holding motion. The first movement driver advanced time but
produced zero displacement; its corrected driver now verifies actual native
movement before assessing replication. Both failed preconditions are retained;
neither is counted as a passing gameplay check. No assertions were loosened to
accept the failed conditions.

`repair-wire-01` on D94F73D5 passed two adverse-network rounds and a 45-second
complete outage/rejoin: 10,719 dropped, 1,134 duplicated, 7,670 reordered
datagrams, zero proxy socket errors. The final-DLL repeat above completed in
107.26 seconds and ended with zero world records, targets and views on all peers.

## Automated verification

`evidence/integrated-core-06.trx`: **1,075 passed, zero failures, zero skips**.
This includes the new gun source/barrel, ammo-belt, motion clock, active-aircraft,
airfield, canonical loss, radar recovery, fragmented-message and protocol tests,
alongside existing updater, Mod Sync, session/life/rearm and transport coverage.
The separate `evidence/integrated-cache-02.trx` has **4 passed**, including the
68,005-file store: **1,079 distinct passing C# cases across the two runs**. The
cache run used the initial integrated DLL; its cache source/test hashes were
rechecked unchanged after the later lifecycle/transport fixes. The interrupted
`full-01` process produced no completed result and is not counted.

The first combined final build exposed one ambiguous enum alias and nine test
setup failures. Fixtures were corrected to provide the intended empty payload,
host-issued life and supported managed lifecycle boundary; assertions remain.
The native terminal-ordering tests separately exercise the actual Plugin score
subscribers and native respawn. The 117-case focused rerun and final core run pass;
failed build/test receipts remain in evidence.

Release provenance fixtures reported 11/11 passes in each PowerShell engine.
The cache implementer's isolated 4/4 result and 68,005-file evidence are separate
from the parent's integrated suite. See `reviews/release-cache-fix.md` in the
checkout for its exact source hashes and limits.
Log diagnosis has 23/23 cases and test-copy ownership 16/16, each passing on
PowerShell 5.1 and 7. These fixture results do not authenticate arbitrary old
log files as belonging to a current launch. Native receipts carry actual build,
process and start-time evidence separately.

## Independent reviews and resolutions

Three independent reviews cover the release comparison, all overhaul changes,
and the whole codebase. Initial reports and implementation handoffs are retained
in the external evidence's `reviews` directory. All three final reviews completed:
`regression-final-review.md`, `changes-final-review.md`, and
`codebase-final-review.md`. Their snapshot hashes, coverage inventories, findings
and live follow-ups distinguish historical defects from later fixes. The last
regression cut reviewed the scoped UDP disconnect and corrected test-driver peer
ID too; its 313-path inventory found no confirmed introduced defect still open.
The codebase report's earlier open disconnect finding is resolved by the later
token-scoped departure checks and passing replay regressions.
After the final build, all **145 production paths** and their hashes matched the
last independent regression-review source archive, with no added/missing paths.
`evidence/final-production-review-match.json` records the comparison. Subsequent
changes were test-driver/fixture corrections and documentation, not production
code hidden outside that review.

| Area | Current implementation / verification status |
| --- | --- |
| Gun sound exceptions and cleanup | Primary-barrel audio, actual source/barrel cosmetics, bounded failure containment; Su-25 and native gun combat pass |
| Canonical local death | Scoped restore continuation, retirement and current-life score bridge; managed Spawning/order tests and native retirement-before-terminal cases pass |
| Returning motion and interpolation clocks | Canonical reconnect stream with owner simulation time preserved; managed tests and moving fresh-process native check pass |
| Ammo belt and next-aircraft selection | Canonical belt/cursor and active loadout/identity; public setter tests after active roster, native mixed-belt/repair and queued-selection/reconnect checks pass |
| Munition release velocity | Native point velocity at the pylon; host/client zero/angular native assertions pass |
| Transient scheduling | Bounded priority for transient creation; native 1,023-crater checks pass |
| Radar reconnect | Canonical aircraft stream scopes requests; managed admission tests and fresh-process native lock/unlock/stale-stream checks pass |
| Airfield selection | Host corrections, scene/map invalidation and deterministic fallback; managed tests and Su-25 native spawn pass |
| Fragment reassembly | Bounded declaration/allocation/count/bytes/lifetime, retries and cleanup; all 45 integrated cases pass |
| Raw UDP ingress and same-process reconnect | 1,024-packet/2-MiB/2-second queue; per-connect identity, proof takeover, bounded retired tokens, one-way loss detection and token-scoped disconnect; actual UDP/drop/replay cases pass |
| Release provenance | Immutable staged-source build with tree checks; 11-case fixtures pass in both PowerShell engines |
| Cache accounting | Separate managed-store traversal from content limits; all four integrated large-cache cases pass |
| Test ownership and log diagnosis | Owned-file hash checks, per-copy Unity logs and full-file diagnosis; sentinel/checker cases pass in both PowerShell engines |

## Existing empty mod-folder repair

Two client Mod directories, `3433449845` and `3433472232`, contained **zero files**
and 92/37 directory entries respectively. Their missing definitions caused the
native errors seen before gameplay. After verifying every entry was an ordinary
empty directory, they were moved intact outside `Mods` to the same client's
`TCAMP-Repair-Quarantine/empty-mod-skeletons-20261024` directory. No mod content,
Workshop subscription, setting or save was deleted. The complete layout and a
guarded reversal script are in `evidence/empty-mod-quarantine.json` and
`evidence/Restore-EmptyModSkeletons.ps1`. This is a one-time local repair, not a
Mod Sync behavior or ownership expansion.

## Restoration, local installation and package

All owned test games and UDP proxies stopped. Every completed/failed native run
has its restoration receipt; temporary probe/isolation DLLs and disabled-input
files are absent from all three copies. The original mouse-flight plugin and
test configs were restored before installation.

The final personal-file check verifies **3,109 files**, with zero changed,
missing or added files. The initial 3,105-file manifest omitted four Settings
files already present in the first Run.ps1 pre-launch backup; those four were
independently compared to that backup and preserved. They were not removed as
newly generated files. Native normal startup pruned only the obsolete Undefined
entry in the client's load order after the empty-folder quarantine. Its original
bytes were restored from the verified backup; the generated version and exact
restoration reason are retained. See `evidence/personal-verification.json` and
`evidence/personal-before-supplement.json`.

The exact E559048C DLL was installed and hash-verified in both Host/Client copies
through `RunLiveTest.ps1 -NoBuild -DeployOnly -Role Both`. No ordinary game was
launched. The root `RunMultiplayerTest.bat` now uses this tested main-checkout
build. The dedicated observer copy was restored to its pre-test installation.
Source changes remain uncommitted, with no tag, push or published release.

The local experimental package is
`release/overhaul-repair-2026-10-24/package-final/TCAMP-v1.0.0-T-plugin.zip`,
SHA256 `90a26216c0808fe69048020518a128e8bfa7b5f1df6b0e478c97610a59628463`.
It contains TCAMP.dll and installation notes only. Its generated catalog entry
has `Approved=false` and `Readiness=experimental`; it is unpublished.

An interrupted disposable cache fixture remains in C: Temp because automatic
approval review blocked its recursive cleanup. No alternate deletion method
was attempted. This does not affect the installed build or personal files.

## Verification limits

Real two-account Steam/WAN play, larger player counts, rendered/audio quality and
long-duration performance remain outside these one-PC checks. No measured FPS
improvement or universal stability claim follows from passing these scenarios.
The native Spawning-time death race is covered by managed production-decision
tests plus native ordinary/retirement loss and live-return scenarios; a timed
native kill during the narrow restore wait itself was not separately executed.
Campaign-aircraft/vehicle-turret cosmetic routing has managed/source coverage;
audible/visible presentation quality is untested under the required isolation.
