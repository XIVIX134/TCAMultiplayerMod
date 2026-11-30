# Performance measurement — 2026-10-24

The unchanged installed build was measured with one and two real local game processes. No production optimization, rebuild, commit or publication was performed. The achieved ceiling was **25 native AV8B aircraft in one host**, and a separate two-peer workload of **60 synthetic native bullet launches/s**, with **75–78 active bullets in 1 Hz samples**. These are scoped observations, not general capacity or rendered-FPS claims.

**Numerical measurements completed; raw whole-run diagnostic gates remain FAIL.** Client motion warnings, one campaign preparation warning and a campaign teardown exception are retained below. Original cache runtime metadata has a three-file restoration gap; personal files, configuration/plugins and managed content are verified separately.

## Exact build and environment

- Production TCAMP.dll SHA256: `85EECBD0AC7186B93A0FA5ED2851202B2E29F6751F6B330C862E4DB957D73573`; network revision **11**. Host and Client installed copies still match this hash.
- Native Assembly-CSharp SHA256: `5DA3CCAAF1E10502EED0812A20BBE255B2C8B2566672D79193661441A80D9D8B`, TCA `0.18.2.1T`.
- Intel i5-12400F, 6 cores / 12 logical processors; OS-visible physical RAM 17,011,904,512 bytes. The normal desktop remained active. No affinity, power, working-set trimming or desktop-process changes were made.
- Headless batch/Null graphics, startup FMOD NOSOUND, isolated keyboard/mouse/controller input. Native loop cap 60 Hz, timeScale 1; observed fixed step approximately 0.01 s. Held player motion and synthetic aircraft pose constraints are explicit workload restrictions.
- Matching empty game-mod profiles; stock AV8B. Dogfight: Air Superiority/Mixed belt; campaign: T04 Anti-Armor, Close Air Support/Armor Piercing. Loaded scene includes ActionIslandWIP. Personal mod selections were preserved.
- Archive: `C:/Users/Asser/.t3/archives/TinyCombatArenaMP/performance-measurement-2026-10-24`. Machine-readable results: `completed-measurements-final.json`, `grouped-final.json`, `final-verification.json`; exact inputs in `probe-cut-04` and `probe-cut-06` manifests.

## Measurement contract

Each reported repeated condition has three 60-second native windows. Loading and at least 30 seconds of initial settling were excluded; each aircraft tier also settled for 30 seconds after real native discovery. Full status/census commands and report serialization ran outside timed windows. Low-rate in-process samples were buffered at 1 Hz; the independent WinAPI sampler used 1 Hz and recorded its own read intervals.

CPU is cumulative process kernel+user CPU seconds divided by the actual mapped native interval. One core-equivalent means one fully occupied logical processor; normalized CPU divides by 12. A continuous external recorder starts before native arming and ends after freezing. Repeated request/ack timestamp brackets map each process’s Stopwatch clock to the external clock; CPU endpoints are interpolated, with per-window conservative bounds and clock/sample uncertainty retained. Memory summaries use only samples wholly inside the uncertainty-safe window. Working sets contain shared pages and must not be summed as unique physical consumption; private bytes are process commit.

Frame intervals are headless Update-entry intervals, not rendered FPS. Full mode retains exact nearest-rank frame quantiles; method quantiles use stated histogram bounds. NativeWorldReplication.Update and its nested UpdateNativeViews/ApplyAndVerify/TryApply timings are inclusive elapsed wall time and overlap: never sum them or call them total synchronization CPU. Packet handlers, other native scripts and physics lie outside those named scopes. NativeMatches does not exist in the pinned build and is explicitly unavailable. Boundary-crossing calls limit that timer’s coverage without discarding CPU/memory/network results.

UDP TX counts actual successful UdpClient.Send/Socket.SendTo return bytes at both production send call sites. RX counts buffers offered to the current transport receive queue before validation/admission, including rejected offers; it is not NIC ingress or processed-message throughput. Counts include transport/reliability headers, controls, ACKs, retries and fragments; they exclude IP/UDP/link headers. Socket success is not delivery proof. Sum outbound once when describing traffic, never TX+RX. Per-role windows have small recorded start skew.

## CPU, memory and headless latency

Full-observer results below are medians of three per-window results; parentheses give the CPU repetition range. Memory values are medians of per-window sampled medians. p99 is the median of each window’s p99, not a pooled percentile. Client rows include the production motion diagnostics described below.

