# Consistency follow-up â€” 2026-10-25

Camera cleanup and the reproduced bullet-expiry repair are verified. The final DLL passed the complete managed suite and a 12-minute scripted native session, and is installed in both Host and Client copies. Final evidence acceptance retains the diagnostic and coverage limits below.

Evidence is retained under `C:/Users/Asser/.t3/archives/TinyCombatArenaMP/consistency-followup-2026-10-25`. Native run folders remain under `release/sync-overhaul/runs/`, through the existing C: archive junction. Failed runs and earlier source cuts remain intact.

The starting Host/Client DLL was `85EECBD0AC7186B93A0FA5ED2851202B2E29F6751F6B330C862E4DB957D73573`, network revision 11. Today's original source, binaries, configuration and runtime metadata bytes were captured before preparation. All 157 production files matched the performance task's final source. Today's metadata baseline does not reconstruct the three unavailable original metadata files from yesterday's task.

## Map-camera cleanup

The exact native `FalconMapCamera.DestroyArrows` retained managed references to arrow components whose Unity objects had already been destroyed. Accessing an arrow's `gameObject` then threw before later entries and dictionary clearing completed. The patch guards only that arrow dereference/destruction pair, preserves native enumeration and clearing, and allows unrelated exceptions to propagate.

Native testing also established two possible shutdown orders. In the baseline run, the camera callback preceded gameplay disposal. In candidate 02, gameplay removed its patches first, and the later camera callback threw again. The final guard therefore has one dedicated process-lifetime Harmony owner, installed after compatibility gating. All other gameplay disposal and patch removal remain unchanged. The guard retains only Harmony/method metadata, with no session, world, native-root or network references.

| Native control | Exact DLL | Observed result |
| --- | --- | --- |
| `followup-before-camera-01` | `85EECâ€¦73573` | Healthy cleanup clears four entries. Retiring an arrow root or only its component reproduces the NRE and leaves four entries. Shutdown also reproduces it. |
| `followup-camera-c02-01` | `CE471â€¦3A72` | All in-session controls pass. Actual shutdown removes the gameplay guard before `OnDisable`, which throws and leaves four entries. |
| `followup-camera-c03-late-02` | `EEA8Aâ€¦7076` | All four in-session controls clear the dictionary and retire all 16 observed arrow roots. Controlled early gameplay disposal during actual process exit is followed by Unity's real `OnDisable`; the dedicated guard remains installed and clears four entries to zero without an exception. |

The final row deliberately controls disposal ordering. It is native execution, not a claim that every natural shutdown chooses that order. Its lifecycle receipt records `Application.quitting` at event 31, actual gameplay disposal at 33â€“34, Unity `OnDisable` at 36, and `DestroyArrows` at 37â€“38. Full logs and the earlier reversed-order failure are retained. The original historical operation that first destroyed the arrows is not inferred.

The reviewed camera candidate is:

```text
TCAMP.dll
EEA8A36B3140A390DD36065C0F5BE0337E60622B9A6BA0C6472A6F4122237076

NativeMapCameraCleanupPatch.cs
ADEBF9865C03B725F9CC17B413AAE88B4E6BB6B160141808C46E22BD7DB74DF1

Plugin.cs
048B6718643E65D8F01EFCE6F61B2FB4AFB367E2E608C0ECC3873678F7561454
```

`managed-02/followup-managed-02.trx` passes 1,345/1,345 tests against that exact DLL. The separate camera fixture passes 254 checks, including preserved baseline failures, exact native-IL replays, real Harmony ownership/idempotence and unrelated-exception controls. Those managed boundaries do not replace the native shutdown receipt. The independent review is `map-lifetime-review-r1/handoff.md`.

## Bullet expiry and movement accounting

The historical four projectile-test object IDs remain unassigned. A new exact-baseline reproduction, `followup-before-repairs-01`, captured 365 distinct bullet mismatch/repair events with intact ownership and data. Client stepping had accumulated a local age past the 1.3-second lifespan, while the audit's cached host-clock age was slightly younger. The audit therefore recreated an expired slot. There were 730 callsite marks but 365 actual repairs. Exact timed-window event starts were 94/174/40 in the three 60/s trials; endpoint counters were 94/175/40, including one event in the end-read skew. Another 57 events began outside the exact windows.

