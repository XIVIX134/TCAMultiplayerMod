# Native regression tools

Mod Sync verification adds `prepare_mod_profiles.ps1` and `mod_sync_scenario.py`.
The preparation helper runs with Windows PowerShell against the built local DLL,
creates only managed-cache fixtures in the owned Host/Client copies, and emits
activation tokens. Pass them to `Run.ps1 -ModActivation <host-token>
-ClientModActivation <client-token>`. The scenario checks cold transfer, warm
cache reuse, real restart/rejoin, native loaded content and return to normal.
It updates `processes.json` when the owned client restarts; always restore the run
in a `finally` block. Before cleanup after an interrupted restart, reconcile the
recorded PID with the exact isolated executable and launch time. Do not stop a
process from the ordinary game installation.

`mod_api_scenario.py` uses two headless peers with `-HoldAircraft` and matching
empty profiles from `prepare_mod_profiles.ps1 -EmptyAll`. Run it with the probe run
directory as its argument. It checks a typed host value, a client message scoped to
the current loadout, host-only damage, same-life HP repair, a single reserve spend,
matching API snapshots and native counts on both peers, and refusal of a second spend.
It uses only the public API for these changes. Restore the run in a finally block.

Archive personal Mods and ModLoadOrder hashes before these tests and compare them
afterwards. Only remove cache directories proven absent before the task. Native
game startup can create shared default settings; compare the shared-storage
snapshot and preserve user changes before restoring test-created defaults.

These are development tools for isolated copies of TCA Testing `0.18.2.1T`
(Steam build `25143682`). Do not package the probe or isolation patcher with the mod.
The DLL hash check rejects other game assemblies. Python uses only its standard
library; the C# projects use the local `libs/` references.

The current launcher uses this machine's dedicated copies at
`Z:\TinyCombatArenaMP\TinyCombatArena[Host]`, `TinyCombatArena[Client]`, and
`release/sync-overhaul/game-observer` under main. Historical evidence and the observer
copy are stored on C: through the `release/sync-overhaul` junction. Adjust those
paths and the shared game-storage path in `Run.ps1` for another machine.
Never point them at the primary game installation. No concurrent run may share
these copies or their command directories.

From `Z:/TinyCombatArenaMP` on `main`:

```powershell
dotnet build src/TCAMP.csproj -c Release
dotnet build tools/TCAMP.RuntimeProbe/TCAMP.RuntimeProbe.csproj -c Release
dotnet build tools/TCAMP.TestIsolation.Verify/TCAMP.TestIsolation.Verify.csproj -c Release
& tools/TCAMP.RuntimeProbe/Run.ps1 -Run my-campaign -BuildDll src/bin/Release/net472/TCAMP.dll -Peers 3 -Campaign -HoldAircraft
try {
    python -X utf8 tools/TCAMP.RuntimeProbe/campaign_scenario.py release/sync-overhaul/runs/my-campaign --start
    if ($LASTEXITCODE) { throw 'Campaign regression failed' }
} finally {
    & tools/TCAMP.RuntimeProbe/Restore.ps1 -Run my-campaign
}
```

`Run.ps1` defaults to headless. Before startup, the separate preloader forces
FMOD NOSOUND, disables hardware input reads/callbacks and incompatible draw calls.
The launcher verifies the patches offline, uses hidden batch/no-graphics mode,
and disables the separate mouse-flight plugin in the test copies. The probe
checks preloader receipts and reports actual FMOD output/graphics mode in every
status snapshot. A failed isolation patch terminates the test process.

The test probe is inert without `--tcamp-probe`. Commands are local JSON files,
executed on Unity's main thread. It provides controlled native actions, scene/UI
queries, physical pose setup for shots, and deliberate replica loss. It does not
listen on a network port. `probe.py` archives each command and response. Held
aircraft tests exercise native combat/state, not normal flight inputs or feel.

Always inspect each process's `unity.log` as well as `runtime_faults` and the
BepInEx log. Some engine diagnostics (including duplicate Rigidbody creation and
zero-vector LookRotation) bypass `Application.logMessageReceived`; an empty probe
fault dictionary alone does not establish a clean run. `-ManualStartup` omits
live-test autostart/transport overrides while retaining all startup isolation,
allowing the actual menu connection handlers to be checked with saved defaults.

Use a new run name each time; evidence directories cannot be reused for launches.
For dogfight scenarios omit `-Campaign`:

