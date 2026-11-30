# Local testing pass — 2026-10-24

Scope: test the current unified **1.0.0-T** candidate on this PC. The user confirmed
that a second PC/account is unavailable. No release or online playtest was performed.
Game: **0.18.2.1T**, Steam testers build **25143682**, network revision **7**.

Follow-up: the remaining crash-reconnect delay described below was subsequently
fixed and measured in [reconnect recovery validation](reconnect-recovery-validation.md).
This report preserves the earlier build's results and package.

## Builds and automated results

- Starting candidate: `22af137534502c188d2112edb2e2f5b5aeb37b9ea1de487e02c25594b6a4093f`.
- Candidate after the focused rejection fix: `c3fc3dd705d9c8e97b63f45ab8ce0e14e6c87c5dca18a0d913de755a000757f9`.
- Fresh starting suite: **720 passed** (`release/testing-pass-2026-10-23/baseline/current-baseline.trx`).
- Added **36** seeded simulated-network cases at 2-, 4- and 8-player capacity:
  simultaneous entry, one client unable to finish native preparation, cancelling
  that client without blocking the others, retry, full-lobby refusal, and authenticated
  recovery into a full lobby with new arrivals disabled. Conditions: 12% loss,
  18% duplication, 15–90 ms base delay plus up to 70 ms reordering delay.
- Added one real-UDP regression for full-host rejection. It failed before the fix:
  the denied client was still waiting instead of receiving a useful refusal.
  It passed after the fix, within its two-second deadline. Evidence:
  `capacity-rejection-before.trx` and `capacity-rejection-after.trx`.
- Final full suite: **757 passed, zero failures/skips** (`final-suite.trx`).

All paths in that list are under `release/testing-pass-2026-10-23/` unless noted.
Eight-player results are automated protocol tests, not eight running game instances.

## Native local results

The complete wire run used three real isolated games for **415.5 seconds** across
**six missions**. Actual UDP datagrams were delayed by 100 ms with ±80 ms jitter,
dropped at 15%, and duplicated at 10% during fault periods. Short blackouts overlapped
native gun-stop timing; the final test exceeded the full disconnect window.

Observed proxy totals: **105,884 forwarded**, **24,125 dropped**, **7,492 duplicated**,
**49,406 reordered**, **zero socket errors**. All six rounds converged on aircraft
life, health, parts, ammunition, stores and score. Deliberately removed replicas
recovered. Remote gun ammunition stopped changing after firing ended. Full-timeout
recovery kept the same pilot and aircraft state while the other pilots remained flying.
After the final lobby return, all three reported **zero aircraft, world records,
native views and target bindings**. Managed-memory samples were retained; this short
held-aircraft run does not establish the absence of leaks or normal rendered FPS.

Evidence: `release/sync-overhaul/runs/testing-wire-soak-02/testing-pass.json` and
`release/testing-pass-2026-10-23/wire-proxy-02/proxy-events.jsonl`.

With both local adapters active, the client used Ethernet **192.168.1.12** and the
observer used the tunnel **172.19.0.1**. Cancellation, late entry, reconnection and
personal/historical team-score restoration passed on those addresses. This is
same-PC interface coverage, not traffic across a remote LAN/router or the Internet.
Evidence: `testing-interfaces-crash-01/session-three-peer.json` under the native runs.

A separate forced-process-stop test restored the same pilot, life, damage,
ammunition and score in a fresh game process, with zero mod-content transfer.
The other two pilots kept their existing aircraft. The pre-fix run took **44.2 seconds**
from forced stop to restored flight. Evidence: `testing-crash-02/crash-recovery.json`.

## Finding and focused fix

At full transport capacity, the dead process still occupied its old connection until
the configured **10-second timeout + 30-second grace** expired. Its replacement used
a fresh UDP connection and was refused before application admission could examine
its saved returning-player proof. The host log explicitly recorded
`max connections (2) reached` before `Peer 3 timed out (10s + 30s grace, no data)`.

The refusal used an ordinary disconnect packet. A not-yet-connected client ignores
that packet because it has no known host peer yet. It therefore eventually displayed
`Could not reach ... If the host changed the port ...`, suggesting the wrong fault.

The only production change in this pass is in `DirectUdpTransport.HandleConnect`:
use the existing connect-rejection response with the reason **The lobby is full.
If you just restarted the game, wait for your previous connection to clear.**
Capacity, timeout/grace, player identity, combat authority and protocol format are
unchanged. The dedicated real-socket regression proves the before/after difference.
The native post-fix case additionally requires the explicit capacity message before
retrying and restoring the existing pilot (`testing-crash-fixed/crash-recovery.json`).
It passed: the message was recorded 8.72 seconds after the forced stop (including
fresh-process startup), and flight recovered after **44.35 seconds**, with the same
pilot, life, damage, ammunition and score and **zero mod-content transfer**.

The six-mission wire run and interface run used the starting candidate. The full
757-test suite and focused native crash/rejection rerun used the corrected DLL.
The frozen source comparison confirms that only the rejection response in
`src/Transport/DirectUdpTransport.cs` changed in production during this testing pass.

The roughly 40-second stale-connection wait still exists; this fix corrects the
refusal and misleading diagnosis, not the grace policy. Faster authenticated
replacement is separate follow-up work and must preserve one active owner per pilot.

## Harness issues and evidence boundaries

The first wire run was interrupted after three successful rounds. It has an
`interrupted-run.json` receipt and was restored on resume; it is partial evidence.
The first process-restart driver stalled because a descendant retained captured
Windows output pipes. The replacement game itself reached silent, headless startup.
The driver now redirects launcher output to files; the rerun completed. These are
recorded separately from game failures (`crash-driver-interruption.json`).

Game runs use Null graphics, FMOD NOSOUND, zero window handles and the pre-start
input-isolation patcher. Owned process paths/start times are checked before crash
injection, and replacement PIDs are recorded for cleanup. Personal mods, load order,
shared Settings/Profiles/Persistence, configs and plugin restoration are checked;
the final receipt is `release/testing-pass-2026-10-23/final-verification.json`.

Final cleanup rechecked all **3,105** personal-mod, load-order and shared-storage
files against the pre-test hashes: **zero changes**. All five runs have restoration
receipts; the three test copies' original plugin/config hashes match, test-only
plugins are absent, and no game or fault-proxy process remains. Details are retained
in `post-fix-integrity.json` and `post-fix-processes.json` beside the final receipt.

A local experimental **1.0.0-T** package is available at
`release/testing-pass-2026-10-23/package/TCAMP-v1.0.0-T-plugin.zip`.
Its DLL matches the corrected candidate hash above. The archive contains only
`README.txt` and `BepInEx/plugins/TCAMP.dll`; its catalog entry remains unapproved.
Nothing was committed or published.

Real Steam account-to-account delivery, Internet/NAT behavior, live OS-adapter
switching, eight native players, lengthy real campaigns and rendered flight feel
remain unverified. No OS route or adapter configuration was changed for these tests.
