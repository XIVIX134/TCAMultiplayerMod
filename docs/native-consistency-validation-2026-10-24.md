# Native consistency repair — 2026-10-24

The implementation is in the active `main` checkout and remains uncommitted and
unpublished. This report distinguishes actual
game checks from managed fixtures and retains the failed intermediate runs.

The upgrade detects when the game objects no longer match the host's shared world,
then repairs them through the existing synchronization system. A received packet
or an old application number cannot by itself finish recovery or admission. The
host still decides combat, damage, ammunition and world changes; aircraft flight
remains owner-driven.

## Player-visible changes

- Ammunition, stores, belts, radar registration, damage and required aircraft parts
  are checked against actual native state. Missing owner aircraft can be rebuilt
  in the same life without another spawn grant, refill, death or score event.
- Confirmed weapon actions cannot be undone by an older aircraft budget. Completed
  input prefixes handle reordering, refusals and sealed gaps; return/rearm preserves
  sequence continuity. Repeated confirmations do not reset the retry deadline.
- An open rearm dialog keeps ownership of its aircraft. Old dialogs cannot act on
  another match, life or replacement. Damage history and weapon attribution survive
  reconstruction; a new genuine hit can still update them.
- Native map identities use original asset placement captured before flight starts.
  Floating-origin rounding no longer changes those identities. Missing required
  building components/models remain unverified until their dependencies return.
- Campaign values, scores, actors and terminal records have native readback.
  Destruction retains its real damage and last known location/coalition even when
  Unity has already removed the component. Cleanup retains the owned GameObject;
  losing a component is not treated as proof that its whole allocation is gone.
- Transient repairs remove abandoned roots, restore supported fields/controllers,
  and avoid replaying obsolete explosion effects. Sensor cleanup respects ownership.
  The HUD waits when required radar helpers are missing instead of dereferencing them.

This uses network revision **11**. All participating peers must update together.
No update catalog, commit, tag, push or published release is part of this work.

## Exact build and evidence

Game: TCA `0.18.2.1T`, native Assembly-CSharp SHA256
`5DA3CCAAF1E10502EED0812A20BBE255B2C8B2566672D79193661441A80D9D8B`.

Final candidate-13 TCAMP.dll SHA256:
`85EECBD0AC7186B93A0FA5ED2851202B2E29F6751F6B330C862E4DB957D73573`.

Evidence archive:
`C:/Users/Asser/.t3/archives/TinyCombatArenaMP/consistency-repair-2026-10-24`.
`final-verification.json` is the final machine-readable receipt; `evidence-index.json`
indexes completed runs, raw outcomes, TRX files and restoration hashes. Frozen
`candidate-*/source.zip`, manifests and build receipts identify every development cut.
The final source snapshot and installed-copy receipts are recorded separately there.

The immutable starting DLL was revision 10, SHA256
`9C21DC0D085DA6D8C0CEA9D20FBAD6C8AB81FDD935DC7E4A6D8208529E9E1427`.
Its source, binaries and the 3,109-file personal inventory were retained before work.

## Managed verification

The full suite includes the four large-cache storage tests. The final TRX,
`combined-results/consistency-combined-17.trx`, passes **1,345/1,345**, with zero
failures or skips, in **7.3375 minutes**. Its loaded TCAMP.dll hash matches the
frozen final candidate exactly. Earlier complete suites 10, 12, 13, 14 and 15 each passed
1,345 tests on their own recorded cuts. Core-only runs explicitly excluded all four
`ModCacheAccountingTests`; they are not presented as full-suite results.

Extracted-production fixtures additionally cover native boundaries that cannot run
inside ordinary NUnit: repair admission/factory continuity, actual damage capture,
input completion, terminal cleanup, rearm dialog lifetime, native ownership,
navigation preconditions and HUD guards. Their reports name the exact production
methods, test doubles and hashes. Counts overlap and must not be added to NUnit:

- `rearm-regression-r3/report.md`: stores 31, input 29, release 30, host-owner 95 and
  dialog 40 passing cases, with original counterexamples retained.
- `world-fixtures-final-r3/HANDOFF.md`: world 51, transient 43 and terminal 48 passing
  cases. Independent terminal review also exercised the real spawner extraction.