The fix stores the accepted state's timestamp in the existing bullet body and uses the same monotonic host-clock age calculation for stepping and application. Prediction and untracked native stepping retain their prior delta-time behavior. Lifespan values, audit checks and authority rules are unchanged; no tolerance or separate ledger was added.

Candidate 04, `657F88D5E0951138FF563EEF43BFAC8F688DF6BCB81D355048434A6E42EEB52D`, completed the matching quiet/8/32/60/60/60 native sequence with zero unexpected mismatches or repairs. Both genuine-corruption controls pass: client-root deactivation and a client-only lifespan change from 10 to 15 seconds. Ordinary audits restored the same record/version, with the host and canonical lifetime remaining the stock 10 seconds; stable native readback and normal terminal cleanup followed. These separate controls launch a native stock `105mm NATO` round in a sky lane and do not represent player-gun ammunition capacity. The focused extracted-code fixture passes 46/46 against current source versus 22 passes/24 failing assertions before; the existing transient fixture passes 43/43 unchanged assertions.

Motion tracing records actual owner captures, canonical versions, pending-record replacement, encoding/send attempts, decoded acceptance, native-view replacement and actual interpolation insertions. It also reads the native body after the existing interpolation application. Decoder timing is not socket arrival timing; send attempts are not successful socket returns. Exact per-owner pose keys and window-boundary work are required before assigning any sample loss.

The first complete retained trace (`followup-before-trace-03`) observed 30 Hz host capture and 60 Hz client capture. Its original driver incorrectly rejected five declared observer limitations; the original failure and complete arrays remain intact. A separate assessment reconciles the keys without rewriting that run.

In candidate 04's later held trace, both owners actually captured at about 60.08 Hz and the client inserted remote poses at 50.14 Hz. Within the predeclared common source-time interior, 3,464 host-owner poses split into 384 superseded before encoding and 3,080 encoded/decoded/accepted poses. Of those 3,080, the client superseded 186 before interpolation and inserted 2,894. There is no unexplained interior pose. Full-window and excluded boundary keys are retained separately.

All 30 observed quality evaluations per role selected 60 Hz, with zero reliable pending packets, zero retries/drops and roughly 17 ms RTT. This does not prove the proposed inventory/downshift hypothesis. The measured reduction in this run comes from latest-record coalescing in the existing host send queue and client native-view queue. It does not justify bypassing the shared system or claiming a historical packet-loss diagnosis.

## Longer native session

`followup-c04-moving-02` completed **725.241 wall seconds** of scripted movement, six 60-second performance windows per peer and three paired motion traces. The owners followed native Rigidbody trajectories at approximately 180 game-world units/s with turns; the probe never assigned remote truth. Native gun bursts consumed 213 Host rounds and 210 Client rounds across the client's two lives, with three native weapon releases per role. This was finite native firing, not the earlier synthetic projectile generator.

Runway rearm preserved life 1 and advanced the Host's epoch to 2 after native Resume. The living client reconnect preserved peer 2, life 1, epoch 1, HP500, 184 gun rounds and scores, with native verification. A later controlled authoritative hit produced one client death and one host kill; respawn received life 2 and verified its native aircraft. Both peers returned to their lobbies afterward.

Across the **three trace intervals only**, all **36,058 interpolation returns** used `Interpolate`; the other five modes had zero calls. This is not whole-session mode coverage. There were **3,425 sampled body/return pairs**, 9.4986% of those calls. Their position difference was p95 **0.000943**, maximum **0.001074** game-world units; maximum rotation difference was **0.0000173 degrees**, and sampled velocity differences were zero. These compare the body after application with the existing returned interpolation sample, not current owner position or rendered motion.

The separate source comparison uses actual captured owner poses at the presentation's source timestamp, retaining scope/life/stream identities. It covers 3,409 of 3,425 samples against captured/canonical history; emitted/decoded endpoints cover 1,705 client samples. The host's direct WorldInput encoding was not observed and is not fabricated. Source-reference position maxima include **0.023827** game-world units, with codec quantization and bracket-model effects left unsplit.

