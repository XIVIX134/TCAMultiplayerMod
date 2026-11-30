# Code review round 4 — 2026-10-28

Four independent read-only reviewers each covered one quarter of the plugin
source (about 55,000 lines): networking and delivery (with a Mod Sync/updater
sub-review), native world adapters/motion/patches, session/game flow/UI, and
wiring/legacy combat/campaign/scoring. Every finding below was re-checked
against the code before it was fixed. Repairs stay inside the unified system.
The review fixes changed no wire format; the later connection-flooding fix adds
a Direct UDP handshake step and advances the network revision to `/12`.

The starting tree built byte-identically to the installed Host/Client DLL
`657F88D5E0951138FF563EEF43BFAC8F688DF6BCB81D355048434A6E42EEB52D` and passed
1,345/1,345 tests. Nothing was committed, installed or published.

The old code paths (`src/Combat`) were checked for live authority: once the
world system exists, none of them applies damage, kills, ammunition or
explosions on a client, and no hit is applied twice through them.

## Fixed

| Pri | Problem | Repair | Regression check |
| --- | --- | --- | --- |
| P0/P1 | A malformed 6-byte `SessionHello` threw `FormatException` before router isolation: Steam hosts ended the session, Direct UDP hosts aborted every frame | Both session decoders reject it; admission dispatch is isolated | `MalformedStringLengthInAdmissionFrames_IsRejectedWithoutThrowing` |
| P1 | Late campaign joiner on the briefing for 180 s lost the granted life and could never sortie | A join at `Enter` is complete; disconnect still retires unused grants | `BriefingWaitPastJoinTimeout_KeepsGrantedLife_AndAllowsSortie` |
| P1 | Host froze a firing player after a ≥0.7 s pose gap: shot republication refreshed the anti-teleport window | Travel bound is measured from the last accepted pose | `PoseTravelIsBoundedFromLastAcceptedPose_…` |
| P1 | Host's interpolated replica of a remote player applied its own terrain/scrape/wing contact damage on top of owner-reported damage | Native contact handlers on remote replicas add no host damage; owner `EnvironmentalHit`, critical-damage and death paths are unchanged | Build only; needs native contact test |
| P1 | Distance-loaded structures published by the host but never loaded on a client faulted the client after 30 s and blocked mid-mission entry | Pristine unknown records verify; damaged ones defer until the object loads; deferred map content does not block entry | World fixture: before 51/1 fail → after 52/52 |
| P1 | Mods loaded before a catalog-approved late gameplay start were never recognized, so nobody could start or join | Adopt the completed native load after patches install | Build only; needs updater-path native check |
| P2 | Timed-fuze (flak) bursts never appeared on clients | An expiry event for a bullet this peer presented plays once | Transient fixture: before 44/1 fail → after 45/45 |
| P2 | Ejection of the last flyer with an empty pilot pool never failed the mission | Ejection runs the same all-players-down check | Build only |
| P2 | Client deaths ignored a mission's `PlayerTicketCost` (T02 charged clients but not the host) | Native ticket damage treats current remote players as players | Build only; IL inlining of `IsPlayer` not natively verified |
| P2 | Host local-aircraft repair could publish the host as a campaign AI unit | `MP_Local_` aircraft are excluded from AI capture | Build only |
| P2 | Corrupt `last-session.bin` disabled the mod on every launch | `FormatException` reads as no ticket | `MalformedStringLengthAfterValidMagic_DoesNotThrow` |
| P2 | Windows PowerShell nested `failed.json` on a second rollback, breaking update checks permanently | Enumerate explicitly; damaged records no longer throw | Two `ModUpdaterTests` (actual helper) |
| P2 | Reliable de-duplication scanned 65,536 entries per packet once full | Ring bitmap with identical window semantics | Window/wrap/jump tests; 400k packets bounded |
| P2 | A stalled first clock exchange could bias the host clock ~0.75 s and reject all weapon inputs for ~15 s | Faster exchanges replace the seed; slow outliers ignored | `FirstClockExchangeDuringHostStall_…` |
| P2 | One failing coverage publisher stopped all host world delivery | Logged (rate-limited), kept queued; delivery continues | Existing coverage tests |
| P3 | Small Mod Sync offers could skip validation | Validate unless already validated off-thread | Existing suite |
| P3 | Radar adopted a campaign AI aircraft (and scanned the scene) while the player had none | No scene fallback when the spawn manager owns the aircraft | Build only |
| P3 | Spectate/mission-failed shortcut dismissed the host's RETRY/RETURN buttons; a failed loadout selector blocked respawn | Shortcut needs a respawn action; selector always releases its gate | Build only |

The world fixture had stopped compiling after an earlier production change
(`Behaviour.isActiveAndEnabled` missing from its double); the double was updated.

