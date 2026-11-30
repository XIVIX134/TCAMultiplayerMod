# Owner aircraft destruction — 2026-10-24

The reported F-16 failure was reproduced with the user's normal aircraft mods:
the host completed native destruction, while the client's original aircraft
remained intact at **630 HP**, with no native destruction callback. The client
had already entered Respawning and both peers had the correct score. A passing
death/respawn assertion therefore did not prove that the aircraft exploded.

The frozen before DLL is
`321e62f53a74ffec8c87b6de034f1ca08c23dc03535797e0975d0957e49f799f`.
The reproduction is `release/sync-overhaul/runs/owner-destruction-before-03`.

## Repair

- Capture the verified native primary destruction synchronously, before the
  GameObject disappears and before death-notification deduplication. Publish
  through the existing canonical Damage record and reliable world channel.
- Retain the current dead life's actor and damage records until its replacement
  or membership removal. A five-second removal could previously overtake the
  terminal damage and make repair impossible. Retention remains bounded to one
  current actor/damage pair per retained player.
- Apply late terminal damage to the existing same-life local husk, including
  when score/death arrived before the first accepted actor record. Native object
  references have their own host-issued match/life identities; notifying another
  loss cannot relabel an older husk as a newer aircraft.
- Preserve critical damage, ejection, native replica repair, and the normal
  SpawnManager/RespawnManager flow. Missing objects and life end alone do not
  count as proof that an aircraft exploded.

An independent follow-up found that the observer could also process both the old
final VFX instruction and the newly guaranteed terminal damage. This was reproduced
on intermediate DLL `3fe3f5226585d3d03692d454134a66a2b0365360a34968582c68fc5e5135f980`:
the host raised one native destruction event; the observer raised **two in the
same frame**. Evidence: `owner-destruction-after-host-victim-02`.

The final repair carries the native explosion reason in the existing Damage
payload and uses canonical lethal damage for final destruction on every peer.
The old VFX route remains only for the existing ejection presentation in world
mode. This payload change requires **network revision 10** on every peer.

## Verification receipts

Evidence root:
`C:/Users/Asser/.t3/archives/TinyCombatArenaMP/user-play-2026-10-24-113814`.

- `native-destruction-contract/`: exact game assembly and 20 native IL contract
  assertions, including event ordering and the distinction between HP assignment,
  critical loss, ejection and final native destruction.
- `terminal-capture/`: matched isolated capture fixture before 9 pass / 14 fail,
  after 23 pass / 0 fail. Native boundaries are explicitly doubled in this fixture.
- `terminal-lifetime-tests.md`: 25 focused tests, 175 including relevant existing
  regressions, with real world-channel repair and lifecycle bookkeeping.
- `combined-results/owner-destruction-core.trx`: intermediate revision-9 combined
  suite, 1,249 passed, no failures/skips. Four unchanged large-cache cases excluded.
- `canonical-presentation/`: final isolated adapter/presentation fixture **40/40**
  passed, including the original 23 capture cases. Native reason assignment is
  checked before a sibling's mirrored lethal damage. The final source review
  `final-canonical-delta-review.md` found no remaining concrete defects.
- `combined-results/owner-destruction-final-core-02.trx`: final revision-10 suite,
  **1,258 passed**, no failures/skips; the same four unchanged large-cache cases
  excluded. Final DLL SHA256:
  `9c21dc0d085da6d8c0cea9d20fbad6c8ab81fdd935dc7e4a6d8208529e9e1427`.
- Intermediate native owner checks passed immediate impact, delayed delivery,
  missing actor birth, inventory repair after suppression, critical burn and
  ejection. The observer duplicate was retained as a failed assertion and repaired.

All **nine final native scenarios passed** on that exact DLL:
`owner-destruction-final-{host-victim,owner-water,immediate,delayed,missing-birth,repair,critical,ejection,ejected-hit}-02`.
They verify one native final destruction on owner and observer, air/water reason
propagation, damage delayed beyond five seconds, death before the first accepted
actor, inventory repair after suppression, critical burn, normal ejection, and
later destruction of an ejected hull without an extra pilot death. Duplicate and
stale terminal frames leave a new respawn intact. Every run has a restoration receipt.

The final log scan found four native zero-direction camera messages in each
ejection control. The exact frozen before DLL reproduced the same four messages
in `owner-destruction-before-ejection-control`. These are retained as an unchanged
native warning in this held-aircraft scenario; the explosion/life assertions pass.
No new null-reference/missing-reference exceptions, duplicate Rigidbody errors or
BepInEx error entries were found in the nine final runs. This is not a claim that
every Unity log line is clean or that rendered ejection-camera behavior was verified.

The initial two reproducer setup failures selected
an aircraft absent from an empty profile; the actual F-16 belongs to the user's
normal mods. A later missing-birth driver initially assumed a non-null roster
before admission. The first reason-selection probe used a read-only native
property; the corrected probe uses the verified native field. These setup failures
remain archived and are not gameplay passes.

Native scenarios use real native damage callbacks under startup audio/input/
graphics isolation, including a controlled impact and retained original aircraft
references. They do not claim physical projectile-flight, rendered presentation,
Steam/WAN or performance verification. Packet holds occur after transport ACK;
they test application loss/reordering and repair, not raw UDP loss.

Source changes remain uncommitted and unpublished. Final restoration, personal-file
comparison, installation hashes and the source snapshot are recorded in the
archive's `final-verification.json`. Both launcher copies use the same verified
DLL. All 3,109 personal files match, with no additions or removals.
