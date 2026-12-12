# Mod Sync and modding API 2 validation

12 December 2026 · TCAMP v1.1.0-T candidate · Network revision 14 · Tiny Combat Arena 0.18.2.1T

All players need the same TCAMP build. The measurements below used development builds before the release version was assigned. The [modding guide](modding-api.md) and [Flight Goals example](../examples/FlightGoals/FlightGoals.cs) target the new API.

## Transfer speed

Direct IP improved most at 100 ms round-trip latency. Simulated Steam improved most on the faster links. The two slower Steam links showed little change. **End-to-end transfers still fall short of the physical link rate.** This measurement includes request setup, cache writes and profile verification. It excludes initial discovery, manual approval, restart and native loading.

Each row uses the median of three runs per build. Rates are in decimal Mbps, times in seconds and round-trip latency in milliseconds. The final column shows the spread of the three new rates.

| Simulation | Link Mbps | RTT ms | Before Mbps | After Mbps | Before s | After s | After range Mbps |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Direct IP | 100 | 100 | 18.23 | 70.53 | 14.725 | 3.806 | 69.58–70.94 |
| Direct IP | 100 | 20 | 41.93 | 86.26 | 6.402 | 3.112 | 85.41–86.45 |
| Steam | 20 | 100 | 19.16 | 19.21 | 14.009 | 13.975 | 19.19–19.22 |
| Steam | 100 | 100 | 83.52 | 83.55 | 3.214 | 3.213 | 83.34–83.83 |
| Steam | 300 | 100 | 133.09 | 183.99 | 2.017 | 1.459 | 106.56–192.01 |
| Steam | 500 | 100 | 137.17 | 221.85 | 1.957 | 1.210 | 213.21–236.72 |
| Steam | 500 | 20 | 235.26 | 288.33 | 1.141 | 0.931 | 279.33–292.73 |

Both builds transferred the same 32 MiB of seeded random content plus a 47-byte manifest, with real compression decisions, disk writes, hashes and profile verification at a simulated 60 updates per second paced against a stopwatch. All 42 comparison transfers verified successfully with zero application retransmissions. The comparison used the saved revision 13 candidate and the staged revision 14 build.

The Direct IP test schedules each direction separately with 28 bytes of IP and UDP overhead per datagram. The Steam test exercises the real application queue over a fixed-rate stand-in. Its timing was corrected before measuring both builds so idle time cannot earn upload credit. The simulation excludes the actual Steam rate estimator, routing, relay limits and Internet congestion. The initial exploratory results used the old timing model and are superseded by this table.

Small files, storage load and scheduling have a visible effect. One new 300 Mbps run was slower than the previous build. A separate run of the opt-in benchmark during other testing also measured 134.89 Mbps on the 500 Mbps, 20 ms case. These observations describe local tests only. Live Steam and Internet performance remain unverified.

## What changed

- Steam has separate rate and queue targets per connection. Each new physical connection starts fresh. The application adjusts the queue according to measured delivery, latency and link quality. The configured upper rate is 64 MiB/s and the transfer queue target is at most 12 MiB per connection.
- Direct IP grows its send window as fragments are acknowledged, shrinks it when latency rises or delivery stalls, and reserves room for other traffic. Consecutive chunks can share a request. Late start messages cannot supersede a newer operation or restart a cancelled transfer.
- Reading, compression, decompression and cache verification run on workers. The lobby displays the rate of completed content and an estimate of the remaining download time. Compression can make this rate higher than the wire rate.
- Typed values reuse the host's versioned property store. Channels validate the declared scope and the authenticated peer. Aircraft actions require the original session, match, player, life and loadout identity. Read-only snapshots come from replicated world records.
- Custom rules share one host selector. Objectives use match-scoped progress and report completion on the host. Official scoring uses the existing score tracker.

## Verification

- The main suite passed 1,383 tests. A focused 60-test run also passed after the idle-credit correction to the simulated Steam link. The example and native probe compiled without warnings.
- Two headless local copies verified the host's typed value, client loadout-scoped message, refusal of unauthorized client changes, same-life repair and one finite reserve spend. API station counts matched native counts on both peers.
- Mod Sync prepared 1,049,082 missing bytes. Repeating preparation and rejoining each transferred zero mod-content bytes. The normal nine-mod setup returned after the check.
- Joining during flight, reconnecting with new joins disabled and the group return to lobby passed. The returning player kept their identity, life, damage and ammunition.
- A first native run timed out during startup. The rerun waited for both probes to become ready. After every run, all 4,423 inventoried files matched the original hashes. Game checks used silent, input-isolated copies. The regular installation was untouched.
- The headless checks did not cover the visual appearance of the menu.

To repeat the benchmark, run the explicit test separately on an idle machine. The standard suite has no wall-clock speed threshold.

```powershell
dotnet test tests/TCAMP.Tests.csproj -c Release --filter "FullyQualifiedName~ModSyncThroughputTests" --logger "console;verbosity=normal"
```

Local evidence is under `artifacts/unreleased-review-20261212`. The comparison CSVs are in `speed/strictbefore` and `speed/strictafter` and their numbered repeats. Native runs are `api3`, `mods2` and `join2`. The staged DLLs and their SHA-256 hashes are in `v2-package`.