`-ClientAddress` and `-ObserverAddress` select the host address used by each
client (default `127.0.0.1`). This allows a single host listening on all interfaces
to be tested through its Ethernet and tunnel addresses in the same run. The port
options remain independent. These options do not change the machine's routes.

| Script | Peers | Initial state |
| --- | --- | --- |
| `state_scenarios.py` | 2 | Lobby; records the same actions on `/3` and `/4` for comparison |
| `three_peer_scenarios.py` | 3 | Lobby; state/weapon repair |
| `host_recovery_scenario.py` | 3 | Lobby; host replica deletion |
| `radar_projectile_scenario.py` | 3 | Lobby or flight; returns to lobby and starts a fresh flight |
| `transition_scenario.py` | 3 | Lobby or flight; cancellation, restart, rejoin |
| `munition_scenario.py` | 3 | Established session; starts Strike loadout |
| `critical_life_scenario.py` | 2 | Established session; critical death/ejection |
| `campaign_scenario.py --start` | 3 | Lobby launched with `-Campaign` |

All take `release/sync-overhaul/runs/<name>` as their first argument. The outage
and mixed-network scenarios also use `udp_fault_proxy.py`; consult its `--help`
and the scripts' arguments. Suppressing packet dispatch inside the probe is
distinct from dropping real UDP datagrams in that proxy.

`Restore.ps1` exits only recorded matching executable/PID pairs, preserves logs,
restores and verifies the original plugin/config, and removes test plugins. It
is safe to call again for an already restored run. After an interruption, restore
the unfinished run before launching another. Shared game storage is backed up
but not blindly overwritten; compare its hashes and preserve user changes before
restoring any test-generated files. `state_scenarios.py` records outcomes without
asserting that an old build passes; the validation report compares those snapshots.

## Session overhaul scenarios

`session_flow_scenario.py` checks late dogfight entry and preserved living-player
recovery with two copies. `session_campaign_scenario.py` checks late campaign
state and next-mission/replay flow with two copies launched with `-Campaign`.
`session_three_peer_scenario.py` checks cancellation during deliberately suppressed
world delivery, retry, and recovery of a vulnerable reserved aircraft while two
other pilots remain in flight. They use production lobby APIs and native actions.

Use `prepare_mod_profiles.ps1 -EmptyAll` through Windows PowerShell to select
identical empty isolated profiles for session tests. Add `-IncludeObserver` for
three peers and pass the resulting observer token through `Run.ps1
-ObserverModActivation`. Always use a fresh evidence directory. Native loaded-mod
verification remains enabled; do not bypass it to make a session test pass.
The ordinary `mod_sync_scenario.py` separately covers content transfer and real
process restart/rejoin. Run `Restore.ps1` after each scenario, including failures.

## Local adverse-network testing

`testing_pass_scenario.py <run> <proxy-directory> --rounds 6 --dwell 45` uses
`udp_fault_proxy.py` on ports 17844/17845 with the host on 17843. Start the proxy
before `Run.ps1 -ClientPort 17844 -ObserverPort 17845`. The scenario checks repeated
missions under actual UDP loss, jitter, duplication/reordering, replica repair,
stopped gun fire, returning pilots and a complete transport timeout. Stop the
owned proxy and restore the run in a `finally` block. The script's native metrics
are diagnostic samples, not rendered-performance or memory-leak benchmarks.

`testing_crash_scenario.py <run> --address <host-address>` starts from a three-peer
lobby. `RestartOwnedPeer.ps1` deliberately stops only the recorded isolated observer
(after checking path, PID, start time, zero window handle and isolation DLL hash),
then restarts it with a fresh empty-profile activation. It updates `processes.json`
so restoration owns the replacement PID. Use `--expect-capacity-rejection` to
verify the corrected full-lobby error during the old connection's grace period.
For the later authenticated-replacement fix, use `--max-recovery-seconds 20`
instead: it requires restoration within that total crash/restart/loading budget
and rejects any full-lobby refusal. Keep the former option for reproducing the
older build's behavior; the two checks describe different expected outcomes.
The profile helper supports `-OnlyRole Observer` for this restart; no other live
peer's profile is modified. Launcher output goes to files: inherited Windows pipe
handles can otherwise keep a captured subprocess output stream open indefinitely.