| Workload | Role | CPU core-equivalents (range) | CPU / 12 logical CPUs | Working set MiB | Private MiB | Update interval p99 ms |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Quiet flight, 1 real peer | Host | 0.355 (0.346–0.356) | 2.96% | 667.0 | 767.2 | 17.77 |
| Quiet flight, 2 real peers | Host | 0.420 (0.399–0.456) | 3.50% | 674.2 | 763.6 | 18.03 |
| Quiet flight, 2 real peers | Client | 0.463 (0.414–0.481) | 3.86% | 679.9 | 761.8 | 17.64 |
| Campaign, 1 aircraft / generator off | Host | 0.492 (0.489–0.500) | 4.10% | 676.2 | 764.6 | 18.17 |
| Campaign, 9 aircraft / generator off | Host | 0.677 (0.664–0.813) | 5.64% | 346.2 | 781.0 | 18.95 |
| Campaign, 25 aircraft / generator off | Host | 0.794 (0.728–0.857) | 6.62% | 395.9 | 821.4 | 20.35 |
| Campaign, 25 aircraft + 8 launches/s | Host | 0.681 (0.679–0.714) | 5.68% | 397.8 | 821.9 | 20.18 |
| Campaign, 25 aircraft + 32 launches/s | Host | 0.715 (0.684–0.736) | 5.96% | 299.3 | 822.5 | 20.24 |
| Dogfight, 2 aircraft / generator off | Host | 0.414 (0.406–0.429) | 3.45% | 672.8 | 764.4 | 17.81 |
| Dogfight, 2 aircraft / generator off | Client | 0.444 (0.433–0.448) | 3.70% | 684.7 | 781.2 | 17.55 |
| Dogfight, 2 aircraft + 32 launches/s | Host | 0.500 (0.492–0.530) | 4.17% | 335.5 | 764.1 | 18.07 |
| Dogfight, 2 aircraft + 32 launches/s | Client | 0.452 (0.445–0.464) | 3.76% | 294.8 | 779.9 | 17.70 |
| Dogfight, 2 aircraft + 60 launches/s | Host | 0.508 (0.495–0.517) | 4.23% | 293.1 | 764.2 | 17.96 |
| Dogfight, 2 aircraft + 60 launches/s | Client | 0.446 (0.425–0.466) | 3.72% | 267.6 | 780.0 | 17.89 |

The campaign’s native ground AI continued fighting. For example, the 9-aircraft repetitions sampled 0–50 active native bullets despite the synthetic generator being off. Ground units were destroyed as the mission progressed. Later lower CPU readings therefore are not a projectile performance benefit or an isolated per-aircraft cost slope. Working sets also fell through normal OS memory management; no trimming was requested, and falling working set is not reduced private allocation.

## Actual synthetic workload and network usage

Synthetic aircraft used the native factory and ordinary campaign discovery/publication. Their native pilot/system updates remained active; a test postfix held separated positions at altitude and a reported 180 m/s velocity. They are not additional connected players or ordinary free flight. Actual expected entity IDs, live native bodies/target bindings and 1 Hz scene counts were retained.

Projectiles used finite direct native Bullet2Manager.FireBullet calls in an elevated upward lane, with native lifetime never extended and no ammo/cursor writes. Campaign used the current AP round (native/effective TTL **1.9/1.9 s**); dogfight used the current HE round (native/effective TTL **1.3/1.3 s**). The Mixed belt was not cycled by these direct launches. These cover native bullet simulation/publication/replication, not real-gun trigger/ammunition endurance, recoil/casing work, or dense impacts/explosions. First-use ramp preceded arming; these remain finite scheduled-load windows, not an asserted fully stationary combat benchmark.

| Two-peer dogfight request | Role | Sampled active native bullets | TX payload KiB/s | RX offered KiB/s | TX datagrams/s | RX offered datagrams/s |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 0/s | Host | 0–0 | 33.89 | 7.31 | 115.0 | 67.5 |
| 0/s | Client | 0–0 | 7.31 | 33.89 | 67.6 | 115.0 |
| 8/s | Host | 10–11 | 37.18 | 7.66 | 141.6 | 91.7 |
| 8/s | Client | 10–11 | 7.66 | 37.21 | 91.7 | 141.8 |
| 32/s | Host | 41–42 | 51.69 | 8.73 | 238.4 | 164.0 |
| 32/s | Client | 40–42 | 8.73 | 51.71 | 164.0 | 238.5 |
| 60/s | Host | 76–78 | 69.37 | 9.98 | 354.3 | 249.1 |
| 60/s | Client | 75–77 | 9.98 | 69.39 | 249.1 | 354.4 |

