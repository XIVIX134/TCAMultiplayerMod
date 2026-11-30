# Code reviews and repairs — round 3, 2026-10-24

Three independent GPT-6.1 Sol xhigh reviews inspected the pre-update comparison,
all overhaul changes, and the current codebase. Their frozen source capture has
320 files, each hash-verified; the release comparison inventory also records
deleted baseline paths. The released baseline is
`6fe8063d303e93c9130cbe0b49129ebb02f9f12e`, not main's HEAD.

The reviews, follow-up investigation and native verification established eight
defects. All are repaired through the existing unified architecture. The candidate
remains `1.0.0-T`, now **network revision 9**. Every peer must update; revision 8
does not have the new host-to-client data/rejection scoping. Nothing is published
or committed.

## Findings and resolutions

| Priority | Finding | Repair and verification |
| --- | --- | --- |
| P1 | A newer roster arriving before Respawned made the actual grant look stale, leaving the owner stuck | Existing session/life bookkeeping records and consumes the exact scoped permission once; terminal/dead lives invalidate it. Frozen native run remained Respawning with zero callbacks; repaired run spawns once and rejects duplicates and replay after death. |
| P1 | Disconnect after respawn approval but before the first pose reserved an alive life with no aircraft | Host respawn allocation restores the existing AwaitingFirstAircraft marker. Disconnect retires the unused life; native return retains logical peer 2, abandons life 2 and grants life 3 with no extra death/score charge. |
| P2 | Old host UDP data/ACKs could poison a new connection's reliable stream | Per-recipient V2 tokens and confirmed-handshake/protocol checks run before reliability. Actual UDP reproduction changed stale ingress/ACK from 1/1 and failed admission to 0/0 and successful admission; stale ACK no longer clears a fresh Hello. |
| P2 | An old or unrelated UDP rejection could tear down a new attempt/session | Revision 9 adds scoped type 0x08 rejection: current token, expected endpoint, pending handshake only. Real full/version rejects replayed before/after ACK no longer disconnect the replacement. Legacy type 0x07 remains a host response to legacy CONNECT, never an accepted V2 refusal. |
| Conditional P2 | Manual connection settings and Steam browser comparison used compiled game identity on additionally catalog-approved builds | Preserve the runtime identity supplied by PluginRunner; browser validation uses that same identity. Four unchanged settings tests fail against frozen CFDF and pass after; four browser decision cases pass. The additionally approved game identity is synthetic test data, not a claim of native compatibility with another game build. |
| P2 | Campaign credit disappeared after the shooter's native aircraft was destroyed/replaced | CampaignKillTracker uses the existing retained canonical target/owner mapping with current scope/membership and friendly/AI checks. Actual native destroyed-source fatal callbacks changed enemy credit from 0 to 1; friendly credit remains 0 and canonical totals converge. |
| P2 | Ordinary rearm failed to update the next-spawn default | Validate against the active canonical aircraft; update future defaults only when they still follow the old active choice. Observe the same canonical change on clients. Native menu rearm updates host and owner to Ranged Anti-Tank, the next life uses it, and a separately queued F4E/Strike choice is preserved. |
| P2 | After ordinary lobby return, the host silently rejected client aircraft/loadout changes | The reserved-aircraft guard now requires an active host gameplay phase. Native follow-up exposed this older defect; the exact unchanged scenario now passes. Actual-handler before tests fail for both aircraft/loadout, with 165 focused cases passing after. |

The initial raw SelectedAircraft rearm suspicion was **masked by an existing
temporary-selection wrapper** and is not counted as a separate defect. The real
rearm issue was the unconditional restoration of the old future default.

## Evidence and builds

Archive root:
`C:/Users/Asser/.t3/archives/TinyCombatArenaMP/code-reviews-2026-10-24-r3`.