## Follow-up fixes requested after the review

**Island Tour removed from co-op.** Prelude's T01 is the only base-game mission
whose goals are "the player" taking off and landing, which the native runtime
credits only to the host's aircraft. The co-op catalog and selection resolution
now omit it; Attrition, Capturing and Anti-Armor remain.

**Remote motion.** An offline model of `ComputeRenderTime` (60 Hz sender, 30 ms
latency, 50 Hz physics) showed the integral winding up across a stall and the
burst after it. Its input is now limited to ±0.12 s per second, so sustained
sender-rate mismatches are still learned while transients are not:

| Case | Rate before | Rate after | Normal-delay overshoot before → after |
| --- | --- | --- | --- |
| 0.6 s stall | 0.83–1.04 | 0.88–1.04 | −0.043 → −0.041 s |
| 1.0 s stall | 0.70–1.13 | 0.86–1.05 | −0.068 → −0.047 s |
| 1.5 s stall | 0.60–1.36 | 0.85–1.23 | −0.25 → −0.12 s |
| 2 % / 20 % sender drift, jitter | unchanged learned rate | unchanged | — |

Player aircraft records now have their own 8-per-frame native application
budget ahead of the shared changed queue, so many moving campaign vehicles no
longer delay remote player poses. Remote presentation uses `Time.fixedTimeAsDouble`
and double local times, so physics steps stay exactly 20 ms after hours of uptime.
Owner pose timestamps remain float on the wire (see Open).

**Direct UDP connection flooding (network revision `/12`).** A tokenized CONNECT
first receives a 25-byte stateless challenge: an HMAC of the sender's address,
port, attempt token and a 10 s bucket under a secret chosen when hosting starts.
Only a CONNECT returning that cookie can reserve a wire, so forged source
addresses cannot fill the lobby. A full lobby still answers "full". One address
may hold at most two wires not yet admitted by the session layer; further joiners
behind the same router enter on their one-second retry. Challenges and refusals
are limited to 8 per address and 256 in total per second, and a challenge is
smaller than any CONNECT it answers. Tokenless legacy CONNECTs are refused with an
update message and can no longer re-ACK, downgrade or keep alive a connected
V2 player; CONNECTs no longer refresh liveness by address alone. Steam
networking is unchanged.

**Dead code cleanup.** A Roslyn reference scan of the plugin project (production
and test references counted separately; Harmony patches, Unity messages,
overrides and interface implementations excluded) found 140 unreferenced
members. After checking each name against the runtime probe's reflection use,
fixture member extraction and string-based reflection, about 2,900 lines were
removed in two passes (the second catching code orphaned by the first):
`MissileSyncSystem`, `BombSyncSystem` and `RemoteMunitionSpawner` (never
constructed), `ITransportFactory`, the compile-only `ApiVerification`, and unused
helpers, properties, constants and write-only reflection caches.

Kept on purpose:
- the BepInEx entry point and the reflection-started `GameplayBootstrap.Begin`;
- members the runtime probe uses (`GetCumulativeOffset`,
  `PrepareNextCampaignMission`, `NativeObjectCount`);
- test-only observability hooks and legacy codecs that byte-compatibility tests pin;
- the persisted `ModJoinIntent.Host` field;
- constructor-injected but unread dependencies, whose signatures many tests use.

After cleanup the build has zero warnings and the DLL shrinks from 1,119,744 to
1,078,272 bytes (`DEE914C28A756E1F385273EC7FADBA3D7612E169915004E300355ED96C86BFFA`,
not installed). The runtime probe still builds, the managed suite passes
1,371/1,371, and all 12 standalone fixtures that read the edited files pass.
Three fixture doubles were updated for production members added before this
cleanup: `Behaviour.isActiveAndEnabled` (world and terminal-campaign fixtures) and
`FixtureApplication.Pending` (input-coverage fixture).

