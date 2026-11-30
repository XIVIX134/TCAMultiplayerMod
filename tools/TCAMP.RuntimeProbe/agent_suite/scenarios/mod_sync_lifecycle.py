"""Scenario #12: Live 2-Process Game Mod Sync Under WAN Loss, Cache Reuse, Restart/Rejoin & Personal-Mod Integrity.

Exercises the full protected Mod Sync lifecycle across 2 isolated headless game instances:
  1. mod_sync_mismatch_and_wan_transfer       : Host runs isolated 2-mod profile (>1 MiB unique content),
     Client detects mismatch -> transfers full mod setup under 140 ms WAN / 4% loss / 1% dup with
     zero dropped reliable packets, while remaining unverified until restart.
  2. mod_sync_cache_reuse_zero_transfer       : Cancel + re-prepare hits the persistent content-hash
     cache and transfers 0 additional mod-content bytes.
  3. mod_sync_isolated_restart_and_rejoin     : Base64 PowerShell restart helper relaunches Client into
     the isolated lobby profile -> Client auto-rejoins Host with 0 bytes transferred, passes native
     loaded-state verification, and loads only the 2 approved mods.
  4. mod_sync_return_normal_and_integrity     : Client restarts back to normal mods -> all personal
     mods reload cleanly and every personal mod file + ModLoadOrder.json on both Host & Client matches
     its pre-run SHA-256 byte-for-byte.
"""
import hashlib
import json
import shutil
import time
from pathlib import Path

from agent_suite.framework import CheckRegistry


def _hash_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open('rb') as f:
        while True:
            chunk = f.read(65536)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


def _snapshot_personal_mods(game_dir: Path) -> dict:
    snap = {}
    order = game_dir / 'ModLoadOrder.json'
    if order.is_file():
        snap['ModLoadOrder.json'] = _hash_file(order)
    mods_dir = game_dir / 'Mods'
    if mods_dir.is_dir():
        for p in sorted(mods_dir.rglob('*')):
            if p.is_file():
                rel = p.relative_to(game_dir).as_posix()
                snap[rel] = _hash_file(p)
    return snap


def _diff_snapshots(before: dict, after: dict):
    added = sorted(k for k in after if k not in before)
    removed = sorted(k for k in before if k not in after)
    changed = sorted(k for k in before if k in after and before[k] != after[k])
    return added, removed, changed


def _wait_cmd(cluster, role, action, predicate, timeout=75.0, interval=0.45):
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        try:
            last = cluster.cmd(role, action, timeout=20.0)
            if predicate(last):
                return last
        except Exception:
            pass
        time.sleep(interval)
    raise TimeoutError(f'{role}.{action} did not reach expected state within {timeout}s (last={last})')


def _wait_client_restart(run_dir: Path, records: list, old_pid: int, timeout: float = 70.0) -> int:
    ready_path = run_dir / 'Client' / 'ready.json'
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            ready = json.loads(ready_path.read_text(encoding='utf-8-sig'))
            if int(ready.get('pid') or 0) != int(old_pid):
                if not ready.get('startedUtc'):
                    raise RuntimeError('Restarted probe missing startedUtc')
                if not (ready.get('batchMode') and ready.get('graphics') == 'Null' and ready.get('silent')):
                    raise RuntimeError(f'Restarted peer broke headless isolation: {ready}')
                for rec in records:
                    if rec.get('Role') == 'Client':
                        rec['Pid'] = ready['pid']
                        rec['StartedUtc'] = ready['startedUtc']
                (run_dir / 'processes.json').write_text(json.dumps(records, indent=2), encoding='utf-8')
                return int(ready['pid'])
        except (FileNotFoundError, json.JSONDecodeError, PermissionError):
            pass
        time.sleep(0.25)
    raise TimeoutError(f'Client restart did not produce a new isolated process (old_pid={old_pid})')