- Frozen DLL: `cfdf2ce93c4438693de2546562bac45db96ec600612186b64cdf4d5d6156e7ae`.
- Final DLL: `321e62f53a74ffec8c87b6de034f1ca08c23dc03535797e0975d0957e49f799f`.
- Required game DLL: `5da3ccaaf1e10502eed0812a20bbe255b2c8b2566672d79193661441a80d9d8b`.

Review reports are `reviews/regression-review.md`, `changes-review.md` and
`codebase-review.md`, with their coverage inventories. Independent follow-ups are
`final-integration-review.md` and `final-delta-review.md`. Their cutoffs are explicit:
the original open rejection finding was fixed and re-reviewed; the later one-line
host phase guard has focused and native before/after evidence separately.

`evidence/review-r3-core-final.trx` records **1,224 passed, zero failures/skips**.
This run excludes only the unchanged large-cache fixture already verified in the
preceding repair rounds. Isolated subtask totals overlap the combined suite and
must not be added to it. Final Release builds have zero warnings/errors.

Native evidence under `release/sync-overhaul/runs`:

- `review-r3-campaign-before-02` / `review-r3-campaign-final`: retained destroyed
  native source, real Damageable fatal callbacks, enemy/friendly credit and
  canonical totals. This uses a controlled native impact, not physical projectile flight.
- `review-r3-rearm-before-02` / `review-r3-rearm-final`: real runway eligibility,
  native selector and Resume button, host/owner defaults, refill and next-life
  consumption, plus separate queued-choice preservation.
- `review-r3-reorder-before` / `review-r3-reorder-final`: original host Respawned
  application frame held after ACK, later roster delivered first, exact original
  and duplicate replay, native spawn and stale replay after a subsequent death.
- `review-r3-lost-grant-before` / `review-r3-lost-grant-final`: lost application
  grant, no first pose, actual disconnect/private-proof return and a fresh life.
- `review-r3-wire-final`: three peers, two fault rounds, then a 45-second complete
  outage/rejoin. 10,424 datagrams dropped, 820 duplicated and 5,634 reordered;
  zero proxy socket errors, state convergence and final native cleanup pass.
- `review-r3-mod-sync-final`: nonempty profile transfer over revision 9,
  1,048,971 first-transfer bytes, zero additional bytes on repeat preparation and
  restart/rejoin, and nine normal loaded mods restored afterward.

The first campaign fixture checked too early: T04's enemy groups are produced
after 5–20 native seconds. The corrected fixture waits for actual eligible enemy
and friendly entities without changing coalitions or time. The first rearm
fixture waited for authoritative stores before Resume submitted the request;
its corrected order keeps all final assertions after native dialog completion.
Those setup failures are retained. The later persistent host/client lobby
selection mismatch was reproduced as a real guard defect and fixed, rather than
being dismissed as a timing issue.

## Ownership and limits

Native tests remain headless, silent from startup and isolated from physical
input. Test copies are restored through recorded path/PID/start-time ownership.
A normally launched Host/Client pair temporarily locked the files during final
restoration. The user closed those sessions; only the owned test process was
stopped by the agent. Their current aircraft/loadout/airfield selections were
archived and preserved while temporary test settings were restored. The run's
dedicated Unity/probe evidence remains separate from the concurrent normal logs.

All completed runs have restoration receipts and all owned test processes stopped.
Temporary probe/isolation plugins are absent. The final personal inventory has
3,109 matching files and no additions/removals; the concurrent normal sessions'
latest BepInEx aircraft/loadout/airfield choices were separately retained.
The exact final DLL is installed and hash-verified in both launcher copies.
An experimental, unapproved local package and final source/verification receipts
are retained in the r3 archive. The removed menu buttons remain removed.

The source is uncommitted. No release/tag/catalog approval or publication was
performed. Tests do not establish two-account Steam/WAN interoperability,
rendered presentation, arbitrary third-party mod compatibility or long-session
performance. Native packet-hold scenarios are application ordering checks after
ACK, distinct from the actual UDP loss/reordering proxy run.
