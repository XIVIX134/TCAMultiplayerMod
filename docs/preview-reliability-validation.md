# Preview reliability validation - 2026-10-20

Historical validation of the `/3` baseline before the sync overhaul. See
[sync-overhaul-validation.md](sync-overhaul-validation.md) for the current `/4`
candidate, subsequent fixes and measured before/after comparisons.

Base: `6fe8063d303e93c9130cbe0b49129ebb02f9f12e`, TCA Testing
`0.18.2.1T`, Steam build `25143682`. Changes remain uncommitted in
`fix/preview-udp-receive`. Original Preview and root WIP source checkouts were not edited.
Network revision is `0.4.2-preview/3`; every peer must use the updated candidate.
This is a development candidate, not a competitive-readiness certification.

## Automated checks

**538 passed, zero failures, zero skipped** after the runtime fix. `git diff --check` passes.

```powershell
dotnet test tests/TCAMP.Tests.csproj -c Release --no-restore --verbosity minimal --logger 'trx;LogFileName=preview-runtime-fixes.trx' --results-directory release/test-results
```

Local evidence: `release/preview-runtime-suite.log`,
`release/test-results/preview-runtime-fixes.trx`.
An earlier 536-test run also passed in a fresh test output directory.

Coverage includes actual Windows loopback transport recovery/retry, welcome
validation/timeouts, reordered match controls, router cleanup, Steam frame-size
fragmentation, approved mod installation/restart gating, wire-version rejection,
campaign lifetime/sequence recovery, aircraft identity selection, cache
invalidation and cosmetic turret cadence. Campaign lifetime tests cover the
shared state logic; Unity spawning is covered separately below.

## Actual gameplay

Played two dedicated game copies as host and client. Candidate 02 DLL SHA256:
`096DC92FFC94D2E198580C5FC07D1543FC599119CDC9A37795230EFB38A1D571`.
Both game-reference DLLs matched the required Preview hash. The primary Steam
installation was not changed.

| Check | Observed result |
| --- | --- |
| Campaign join/start | Both peers joined, passed compatibility, loaded Anti-Armor and entered sorties. Each spawned the other player's AV8B. |
| Flight and gun | Host took off and climbed above 7,000 ft in candidate 01. Client logged matching remote gun start/stop events. |
| Campaign interruption | In candidate 02, a localhost UDP proxy dropped 1,350 datagrams over 6.5 seconds. Session stayed connected; all 27 then-existing vehicle replicas spawned again with their original IDs when traffic resumed. |
| Rearm | Host changed from Close Air Support to Strike through the native runway menu. Client applied Strike. A second same-loadout rearm also refreshed the remote clone. This checked the callbacks and clone loadout application, not a fully expended ammunition cycle. |
| Second sortie | Host ended its sortie and spawned again; client received respawn and life 2, then recreated the host aircraft. |
| Reconnect grace | A 12.5-second outage produced the stopped-responding warning, then recovery without losing the session. |
| Full timeout/rejoin | A 44.5-second outage exceeded timeout plus grace. Client returned to the multiplayer menu with Host timed out. Joining again through Direct Connect succeeded as peer 3. |
| Dogfight after rejoin | Both peers entered FFA after the campaign. Host's terrain death was scored on both peers and host respawned. The crash was not a controlled combat kill. |
| Missile and bomb | Host released AIM82B and Mk83 through native controls. Client runtime logs confirmed creation of both remote weapons. No targeted hit/kill or seeker correctness claim. |
| Teardown | Campaign and dogfight returns ended with both peers in their lobbies, FlightGame absent, and zero remote aircraft. |

No TCAMP errors, exceptions, gun-safety-refresh failures or turret-drive failures
were found in the archived candidate 02 BepInEx logs. This does not imply every
runtime path was exercised.

## Additional defect found and fixed in-game

Candidate 01 host log lines 1368-1375 showed lobby teardown removing peer 2's
plane, then late AircraftState packets immediately recreating it. The host
continued reporting HostingLobby with remotes=1 and FlightGame absent.

The shared RemoteAircraftManager now accepts state only during Spawning, InGame
or Respawning, for both roles. Plugin's old host-only bypass was removed while
sender validation was retained. Two regression cases verify delayed packets
cannot recreate replicas after lobby return. Candidate 02 passed two actual
returns with remotes=0 on both peers.

## Evidence and remaining limits

Local artifacts: `release/live-validation/candidate-01-notes.txt`, both candidates'
Host/Client BepInEx and Unity logs, `candidate-02-results.json`, `proxy-events.log`,
and `screenshots/` (rearm, second sortie, missile and bomb release). The original
review artifacts were not modified.

Test conditions: both instances ran on the same PC, over Direct UDP/localhost.
A separate TCAMouseFlight plugin was present. Game mod-file comparison was
disabled for these controlled runs; the existing client content warnings about
missing Mod.json files and a duplicate definition persisted. Nothing was deleted
to hide those warnings. These were not clean-install or content-compatibility tests.

Still unvalidated: real Internet/NAT/Steam-account sessions, targeted PvP damage
and kills, SAM radar/launcher correctness, fully expended rearm, larger player
counts, all maps/content, and repeatable before/after frame-time benchmarks.
Native asynchronous scene-load cancellation remains a review concern: match IDs
protect completion messages but do not themselves cancel an outstanding load.
Logs also show different host-life counters on a newly rejoined client after a
campaign-to-dogfight transition; scoring and respawn worked in this run, but that
counter agreement deserves a focused follow-up before a release claim.

Both owned game processes and the localhost proxy were stopped. Original
plugin DLLs, TCAMP configs and mod load orders in the two test copies were
restored and hash-verified. Shared Settings/Profiles/Persistence were unchanged
from the snapshot taken immediately before candidate testing; earlier baseline
backups remain available. Candidate build and evidence remain in this worktree.
