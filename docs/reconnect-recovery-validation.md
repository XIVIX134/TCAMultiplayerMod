# Reconnect delay fix — 2026-10-24

The local **1.0.0-T** candidate now lets a returning player reclaim their place
before the old connection times out. This fixes the delay left unresolved by the
[preceding testing pass](testing-pass-2026-10-24.md). It targets TCA **0.18.2.1T**,
Steam testers build **25143682**, network revision **7**. Nothing is published.

## Measured before and after

The same isolated native crash scenario stops the observer process in a full
three-player lobby, restarts it, verifies its game mods and rejoins the mission.
New mid-mission arrivals are disabled; the returning player must keep their
identity, life, damage, ammunition, stores and score. The other pilots must keep
their existing aircraft. Times include the helper, fresh game startup, connection,
mod verification and loading back into flight.

| Build and path | Crash to restored flight | Result |
| --- | --- | --- |
| Before, tunnel address | 44.35 seconds | Full-lobby refusal, then return after the old connection expired |
| Fixed, tunnel address | 12.38 seconds | Return without a full-lobby refusal or timeout wait |
| Fixed, Ethernet address | 13.10 seconds | Return without a full-lobby refusal or timeout wait |

Both fixed runs passed a **20-second** total recovery budget, retained the aircraft
state above and transferred **zero mod-content bytes**. Both local adapters were
active: Ethernet `192.168.1.12` and `neko-tun` `172.19.0.1`. The observer used the
tunnel in the first run and Ethernet in the second; the other client used the
opposite address. No Windows routes or adapters were changed.

Evidence under `release/sync-overhaul/runs/`:

- Before: `testing-crash-fixed/crash-recovery.json`.
- After: `reconnect-takeover-01/crash-recovery.json` and
  `reconnect-takeover-ethernet/crash-recovery.json`.
- Each run's `build.json`, process records, archived native logs and restoration
  receipt identify its exact build and cleanup.

Before DLL SHA256:
`c3fc3dd705d9c8e97b63f45ab8ce0e14e6c87c5dca18a0d913de755a000757f9`.
Fixed DLL SHA256:
`d524c625a5a045481e245a61fcf575fd49dfb7b5251757d2f564e0d7a751d492`.

## Implementation

Direct UDP previously refused a fresh transport at capacity, before session
admission could read the saved recovery proof. Admission also refused a player
whose old connection was still marked active.

The existing `ConnectionManager` now permits at most **two pending handshakes
beyond transport capacity**, with the existing **15-second admission timeout**.
The session still enforces its player limit, including reserved places. A new
arrival, invalid proof or wrong session cannot evict an existing player.

A matching private session proof authorizes replacing the old connection.
The manager removes its logical-player route, reliable state and normal departure
state before closing it and attaching the replacement. Deferred/duplicate old
disconnect events are harmless. Queued packets from retired transport peers are
dropped before entering reliability. The existing mission catch-up, host-issued
life, native restoration and death/respawn rules handle the returning pilot.
Private proofs remain out of rosters and logs; no transport token is used as
application admission proof.

Pending peers cannot send gameplay or receive game broadcasts. The frame-buffer
broadcast path now uses the admitted peer list while retaining direct in-place
sends. Expiring a pending connection also removes its reliable response state.

Steam's lobby precheck now permits an authenticated account that is already a
member of a full lobby. Its existing native-connection replacement and the shared
session admission restore the saved logical player. This Steam path was tested
through the production transport/session code with substituted Steam API I/O.

The normal **10-second timeout plus 30-second grace** is unchanged for a connection
waiting for its network to recover. A valid replacement no longer waits for that
timer. There is no new sync system, combat ledger or host-migration implementation.

## Automated verification

**768 tests passed, zero failures or skips**, including 11 added cases:

- Fresh-process recovery at full capacity, once and across three replacements;
  only the replacement's input reaches the original logical player.
- New entrants, invalid proof and wrong-session claims cannot take over a player.
- Pending handshakes are bounded, excluded from gameplay and expired with their
  reliable responses cleaned up.
- Deferred disconnect callbacks with loss/duplication/reordering preserve living
  and dead-player recovery; reconnecting cannot resurrect a dead pilot.
- Fresh-process recovery for an account already in a full Steam lobby preserves
  the saved player identity and score before the transport timeout.

The existing stale-life, rearm, cancellation, replica repair, Mod Sync and updater
coverage also passed in the full suite. The two new real-UDP recovery cases failed
against the frozen starting implementation at their three-second admission
deadline, then passed after the fix.

Evidence is under `release/reconnect-takeover-2026-10-24/`: frozen source/DLL and
personal-file hashes in `before/`, failing `takeover-before.trx`, focused results,
and `final-suite.trx`. The initial new test had an incorrect packet enum name;
that compile error was corrected before collecting the failing baseline.

## Cleanup, package and limits

Both native runs were headless, silent from startup and isolated from physical
input. Their original plugins/configs were restored and test-only plugins removed.
Final verification confirmed **zero changes** across **3,105** personal mod/load-order
and shared-settings files. All owned game processes are stopped. The receipt is
`release/reconnect-takeover-2026-10-24/final-verification.json`.

The corrected local experimental package is
`release/reconnect-takeover-2026-10-24/package/TCAMP-v1.0.0-T-plugin.zip`.
It contains only `README.txt` and `BepInEx/plugins/TCAMP.dll`; its catalog entry is
unapproved. Earlier packages and evidence remain unchanged. Work is uncommitted
and unpublished.

The measured times apply to this PC and these scenarios, not a promised startup
time on other machines. Real Steam account-to-account and Internet/NAT sessions,
live route switching and rendered performance remain untested. Single-PC traffic
to the Ethernet/tunnel addresses does not establish remote connectivity.