- `campaign-terminal-capture-r6/README.md`: 69 passing cases; candidate 09 had 19
  failing campaign cases, while all 40 retained player/explosion cases still passed.
- `owner-repair-receipt-r8/report.md` and `damage/current-04/rerun-verification.json`:
  83 damage cases and 249 cleanup cases passed, plus separately bounded native-IL
  and actual managed-warning checks. Attributed nonfatal damage is covered.
- `navigation-autonomy-r5/RESULTS.md`: 40 cases / 276 assertions passed. Repeated
  navigation shutdown changed from eight invalid native Stop calls to zero.
- `native-radar-hud-guard-r11/PARENT-ENTRYPOINTS.md`: 110 cases passed. Five simulated
  missing-helper NRE paths are prevented at the real parent method entrypoints;
  healthy paths and unrelated exception propagation remain tested.

These are managed/extracted-method results, not substitutes for Unity execution.
Aborted suite 03, the premature 90-second diagnostic timeout in suite 04, the old
fixture-contract failures in suite 05, and compiler/setup failures remain archived.
The large-cache fixture legitimately takes several minutes; no assertions were weakened.

## Native results and their exact cuts

All native runs used two real isolated game processes over local Direct UDP. They
were headless, FMOD NOSOUND from startup, and isolated from physical keyboard,
mouse and controller input. Native fault stimuli and any held physics are explicit
in each receipt. Status queries do not invoke repair adapters.

| Check | Actual result | Evidence/run |
| --- | --- | --- |
| Old confirmed gun action while aircraft budget is held | Client refilled to 512 while host had 511; the completed before run retained the failure | `consistency-aircraft-before-03` |
| Full aircraft matrix | All 26 gameplay cases passed: stores/ammo/belts/radar/damage, part/root reconstruction, four causal weapon cases, stale epoch/life and owner controls | `consistency-c10-aircraft-final-01`, candidate 10 `A9D5DFAF…` |
| Map identity | Historical float rehash reproduced 201 mismatches of 448; frozen anchors gave 448 matching identities and zero pending map views through repeated flights | `native-map-diagnosis-r2`, `consistency-aircraft-candidate-03/passive-map-captures.json` |
| Scores and crater state | Score totals, all 16 matrix elements, active range, extra slots, replacement pool, origin shift and real ring reuse passed | `consistency-c08-dogfight-scores-*`, `crater-*` |
| Building state/dependencies | HP/flags repaired; missing required component/model stayed pending, then verified the explicitly returned dependency at the same version | `consistency-c08-dogfight-building-*` |
| Campaign runtime and actors | Tickets/pilots, objectives, completion, target fields/dependencies, faction/binding/controller and damaged body/part reconstruction passed | `consistency-c08-campaign-*`; receipt-wait and controller reruns in `consistency-c09-*` |
| Transient component deletion | Old build recreated the component but left its original root; candidate cleaned the root and sustained correct state | `consistency-before-transient-component-01`, `consistency-c08-dogfight-transient-delete-component-01` |
| Transient lifetime/source/controller | Lifetime and source repair, expiry without recreation, and controller replacement with native motor timing checks passed | `consistency-c08-dogfight-transient-*`, `consistency-c09-transient-controller-01` |
| Late explosion | Real positive effect control; old delayed terminal allocated one extra effect, candidate allocated zero after delayed/duplicate replay | `consistency-before-transient-effect-01`, `consistency-c08-dogfight-transient-late-effect-01` |
| Real campaign death | Old native death retained HP100/Destroyed=false; corrected host and client retained the same signed HP **-9900**, Destroyed=true and Damage identity/version/content | `consistency-c09-terminal-01` failure; `consistency-c11-terminal-01` after |
| Terminal return/control | Same-session return and native catch-up passed; controls measured 37.01/37.11 seconds before return and 37.03/36.92 after | `consistency-c11-terminal-01`, candidate 11 `8CEC44EF…` |
| Component-only campaign loss | Original root cleanup and real return passed; both controls exceeded 36 native seconds on both peers | `consistency-c11-component-terminal-01` |
| Existing lifecycle regressions | Delayed destruction/stale replay, water reason, ejected-hull destruction, native rearm/queued choice and lost-grant return passed | `consistency-c11-owner-*`, `rearm-regression-01`, `respawn-return-01` |
| Final host repair | Open-dialog deferral, attributed nonfatal damage, same-life replacement, unchanged old Damage version/content, old radar removal and one fresh-hit/client update passed; runtime faults empty | `consistency-c13-host-attributed-01`, final DLL |