**Replaced legacy systems (removed at the user's request).** Every session
creates the world system and switches the old combat systems to world authority
in the same setup call, so their pre-world branches could never run. Removed:

- `GunSyncSystem`, `DamageSyncSystem` (with `LocalPartDestructionTracker`,
  `DamageAttributionPolicy` and the application event-ID sequencer/dedup cache),
  and `HostPacketRelay`, whose 17 relayed packet types were all disabled.
- From `ExplosionSyncSystem`: local explosion, crater, building-destruction and
  final-VFX broadcasts and receivers, plus the two explosion-scope patches only
  they read. It now only presents host-published ejections.
- From `CollisionSyncManager`: collision packet broadcast and receipt (the host
  still detects and applies collisions; the world replicates the damage).
- The `_worldAuthority` flag and its non-world branches in radar; the legacy
  damage-forwarding and remote-gun-firing delegates in `DamagePatch` and
  `FireControlPatch`.
- Old aircraft-state, aircraft-changed, end-sortie and runway-rearm packets in
  `Plugin.cs`; the client campaign entity-state and runtime-snapshot packet
  paths; packet-silence replica expiry (`TryExpire`/`IsStale`); and client score
  mutation from kill notifications (`UseWorldScoreSnapshots` is now implicit).
- The 12 legacy packet codecs and packet structs those paths used, plus the
  tests that only exercised them (5 files and about 50 methods). Client score
  tests now assert that notifications update the kill feed but never totals.
- The old kill/death confirmation receivers in `ScoreTracker`; host score events
  already drive the same kill feed and HUD events. Their 16 tests were removed,
  and the team-kill duplicate test now uses the host death-report path. One test
  covered a state only the removed receiver could create (a recorded death newer
  than the player's current life), so it was removed; the guard itself stays.
- Leftovers: unused fields of the missile launch/flight snapshots, two
  `PacketWriter` accessors, and empty section banners in the serializer, packet
  definitions and serializer tests.

Campaign objective, ticket and strategic-target event packets stay: they still
drive on-screen banners. `PacketType` values stay as reserved wire IDs. The
legacy Mod Sync codecs stay because `tests/Legacy` reference material uses them.

## Open — not changed in this round

- **Co-op "player" takeoff/landing objectives** count only the host's aircraft. At the user's request, Prelude's Island Tour (T01), the only base-game mission built on them, is no longer offered in co-op; mod missions with such goals (e.g. Operation Scramble) remain.
- **Unsigned update catalog** (TLS only). Needs a release signing key.
- **Mod Sync imports all loaded personal content into the capped cache**; large personal sets can block verification.
- **Retired-token traffic** gets no reply, so a client whose single DISCONNECT was lost waits for its timeout.
- **Owner pose timestamps** are float on the wire; after hours of game uptime they round to ~1–2 ms (≈0.25 m at 250 m/s). Removing that needs a wire-format change.
- **Performance:** `FireBullet` repair checks before ownership; inventory requests objects merely in flight; shared retransmit budget order.
- **Smaller:** synthetic and physical mid-air collisions may both apply; legacy campaign event packets still briefly set client state; previous mission time-of-day on early clients; failed respawn spawn leaves InGame without aircraft; campaign spawn fallback ignores faction; lobby menu rebuilds each second for a waiting client; Unicode quotes in install paths break helpers; repeated hello/offer churn.

## Verification

- Release build: zero warnings/errors. Review-fix candidate (not installed):
  `2ADFBDF415FB683BEBD241C387AFB8571E213FFB94AA561259860217C40C68C7`.
  With the follow-up fixes (revision `/12`, not installed):
  `91B4AC3024922BDA3D61BAE9181CACF8639580C300611B104E760F455AE78269`.
- Managed suite: **1,371 passed, zero failed/skipped**. The review-fix cut passed
  1,356; the follow-ups add catalog, motion, scheduling and connection-challenge
  tests. Four Direct UDP tests that required hosts to admit tokenless legacy
  clients now assert the refusal instead.
- The new clock test fails on the old logic (0.48 s error after 3 s) and passes after.
  The stall test fails on the unlimited integral (minimum rate 0.70 at 1.0 s) and
  passes after.
- Standalone fixtures: bullet clock 46/46; transient 45/45 (old code 44/1);
  world 52/52 (old map adapter 51/1).
- After the replaced-legacy removal (not installed): 1,011,712 bytes,
  `E851DEC1B6D7D92996E72DAFF4BEC86E2904D612CF45E1FC8C1C22ACB0119DE4`. Managed
  suite **1,250 passed, zero failed/skipped**; the drop from 1,371 is the removed
  legacy-only tests. All 19 standalone fixtures that read the edited files pass.
  Six needed fixture updates: two serializer/packet extraction markers, a
  two-argument replica-order call, and doubles for remote-contact members added in
  this review round. One Direct UDP test assumed which two of three simultaneous
  joiners win the address's slots; it now accepts either order (5/5 repeat runs).
  The runtime probe builds, and no edited file changed its line-ending style.
- Host/Client copies still contain the unchanged `657F88D5…EB52D` DLL.

## Limits

Managed tests, extracted-production fixtures and builds only. No native game
session was run for these changes, and the new DLL was not installed into the
Host/Client copies. Contact damage, ticket cost, mission-failure, late-start
Mod Sync and UI fixes need native confirmation. The motion changes are verified by
managed tests and an offline model, not by an in-game motion trace. The connection
challenge is verified over real localhost UDP sockets, not across the Internet;
Internet/Steam behavior remains untested.