Birth/publication endpoint deltas matched in every measured generator trial. The 8/s trials recorded 480/480; 32/s recorded about 1,920; 60/s recorded 3,600–3,602 between passive bracketing endpoints. The latter endpoints sit just outside the exact 60-second window, so the extra boundary births/skew remain explicit rather than claiming every counter is exactly in-window. Actual rates are approximately 8, 32 and 60/s. The earlier estimate of 114 concurrent dogfight bullets was not achieved: the observed native HE lifetime was 1.3 s, giving sampled occupancy up to 78. One-host campaign 8/s and 32/s used approximately 15 and 60–61 active bullets with 25 aircraft. These 1 Hz ranges are sampled occupancy, not exact continuous maxima.

## Native work and memory observations

| Two-peer dogfight load | Role | Native checks/s | NWR.Update elapsed ms/s | Nested UpdateNativeViews ms/s | Managed heap estimate MiB |
| --- | --- | ---: | ---: | ---: | ---: |
| 0/s | Host | 0.0 | 6.34 | 1.17 | 65.5 |
| 0/s | Client | 543.4 | 9.81 | 9.38 | 65.1 |
| 32/s | Host | 0.0 | 8.43 | 1.90 | 69.0 |
| 32/s | Client | 625.8 | 11.98 | 11.58 | 67.3 |
| 60/s | Host | 0.0 | 9.44 | 2.13 | 70.0 |
| 60/s | Client | 640.4 | 12.48 | 12.09 | 68.9 |

The host is authoritative and does not run the client replica audit loop; its zero NativeChecks is not zero synchronization work. The client recorded **4 mismatch and 4 repair completions** in the first 60/s full window, with valid monotonic counters. No deliberate fault was injected and the affected object kinds/cause were not traced. Do not infer zero desync, fault-recovery latency or overall network correctness from these measurements. Native pending/backlog, counts and method coverage remain in each raw report.

GC.GetTotalMemory(false) is a managed-heap estimate, not allocation rate or native memory. Mono generation counters were identical/aliased in the observations; they must not be summed as distinct collections or interpreted as pause durations. The two-peer full trials recorded roughly 12–19 such collection-count increments per minute. Short heap/private-memory movement does not establish a leak.

## Observer controls

| Matched condition | Role | Off median cores | Full median cores | Full − off cores |
| --- | --- | ---: | ---: | ---: |
| Quiet, 1 peer | Host | 0.353 | 0.355 | +0.002 |
| Quiet, 2 peers | Host | 0.423 | 0.420 | -0.003 |
| Quiet, 2 peers | Client | 0.434 | 0.463 | +0.029 |
| 25 aircraft + 32/s | Host | 0.707 | 0.715 | +0.008 |
| 2 peers + 60/s | Host | 0.465 | 0.508 | +0.043 |
| 2 peers + 60/s | Client | 0.423 | 0.446 | +0.023 |

Each cell has three repetitions. Quiet order was off/full/full/off/full/off; loaded order was off then full for each repetition. Differences often overlap repetition ranges, endpoint uncertainty and changing background activity. The high-rate control’s positive median differences are retained, not subtracted as a universal correction. Full figures are instrumented costs; no performance win or fixed observer overhead is established. Partial observer self-times are recorded separately and overlap parent method timings. Existing production diagnostics and the same isolation/held-motion tools remained active in both modes.

## Diagnostics, exclusions and restoration