The final host control measured fuel burn **0.09009 kg**, within its measured-flow
allowance **0.12511 kg**. Life and epoch remained 1/1. The preserved Damage version
was 2; the subsequent real native hit advanced it to 3 and converged on the client.
Its completion proof was captured at the actual successful repair return. Later
host pose publication is not falsely stamped as another native application.

Earlier-cut checks are explicitly identified above. They were not silently relabeled
as final-DLL runs. The last changes after candidate 10 concern host repair receipts,
owned sensor retirement and HUD missing-helper guards; their focused final-DLL
native control and managed checks are retained separately.

## Logs, failed setups and limitations

Raw diagnostic gates remain failed when any warning/error is present. A gameplay
PASS is not a clean-log PASS. Both Unity and BepInEx logs were reviewed after
restoration, because shutdown errors can occur after the final runtime-fault poll.

Real problems found by that review were repaired and rechecked: invalid NavMesh
Stop calls during repeated repair, a destroyed Canvas dereference during campaign
teardown, and radar-dependent HUD dereferences while a native helper was missing.
The final host control has empty Host/Client runtime-fault dictionaries.

Null-graphics shader messages, standalone Steam initialization, Discord shutdown
messages, the unchanged F-16 Station12 content warning and zero-direction warnings
are retained with bounded explanations in the independent native-log reports.
The passive zero-velocity receipt records actual AIM120C5 FixedUpdate entries at
zero launch velocity; the verified native implementation calls LookRotation before
integrating velocity. Not every historical or Client rotation warning has that
causal receipt. No blanket clean log, rendered HUD or all-content claim is made.
The final independent review retains six unexplained active Client rotation
warnings and four historical ones. It also records one caught loadout-application
exception at station 2 that subsequently recovered to the correct native stores
and epoch. Their exact inter-frame causes are not established. The raw gate remains
FAIL; these are not silently converted to clean results.

Setup and observation errors were kept separate: null startup rosters; T04 arena ID
versus its display title; byte-array JSON representation; polling before a real
receipt, menu completion or host acknowledgement; the deliberately disabled-owner
fixture contradiction; and a real missile retiring during an unsuitable low-altitude
live audit. The reruns wait for actual bounded conditions. They do not stamp receipts,
extend projectile lifetimes or manually invoke adapters to obtain success.

Whole deleted static buildings have no proven reconstruction factory. Missing
components/models are diagnosable and cannot falsely complete admission; tests that
return a dependency do not establish automatic whole-building recreation. Natural
campaign aircraft were absent from the bounded T04 census, so that native terminal
case remains explicitly unsupported. Distance-loader content, every aircraft/map,
all transient variants, normal rendered/audio behavior, Internet/NAT/Steam sessions
and performance improvements are not established by these local checks.

## Review and restoration

Independent source reviews in `independent-review-r3`, `final-terminal-capture-review-r6`
and `final-damage-attribution-review-r9` record their exact cuts and closure evidence.
The final native-log review and HUD fixture retain remaining diagnostic limits.
No old authority path or Mod Sync folder-mirroring fallback was restored.

Every owned native run has a restoration receipt. The final personal-file comparison,
test-plugin removal, normal configuration restoration and installation in both
launcher copies are recorded in `final-verification.json`. Personal Mods, settings,
selections, Workshop state and existing managed caches are preserved. Installation
does not constitute publication.

Both Host and Client launcher copies were installed and independently hash-verified
against the exact final DLL above. The previous DLLs are retained under
`final-install-backups/`. All **3,109 personal files match**, with zero changed,
added or removed files. No Arena process remained; probe/isolation plugins and
temporary disabled-input files were absent. The final independent native-log
review is `final-native-cut-review-r12/review.md`; it found no remaining demonstrated
blocker to this bounded local installation, while retaining the diagnostic limits.

Two disposable temporary cache trees from aborted suites 03/04 were retained
because automatic approval review rejected their deletion with “blocked by policy.”
`owned-test-cache-cleanup-blocked.json` identifies those exact paths. This did not
prevent game-copy restoration or change the 3,109-file personal inventory.