Coverage remains bounded: 16 captured-source queries lie outside the saved range; 18 retained-buffer queries lack usable neighbors; two buffer gaps of **0.150009 s** and **0.100006 s** exceed the predeclared 0.10 s limit and remain excluded. No analytic intent fills a missing reference. Float32 reconstruction in the offline analyzer was corrected and tested before final results; first-pass evidence remains preserved. The detailed per-role/stream distributions, exact keys and 17-test analysis receipt are in `motion-key-accounting-r2/moving-flight/c04-moving-02/`.

These checks establish this scripted native trajectory and sampled application behavior. They do not establish human-flight handling, inter-correction physics, rendering/audio quality or Internet behavior. No motion rate-policy change was made merely to increase counts.

## Verification, restoration and limits

All **12 native attempts** are restored, including exact current metadata bytes. The pre-install inventory matched **3,109 personal files, 3,182 managed-cache files and all 25 protected files**; at that cut both installed DLLs were restored to original85EE, the unused Observer was unchanged, and no test plugins remained. Runs used headless graphics, startup FMOD NOSOUND and physical-input isolation. The longer run's minimum sampled available memory was **3.491 GiB** against the unchanged 3 GiB floor.

The final C04 DLL above is byte-identical to the DLL tested by `managed-03/followup-managed-03.trx`: **1,345 passed, zero failures/skips**. Other receipts include the 254-check camera fixture, 46-case bullet fixture, 43-case existing transient regression, 128 performance-accounting tests, 73 driver tests, observer fixtures and 17 offline movement-analysis tests. Their counts have different boundaries and are not added into a single native-test total. Independent source reviews cover the exact camera and bullet deltas.

Failed/partial runs remain labeled: resource-floor aborts, a campaign setup race, rearm wait-before-Resume ordering, missing alignment-header/export and declared-limit acceptance defects. Tool corrections retain identical before/after assertions where applicable. Earlier camera/production cuts are not relabeled as tests of the final DLL.

**The raw whole-run diagnostic gate remains FAIL.** Full Unity/BepInEx logs retain shader/standalone Steam diagnostics, setup/route/probe warnings, motion diagnostics and Discord shutdown output. One unstacked zero-vector warning occurs at moving02 Client Unity line717/byte54245 in the reconnect gap, outside the measured/traced intervals; its cause remains unknown. Immediate rotation-jump headlines occur inside broad performance-log brackets but outside the detailed trace brackets. Their presence in those broad brackets does not establish whether they fell inside the armed measurement interval, nor that they were harmless. Empty runtime-fault dictionaries do not clear these files. See `log-adjudication.md` and `full-log-findings.json`; the historical campaign warning and original four untraced repairs are not retrospectively attributed.

No commits, staging, tags, pushes or publication were performed. The assessed pre-install report, cut, index and installer are preserved under `final/`; installation does not replace those receipts.

## Local installation â€” 2026-10-25

After bounded final evidence acceptance, `InstallVerified-v2.ps1` staged and hash-verified both DLLs, then replaced them atomically. Its seven retained filesystem failure tests cover rollback after a committed rename and preservation of unexpected external content. Original installed DLL bytes are retained in `final-install-backups-v2/`.

Both installed-copy SHA256 values are exactly:

```text
Host:   657F88D5E0951138FF563EEF43BFAC8F688DF6BCB81D355048434A6E42EEB52D
Client: 657F88D5E0951138FF563EEF43BFAC8F688DF6BCB81D355048434A6E42EEB52D
```

`verification-postinstall-01/receipt.json` confirms only those two intended DLL changes among 25 protected files. All 3,109 personal files and 3,182 managed-cache files, including today's original runtime metadata, remain byte-identical. The unused Observer DLL remains `651EF8D3D9D591BA6C051B231FA88532B6907B8541E6FBA395DB784F886DDA2F`. No Arena processes, test plugins, disabled-input artifacts or installer stage files remain. See the separate `installation-v2.json`, `process-and-stage-final.json` and `final-verification.json` receipts.