- There are **68 numerically valid role-windows / 46 wall windows** in the final dataset. Two role-windows come from the single completed two-peer campaign baseline; that condition lacks three repetitions and is excluded from the repeated comparison tables. Failed, partial and provisional pilots remain archived and are not relabeled final.
- Two-peer client intervals contain production REMOTE motion diagnostics. The warning condition includes rolling receive sample rate below 45 Hz; timed messages report roughly 37–44 Hz while configured state send rate is 60. This is a warning-selected sample, not a complete delivered-rate series. Recorded zero held-pose errors/dropped-old/dropped-invalid counters do not establish flight quality or packet-loss absence. CPU/network costs include these diagnostics; the rows remain in overall results but are not warning-free. Queue coalescing is a hypothesis, not a demonstrated cause.
- Each configure operation logs one Harmony warning for the deliberately unavailable NativeMatches timer, before calibration/arming. It is retained and causally separated from the timed interval. Startup shader/standalone Steam/Discord diagnostics and lobby/route/restoration messages remain in full files. No blanket clean-log claim is made.
- `performance-1p-campaign-02/Host/unity.log:995` has an unexplained zero-vector rotation warning, byte73982 in the recorded 8→24 preparation/warm-up gap. A teardown-tail NRE at lines1093–1097 is in FalconMapCamera.DestroyArrows/OnDisable, byte80182 after all measured log spans. Its exact cause was not established. Empty runtime_faults did not clear the full logs. **Raw whole-run gates remain FAIL.**
- The 3 GiB available-memory floor stopped the first two-peer quiet setup and the second two-peer campaign baseline. The latter retained one valid baseline, then restored; its 8/24-aircraft tiers were unattempted. A later quiet retry was permitted only after observed headroom improved. Three peers were not forced, and multiplayer aircraft scaling cannot be inferred from the one-host sweep.
- All owned native runs have ended/restored. No Arena processes or probe/isolation/disabled-mouse artifacts remain. Both installed Host/Client production hashes are unchanged85EE. The unused Observer copy was not updated.
- **3,109 personal files, 18 protected plugin/config files, 157 production source files and 3,097 managed cache payload files match their before hashes.** No cache files were added or removed:3182 before/after. Exactly three isolated runtime metadata files changed before prospective byte backups existed: Host/Client ModSync activation.json and Client SessionRecovery last-session.bin. Exact original bytes were unavailable despite bounded backup search; they are **not byte-restored**. Later runs’ prospective metadata backups/restoration hashes passed, with their narrower capture scope stated. No cache-wide equality is claimed.

## Evidence and repeatability

Run commands, per-role PID/start/path/isolation receipts, raw1Hz process series, mapped clock brackets, each native report, faults, full Unity/BepInEx logs and restore receipts are under `release/sync-overhaul/runs/<run>` (C: archive junction). Main completed runs:

| Run | Retained outcome |
| --- | --- |
| performance-1p-quiet-04 | 3 off +3 full, single peer |
| performance-2p-quiet-02 | 3 off +3 full, two peers |
| performance-1p-campaign-02 | 18 windows:0/8/24 synthetic tiers and8/32/s; matched loaded controls |
| performance-2p-projectiles-01 | 15 windows:0/8/32/60/s; two peers and matched60/s controls |
| performance-2p-campaign-01 | One baseline window, later resource abort; not a repeated condition |

`MeasurePerformance.ps1` owns Run/Restore in finally. Example stock campaign command:

```powershell
pwsh -NoProfile -File tools/TCAMP.RuntimeProbe/MeasurePerformance.ps1 -Run NEW-NAME -Peers 1 -Campaign -Scenario load -Populations "0,8,24" -Rates "8,32" -Repeats 3 -Seconds 60
```

For the two-peer dogfight projectile series, omit `-Campaign`, use `-Peers 2 -Populations "0" -Rates "8,32,60"`. Do not share game copies/command directories or reuse a run name. The exact probe DLL used for accepted trials is `0722B9C9508F76191E14A9DF7BB8CEEEA96E1866A54183180A04E2BBC2B833FF`. Tool cut06 adds prospective metadata protection and the zero-synthetic projectile driver path; the measurement probe itself is unchanged from cut04.

Measurement arithmetic/lifecycle/validity tests:128/128 passed (window-tests-r2/run-12; run10 is the independently reviewed cut04 receipt). Initial observer accounting/IL tests:69 assertions, with their exact earlier source boundaries retained. Real native Harmony integration was checked in the pilots and accepted runs. The original production full suite was not rerun because production did not change.

Retained setup/diagnostic evidence includes insufficient-memory launches, a launcher start-delay error, the provisional cut02 alignment pilot, cut03 cap-observation ordering rejection, and a prospective metadata-wrapper path-variable error before any game launch. Original before/failure receipts remain. See `final-verification.json` and `evidence-index.json` for hashes and scope.

Rendered/audio quality, ordinary free-flight behavior, heavy impact/explosion scenes, every aircraft/mod/munition type, WAN/NAT/Steam sessions, long-term memory leakage and higher player counts were not established. No source optimization or general capacity guarantee follows from these measurements.