New run receipts include `StartedUtc`. Restoration refuses a reused PID with a
different start time. After an interrupted older run, reconcile ownership before
restoring; retain partial evidence and never describe it as a completed soak.

`Run.ps1` now chooses Direct IP through `--tca-live-transport=DirectIP` and keeps
the saved transport preference unchanged. `live_launch_scenario.py <run>` checks
two real peers reaching a verified normal-mod lobby even when both saved settings
are Steam. Its `--expect-bind-failure` mode checks restored native menu buttons
after deliberately reserving the host UDP port before a one-peer launch. These
checks still require the same startup audio/input/graphics isolation and restoration.

## AI-Agentic In-Game Test Suite (`RunSuite.ps1`)

For automated AI-agent development and regression checking across real headless
game instances, use `RunSuite.ps1` (powered by `agent_suite/`):

```powershell
# Run the entire 4-scenario edge-case suite in one command (emits suite-summary.json + suite-diagnosis.md):
& tools/TCAMP.RuntimeProbe/RunSuite.ps1 -Scenario all -Peers 2 -Run agent-full-suite-01
# Run one scenario and capture an offscreen side-by-side MP4 video (still hidden, silent, input-isolated):
& tools/TCAMP.RuntimeProbe/RunSuite.ps1 -Scenario formation_sync -Peers 2 -Run agent-formation-sync-01 -CaptureVideo
# Compare against a prior baseline summary and skip rebuild when unchanged:
& tools/TCAMP.RuntimeProbe/RunSuite.ps1 -Scenario formation_sync -Peers 2 -Run agent-formation-sync-02 -NoBuild -Baseline artifacts/agent-suite-runs/agent-formation-sync-01/agent-summary.json
```

**Available scenarios:**
- `formation_sync` — 30 m wingtip nose-to-nose sync across straight cruise, `+4°/s` turn, `-12°/s` (3.2G) sharp break reversal, 1,000 m Floating Origin crossings, 180 ms WAN + 5% loss, and 3 s UDP blackout recovery.
- `maneuver_stress` — Steep 3D climbs/dives (`±55 m/s` vertical), `90 ↔ 230 m/s` afterburner surge & airbrake decel, extreme 260 ms RTT / 10% loss WAN, asymmetric 60 vs 15 FPS throttling, and Mach 1.2 (`400 m/s`) head-on crossing CPA.
- `dogfight_combat` — Native 25 mm gun bursts & bullet/HP parity, WAN flares/chaff/missile release + forged old-epoch flare rejection, client tampering & forced replica-deletion self-heal, canonical lethal kill/score parity, ejection + 2 respawns with zero zombie aircraft, and post-respawn nose-to-nose flight.
- `campaign_pve_stress` — Live Campaign mission `T04` PvE world parity, authoritative ground-vehicle damage & forced client PvE replica self-heal, WAN destruction attrition, formation flight over 480+ PvE records across origin shifts/WAN/blackout, safe re-sortie, and clean mission replay (`MatchId` increment).
- `all` — Builds once and runs all 4 scenarios sequentially with clean restore between each, producing `suite-summary.json` and `suite-diagnosis.md`.

- **Isolation & cleanup**: Runs silent/headless/input-isolated copies via `Run.ps1`,
  routes clients through `udp_fault_proxy.py` (ports `17844`/`17845` -> host `17843`),
  stores run artifacts under gitignored `artifacts/agent-suite-runs/<Run>`, and always
  stops the proxy and runs `Restore.ps1` in a `finally` block.
- **Agent-optimized outputs**:
  - `agent-diagnosis.md` — concise (<150 lines) triage report with pass/warn/fail counts,
    per-phase numeric metrics, failing checks with root-cause hints and worst-frame
    coordinates, baseline diffs, and post-restore `unity.log`/`bepinex.log` forensics.
  - `agent-summary.json` — machine-readable verdict, metrics, checks, log anomalies, and
    regression diff against `-Baseline`.
  - `<Peer>/agent-telemetry.json` — 20 Hz synchronized world-coordinate, floating-origin,
    interpolation, and network-health samples captured on Unity's main thread via the
    `agent_telemetry` probe command.
- **Exit codes**: `0` = PASS, `1` = scenario assertion/log failure, `2` = harness/setup error.
- **Adding scenarios**: Drop a new module in `agent_suite/scenarios/` defining `SCENARIO`
  and `run_scenario(...)` and register it in `agent_suite/runner.py`.