def run(cluster, options):
    checks = CheckRegistry()
    run_dir = Path(cluster.run_dir).resolve()
    records = json.loads((run_dir / 'processes.json').read_text(encoding='utf-8-sig'))
    if isinstance(records, dict):
        records = [records]

    host_dir = Path(next(r['Directory'] for r in records if r['Role'] == 'Host'))
    client_dir = Path(next(r['Directory'] for r in records if r['Role'] == 'Client'))

    # Snapshot every personal mod file + ModLoadOrder.json before touching Mod Sync.
    personal_before = {
        'Host': _snapshot_personal_mods(host_dir),
        'Client': _snapshot_personal_mods(client_dir),
    }

    cluster.set_network()
    cluster.wait_ready(timeout=60)
    phase_summaries = {}

    try:
        # Verify initial isolated headless boot on both peers.
        st_init = cluster.all_cmd('status')
        init_isolated = all(
            st.get('batchMode') and st.get('graphics') == 'Null'
            and (st.get('audio') or {}).get('output') == 'NOSOUND'
            for st in st_init.values()
        )
        checks.add('mod_sync_mismatch_and_wan_transfer.initial_isolation_verified',
                   1 if init_isolated else 0, '==', 1, 'flag',
                   phase='mod_sync_mismatch_and_wan_transfer',
                   hint='Host or Client did not boot in isolated silent headless mode.')

        # ── Phase 1: Mismatch Detection & Cold WAN Mod Transfer ────────────
        review = _wait_cmd(cluster, 'Client', 'mod_sync_status', lambda s: s.get('canSync') is True, timeout=60.0)
        host_prof = cluster.cmd('Host', 'mod_profile_status')
        host_enabled = [m['name'] for m in (host_prof.get('mods') or []) if m.get('enabled')]
        checks.add('mod_sync_mismatch_and_wan_transfer.host_isolated_profile_loaded',
                   1 if (host_prof.get('complete') and host_prof.get('error') is None
                         and host_enabled == ['TCAMP isolated Alpha', 'TCAMP isolated Beta']) else 0,
                   '==', 1, 'flag', phase='mod_sync_mismatch_and_wan_transfer',
                   hint=f'Host isolated profile unexpected: enabled={host_enabled}, error={host_prof.get("error")}')

        # Inject 140 ms WAN / +/-20 ms jitter / 4% loss / 1% dup BEFORE starting the 1+ MiB mod transfer!
        cluster.set_network(delay_ms=70, jitter_ms=20, loss=0.04, duplicate=0.01)
        time.sleep(0.35)
        t_xfer_start = time.monotonic()
        cluster.cmd('Client', 'mod_sync_start')
        cold = _wait_cmd(cluster, 'Client', 'mod_sync_status', lambda s: bool(s.get('prepared')), timeout=90.0)
        xfer_sec = round(time.monotonic() - t_xfer_start, 2)
        host_cold = cluster.cmd('Host', 'mod_sync_status')
        net_h = cluster.cmd('Host', 'network_status')
        net_c = cluster.cmd('Client', 'network_status')
        cluster.set_network()

        cold_bytes = int(cold.get('received') or 0)
        client_still_unverified = not any(p.get('verified') for p in (cold.get('players') or []) if p.get('id') != 1)
        drops_wan = int((net_h.get('reliable') or {}).get('ReliableDropped') or 0) + int((net_c.get('reliable') or {}).get('ReliableDropped') or 0)

        checks.add('mod_sync_mismatch_and_wan_transfer.wan_cold_transfer_completed',
                   1 if cold_bytes > 1024 * 1024 else 0, '==', 1, 'flag',
                   phase='mod_sync_mismatch_and_wan_transfer',
                   hint=f'Expected >1 MiB cold WAN mod transfer, got {cold_bytes} bytes.')
        checks.add('mod_sync_mismatch_and_wan_transfer.prepared_not_verified_before_restart',
                   1 if client_still_unverified else 0, '==', 1, 'flag',
                   phase='mod_sync_mismatch_and_wan_transfer',
                   hint='Client was marked verified before restarting into the prepared profile!')
        checks.add('mod_sync_mismatch_and_wan_transfer.zero_dropped_reliable_under_wan',
                   drops_wan, '==', 0, 'packets', phase='mod_sync_mismatch_and_wan_transfer',
                   hint=f'Reliable packets dropped during 140ms/4% WAN mod transfer: {drops_wan}.')
        phase_summaries['mod_sync_mismatch_and_wan_transfer'] = (
            f'Cold WAN (140ms/4% loss) transfer={cold_bytes:,} bytes in {xfer_sec}s, '
            f'unverifiedBeforeRestart={client_still_unverified}, droppedReliable={drops_wan}'
        )

        # ── Phase 2: Cancel + Re-Prepare Persistent Cache Hit (0 Bytes) ────
        cluster.cmd('Client', 'mod_sync_cancel')
        time.sleep(0.4)
        cluster.cmd('Client', 'mod_sync_start')
        warm = _wait_cmd(cluster, 'Client', 'mod_sync_status', lambda s: bool(s.get('prepared')), timeout=40.0)
        host_warm = cluster.cmd('Host', 'mod_sync_status')
        warm_delta_c = int(warm.get('received') or 0) - cold_bytes
        warm_delta_h = int(host_warm.get('sent') or 0) - int(host_cold.get('sent') or 0)

        checks.add('mod_sync_cache_reuse_zero_transfer.repeat_prep_zero_bytes',
                   1 if (warm_delta_c == 0 and warm_delta_h == 0) else 0, '==', 1, 'flag',
                   phase='mod_sync_cache_reuse_zero_transfer',
                   hint=f'Cache reuse transferred extra bytes: client+{warm_delta_c}, host+{warm_delta_h}.')
        phase_summaries['mod_sync_cache_reuse_zero_transfer'] = (
            f'Cancel + re-prepare delta: client={warm_delta_c}B, host={warm_delta_h}B (100% cache hit)'
        )

        # ── Phase 3: Isolated Restart & Auto-Rejoin (0 Bytes + Verified) ───
        old_pid = next(int(r['Pid']) for r in records if r['Role'] == 'Client')
        try:
            shutil.copyfile(run_dir / 'Client' / 'unity.log', run_dir / 'client-before-profile-restart.log')
        except OSError:
            pass
        cluster.cmd('Client', 'mod_sync_restart')
        new_pid = _wait_client_restart(run_dir, records, old_pid, timeout=75.0)

        joined = _wait_cmd(
            cluster, 'Client', 'mod_sync_status',
            lambda s: bool(s.get('players')) and all(p.get('verified') for p in s['players']),
            timeout=60.0,
        )
        loaded = cluster.cmd('Client', 'mod_profile_status')
        st_rejoined = cluster.cmd('Client', 'status')
        rejoin_isolated = bool(
            st_rejoined.get('batchMode') and st_rejoined.get('graphics') == 'Null'
            and (st_rejoined.get('audio') or {}).get('output') == 'NOSOUND'
        )
        rejoin_bytes = int(joined.get('received') or 0)
        loaded_enabled = [m['name'] for m in (loaded.get('mods') or []) if m.get('enabled')]

        checks.add('mod_sync_isolated_restart_and_rejoin.restarted_isolated_and_verified',
                   1 if (rejoin_isolated and loaded.get('complete') and loaded.get('error') is None) else 0,
                   '==', 1, 'flag', phase='mod_sync_isolated_restart_and_rejoin',
                   hint=f'Restarted Client isolation/load failed: iso={rejoin_isolated}, complete={loaded.get("complete")}, err={loaded.get("error")}.')
        checks.add('mod_sync_isolated_restart_and_rejoin.zero_bytes_on_rejoin',
                   rejoin_bytes, '==', 0, 'bytes', phase='mod_sync_isolated_restart_and_rejoin',
                   hint=f'Verified cached rejoin transferred {rejoin_bytes} bytes instead of 0!')
        checks.add('mod_sync_isolated_restart_and_rejoin.exact_approved_mods_loaded',
                   1 if loaded_enabled == ['TCAMP isolated Alpha', 'TCAMP isolated Beta'] else 0,
                   '==', 1, 'flag', phase='mod_sync_isolated_restart_and_rejoin',
                   hint=f'Client loaded unexpected lobby mods: {loaded_enabled}.')
        phase_summaries['mod_sync_isolated_restart_and_rejoin'] = (
            f'Restarted PID {old_pid}->{new_pid}, rejoinBytes={rejoin_bytes}, '
            f'verified=True, loadedMods={loaded_enabled}'
        )

        # ── Phase 4: Return to Normal & Byte-for-Byte Personal Mod Integrity ─
        try:
            shutil.copyfile(run_dir / 'Client' / 'unity.log', run_dir / 'client-after-profile-restart.log')
        except OSError:
            pass
        cluster.cmd('Client', 'mod_profile_normal')
        final_pid = _wait_client_restart(run_dir, records, new_pid, timeout=75.0)
        normal = _wait_cmd(cluster, 'Client', 'mod_profile_status', lambda s: bool(s.get('complete')), timeout=60.0)
        st_normal = cluster.cmd('Client', 'status')
        normal_isolated = bool(
            st_normal.get('batchMode') and st_normal.get('graphics') == 'Null'
            and (st_normal.get('audio') or {}).get('output') == 'NOSOUND'
        )
        restored_mod_count = sum(1 for m in (normal.get('mods') or []) if m.get('enabled') and m.get('loaded'))

        personal_after = {
            'Host': _snapshot_personal_mods(host_dir),
            'Client': _snapshot_personal_mods(client_dir),
        }
        diff_h = _diff_snapshots(personal_before['Host'], personal_after['Host'])
        diff_c = _diff_snapshots(personal_before['Client'], personal_after['Client'])
        total_files = len(personal_before['Host']) + len(personal_before['Client'])
        total_mismatches = sum(len(x) for x in diff_h) + sum(len(x) for x in diff_c)

        checks.add('mod_sync_return_normal_and_integrity.normal_mods_restored_cleanly',
                   1 if (normal_isolated and normal.get('active') is None and normal.get('error') is None and restored_mod_count >= 2) else 0,
                   '==', 1, 'flag', phase='mod_sync_return_normal_and_integrity',
                   hint=f'Return to normal failed: iso={normal_isolated}, active={normal.get("active")}, err={normal.get("error")}, restored={restored_mod_count}.')
        checks.add('mod_sync_return_normal_and_integrity.personal_files_byte_identical',
                   total_mismatches, '==', 0, 'files', phase='mod_sync_return_normal_and_integrity',
                   hint=f'Personal mod files changed! Host diff={diff_h}, Client diff={diff_c}.')
        phase_summaries['mod_sync_return_normal_and_integrity'] = (
            f'Returned PID {new_pid}->{final_pid}, normalMods={restored_mod_count}, '
            f'personalFilesChecked={total_files}, mismatches={total_mismatches}'
        )
    finally:
        cluster.set_network()

    return dict(
        checks=checks,
        metrics=dict(
            phase_summaries=phase_summaries,
            global_health={},
            phases={},
        ),
        telemetry_files={},
    )
