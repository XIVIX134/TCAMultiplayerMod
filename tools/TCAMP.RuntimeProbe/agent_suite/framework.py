"""Core agent-optimized harness: cluster control, structured checks, log forensics, baseline diff, and compact reports."""
import json
import math
import re
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

PROBE_ROOT = Path(__file__).resolve().parent.parent
if str(PROBE_ROOT) not in sys.path:
    sys.path.insert(0, str(PROBE_ROOT))

from probe import command as probe_command


# ── Math & Statistics Helpers ──────────────────────────────────────────────

def vec_sub(a, b):
    return (a[0] - b[0], a[1] - b[1], a[2] - b[2])


def vec_norm(v):
    return math.sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2])


def vec_dist(a, b):
    return vec_norm(vec_sub(a, b))


def vec_dot(a, b):
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]


def vec_cross(a, b):
    return (
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    )


def quat_angle_deg(q1, q2):
    dot = abs(q1[0] * q2[0] + q1[1] * q2[1] + q1[2] * q2[2] + q1[3] * q2[3])
    dot = min(1.0, max(0.0, dot))
    return math.degrees(2.0 * math.acos(dot))


def quat_forward(q):
    x, y, z, w = q
    return (
        2.0 * (x * z + w * y),
        2.0 * (y * z - w * x),
        1.0 - 2.0 * (x * x + y * y),
    )


def horizontal_basis(vel, rot):
    """Return unit (forward, right, up) basis in world coordinates."""
    vx, vy, vz = vel
    spd_h = math.hypot(vx, vz)
    if spd_h > 1.0:
        fx, fz = vx / spd_h, vz / spd_h
    else:
        qf = quat_forward(rot)
        q_h = math.hypot(qf[0], qf[2])
        if q_h > 1e-4:
            fx, fz = qf[0] / q_h, qf[2] / q_h
        else:
            fx, fz = 0.0, 1.0
    fwd = (fx, 0.0, fz)
    up = (0.0, 1.0, 0.0)
    # Unity left-handed coords: right = up x forward = (fz, 0, -fx)
    right = (fz, 0.0, -fx)
    return fwd, right, up


def decompose_offset(delta, vel, rot):
    """Decompose 3D world offset into (along_track, cross_track, vertical) meters."""
    fwd, right, up = horizontal_basis(vel, rot)
    return (
        vec_dot(delta, fwd),
        vec_dot(delta, right),
        vec_dot(delta, up),
    )


def percentile(values, p):
    if not values:
        return None
    ordered = sorted(values)
    if len(ordered) == 1:
        return ordered[0]
    rank = (p / 100.0) * (len(ordered) - 1)
    lo = int(math.floor(rank))
    hi = min(len(ordered) - 1, lo + 1)
    frac = rank - lo
    return ordered[lo] + (ordered[hi] - ordered[lo]) * frac


def summary_stats(values, digits=3):
    if not values:
        return dict(count=0, min=None, p50=None, p95=None, p99=None, max=None, mean=None)
    return dict(
        count=len(values),
        min=round(min(values), digits),
        p50=round(percentile(values, 50), digits),
        p95=round(percentile(values, 95), digits),
        p99=round(percentile(values, 99), digits),
        max=round(max(values), digits),
        mean=round(sum(values) / len(values), digits),
    )


def abs_summary_stats(values, digits=3):
    return summary_stats([abs(v) for v in values], digits=digits)


# ── Peer Cluster Control ───────────────────────────────────────────────────

class PeerCluster:
    def __init__(self, run_dir, roles=('Host', 'Client'), proxy_dir=None):
        self.run_dir = Path(run_dir).resolve(strict=True)
        self.roles = tuple(roles)
        self.proxy_dir = Path(proxy_dir).resolve() if proxy_dir else None

    def cmd(self, role, action, **params):
        return probe_command(self.run_dir / role, action, **params)

    def all_cmd(self, action, **params):
        return {role: self.cmd(role, action, **params) for role in self.roles}

    def wait_ready(self, timeout=60):
        deadline = time.monotonic() + timeout
        ready = {}
        while time.monotonic() < deadline:
            for role in self.roles:
                if role in ready:
                    continue
                path = self.run_dir / role / 'ready.json'
                if path.exists():
                    try:
                        ready[role] = json.loads(path.read_text(encoding='utf-8-sig'))
                    except (OSError, json.JSONDecodeError):
                        pass
            if len(ready) == len(self.roles):
                for role, info in ready.items():
                    if not info.get('batchMode') or not info.get('silent'):
                        raise RuntimeError(f'{role} did not start in silent headless batchMode: {info}')
                return ready
            time.sleep(0.25)
        missing = [r for r in self.roles if r not in ready]
        raise TimeoutError(f'Timed out waiting for ready.json on {missing}')

    def until(self, predicate, timeout=60, interval=0.4, label='condition'):
        deadline = time.monotonic() + timeout
        last = None
        while time.monotonic() < deadline:
            last = self.all_cmd('status')
            if predicate(last):
                return last
            time.sleep(interval)
        raise TimeoutError(f'Timed out waiting for {label}; last states=' + json.dumps(
            {r: dict(state=s.get('state'), players=len(s.get('players') or []), hostTime=s.get('hostTime'))
             for r, s in (last or {}).items()}))

    def start_dogfight_flight(self, aircraft='AV8B', loadout='Air Superiority', spawn=0, airfield=None):
        self.wait_ready(timeout=60)
        # If any client peer booted faster than Host and timed out its initial auto-connect,
        # cleanly trigger reconnect once Host is up in HostingLobby.
        reconnected = set()
        deadline = time.monotonic() + 75
        while time.monotonic() < deadline:
            cur = self.all_cmd('status')
            if all(
                s.get('state') in ('HostingLobby', 'ClientLobby')
                and len(s.get('players') or []) == len(self.roles)
                for s in cur.values()
            ):
                break
            if cur.get('Host', {}).get('state') == 'HostingLobby':
                for role in self.roles:
                    if role != 'Host' and role not in reconnected and cur.get(role, {}).get('state') in (None, 'Disconnected'):
                        try:
                            self.cmd(role, 'reconnect')
                            reconnected.add(role)
                        except Exception:
                            pass
            time.sleep(0.5)
        else:
            raise TimeoutError('Timed out waiting for all peers connected in lobby; last states=' + json.dumps(
                {r: dict(state=s.get('state'), players=len(s.get('players') or []), hostTime=s.get('hostTime'))
                 for r, s in cur.items()}))
        # Wait for native loaded mod inventories to verify.
        deadline = time.monotonic() + 60
        while time.monotonic() < deadline:
            invs = [self.cmd(role, 'mod_sync_status') for role in self.roles]
            if all(s.get('players') and all(p.get('verified') for p in s['players']) for s in invs):
                break
            time.sleep(0.3)
        else:
            raise TimeoutError('Timed out waiting for mod inventory verification')

        for role in self.roles:
            sel = dict(aircraft=aircraft, loadout=loadout)
            if airfield:
                sel['airfield'] = airfield
            self.cmd(role, 'selection', **sel)
        self.cmd('Host', 'selection', spawn=spawn)
        current = self.all_cmd('status')
        for role, state in current.items():
            me = next(p for p in state['players'] if p['peer'] == state['local'])
            if not me['ready']:
                self.cmd(role, 'ready')
        self.until(
            lambda cur: all(p['ready'] for p in cur['Host']['players']),
            timeout=30,
            label='all players ready',
        )
        self.cmd('Host', 'start')
        flight = self.until(
            lambda cur: all(
                s.get('state') == 'InGame'
                and len(s.get('players') or []) == len(self.roles)
                and all(p.get('aircraft') for p in s['players'])
                and float(s.get('hostTime') or 0) > 0
                for s in cur.values()
            ),
            timeout=90,
            label='all peers InGame with aircraft and synced hostTime',
        )
        return flight

    def set_network(self, delay_ms=0, jitter_ms=0, loss=0.0, duplicate=0.0, drop_until=0.0, links=None):
        if not self.proxy_dir:
            if delay_ms or jitter_ms or loss or duplicate or drop_until or links:
                raise RuntimeError('Network chaos requested but no UDP proxy directory was configured')
            return
        payload = dict(
            delay_ms=delay_ms,
            jitter_ms=jitter_ms,
            loss=loss,
            duplicate=duplicate,
            drop_until=drop_until,
        )
        if links:
            payload['links'] = links
        target = self.proxy_dir / 'control.json'
        tmp = self.proxy_dir / f'control.{time.time_ns()}.tmp'
        tmp.write_text(json.dumps(payload), encoding='utf-8')
        try:
            for attempt in range(30):
                try:
                    tmp.replace(target)
                    return
                except PermissionError:
                    if attempt == 29:
                        raise
                    time.sleep(0.025)
        finally:
            if tmp.exists():
                try:
                    tmp.unlink()
                except OSError:
                    pass

    def telemetry_start(self, interval_ms=50, phase='init', file_name='agent-telemetry.json', capacity=8000):
        return self.all_cmd(
            'agent_telemetry',
            op='start',
            intervalMs=interval_ms,
            phase=phase,
            file=file_name,
            capacity=capacity,
        )

    def telemetry_mark(self, phase):
        return self.all_cmd('agent_telemetry', op='mark', phase=phase)

    def telemetry_stop(self):
        meta = self.all_cmd('agent_telemetry', op='stop')
        traces = {}
        for role, info in meta.items():
            traces[role] = json.loads(Path(info['file']).read_text(encoding='utf-8-sig'))
        return meta, traces


# ── Structured Agent Assertions ────────────────────────────────────────────

class CheckRegistry:
    def __init__(self):
        self.checks = []

    def add(self, check_id, actual, op, threshold, unit='', phase=None, peer=None,
            severity='fail', hint='', evidence=None):
        if actual is None:
            passed = False
        elif op == '<=':
            passed = actual <= threshold
        elif op == '<':
            passed = actual < threshold
        elif op == '>=':
            passed = actual >= threshold
        elif op == '>':
            passed = actual > threshold
        elif op == '==':
            passed = actual == threshold
        elif op == '!=':
            passed = actual != threshold
        else:
            raise ValueError(f'Unsupported op: {op}')

        status = 'PASS' if passed else ('WARN' if severity == 'warn' else 'FAIL')
        record = dict(
            id=check_id,
            status=status,
            severity=severity,
            phase=phase,
            peer=peer,
            actual=round(actual, 4) if isinstance(actual, float) else actual,
            expected=f'{op} {threshold}',
            threshold=threshold,
            op=op,
            unit=unit,
            hint=hint if not passed else '',
        )
        if evidence and not passed:
            record['evidence'] = evidence
        self.checks.append(record)
        return passed

    @property
    def failed(self):
        return [c for c in self.checks if c['status'] == 'FAIL']

    @property
    def warned(self):
        return [c for c in self.checks if c['status'] == 'WARN']

    @property
    def passed(self):
        return [c for c in self.checks if c['status'] == 'PASS']

    @property
    def verdict(self):
        return 'FAIL' if self.failed else 'PASS'


# ── Log Forensics (Post-Restore) ───────────────────────────────────────────

ENGINE_WARNING_PATTERNS = [
    ('zero_look_rotation', re.compile(r'Look rotation viewing vector is zero', re.I)),
    ('duplicate_rigidbody', re.compile(r'Can\'t add \'Rigidbody\'|already has a Rigidbody', re.I)),
    ('unity_exception', re.compile(r'Exception:|NullReferenceException|MissingReferenceException|ArgumentOutOfRangeException|InvalidOperationException', re.I)),
    ('unity_assertion', re.compile(r'Assertion failed', re.I)),
    ('bepinex_error', re.compile(r'^\[Error\s*:', re.I)),
    ('unhandled_packet', re.compile(r'No handler registered for packet type', re.I)),
    ('unverified_lobby_rejection', re.compile(r'Rejected .+ from unverified peer', re.I)),
    ('bepinex_warning', re.compile(r'^\[Warning\s*:', re.I)),
    ('tcamp_fault', re.compile(r'\[WORLD\].*(?:fault|failed|nativeMismatches=[1-9]\d*|inputRejected=[1-9]\d*)|\[SYNC\].*error', re.I)),
]

IGNORE_LINE_PATTERNS = [
    re.compile(r'Fallback handler could not load library', re.I),
    re.compile(r'UnloadTime:|Unloading \d+ Unused Serialized files', re.I),
    re.compile(r'FMOD.*NOSOUND', re.I),
    re.compile(r'The referenced script \(Unknown\) on this Behaviour is missing', re.I),
    re.compile(r'SteamApi_Init returned false', re.I),
]


def _normalize_signature(line):
    text = line.strip()
    text = re.sub(r'\b\d+\.\d+\b', '<F>', text)
    text = re.sub(r'\b0x[0-9a-fA-F]+\b', '<HEX>', text)
    text = re.sub(r'\b\d{3,}\b', '<N>', text)
    return text[:180]


def scan_peer_logs(run_dir, roles):
    run_path = Path(run_dir)
    forensics = {}
    total_errors = 0
    total_engine_warnings = 0
    total_unhandled_packets = 0
    total_unverified_lobby_rejections = 0
    for role in roles:
        role_dir = run_path / role
        buckets = {}
        origin_lines = []
        for log_name in ('unity.log', 'bepinex.log'):
            path = role_dir / log_name
            if not path.exists():
                continue
            try:
                lines = path.read_text(encoding='utf-8', errors='replace').splitlines()
            except OSError:
                continue
            for idx, line in enumerate(lines, start=1):
                if not line.strip():
                    continue
                if 'ORIGIN' in line and 'Shift finished' in line:
                    origin_lines.append(dict(file=log_name, line=idx, text=line.strip()[:200]))
                if any(p.search(line) for p in IGNORE_LINE_PATTERNS):
                    continue
                for category, pattern in ENGINE_WARNING_PATTERNS:
                    if pattern.search(line):
                        sig = (log_name, category, _normalize_signature(line))
                        entry = buckets.get(sig)
                        if entry is None:
                            entry = dict(
                                file=log_name,
                                category=category,
                                count=0,
                                first_line=idx,
                                sample=line.strip()[:260],
                            )
                            buckets[sig] = entry
                        entry['count'] += 1
                        entry['last_line'] = idx
                        break

        anomalies = sorted(buckets.values(), key=lambda e: (-e['count'], e['file'], e['first_line']))
        err_count = sum(a['count'] for a in anomalies if a['category'] in ('unity_exception', 'unity_assertion', 'bepinex_error'))
        eng_warn_count = sum(a['count'] for a in anomalies if a['category'] in ('zero_look_rotation', 'duplicate_rigidbody'))
        unhandled_pkt_count = sum(a['count'] for a in anomalies if a['category'] == 'unhandled_packet')
        unverified_rej_count = sum(a['count'] for a in anomalies if a['category'] == 'unverified_lobby_rejection')
        total_errors += err_count
        total_engine_warnings += eng_warn_count
        total_unhandled_packets += unhandled_pkt_count
        total_unverified_lobby_rejections += unverified_rej_count
        forensics[role] = dict(
            error_count=err_count,
            engine_warning_count=eng_warn_count,
            unhandled_packet_count=unhandled_pkt_count,
            unverified_lobby_rejection_count=unverified_rej_count,
            total_anomaly_lines=sum(a['count'] for a in anomalies),
            origin_shift_logs=len(origin_lines),
            origin_shifts_sample=origin_lines[:6],
            anomalies=anomalies[:25],
        )
    return dict(
        total_errors=total_errors,
        total_engine_warnings=total_engine_warnings,
        total_unhandled_packets=total_unhandled_packets,
        total_unverified_lobby_rejections=total_unverified_lobby_rejections,
        peers=forensics,
    )


# ── Baseline Regression Differ ─────────────────────────────────────────────

def _flatten_numeric(obj, prefix=''):
    out = {}
    if isinstance(obj, dict):
        for k, v in obj.items():
            key = f'{prefix}.{k}' if prefix else str(k)
            if isinstance(v, (int, float)) and not isinstance(v, bool):
                out[key] = float(v)
            elif isinstance(v, dict):
                out.update(_flatten_numeric(v, key))
    return out


def diff_against_baseline(current_summary, baseline_path):
    base_file = Path(baseline_path)
    if not base_file.exists():
        return dict(error=f'Baseline file not found: {baseline_path}')
    baseline = json.loads(base_file.read_text(encoding='utf-8-sig'))

    base_checks = {c['id']: c['status'] for c in baseline.get('checks', [])}
    cur_checks = {c['id']: c['status'] for c in current_summary.get('checks', [])}
    newly_failed = [cid for cid, st in cur_checks.items() if st == 'FAIL' and base_checks.get(cid) == 'PASS']
    newly_fixed = [cid for cid, st in cur_checks.items() if st == 'PASS' and base_checks.get(cid) == 'FAIL']

    base_nums = _flatten_numeric(baseline.get('metrics', {}))
    cur_nums = _flatten_numeric(current_summary.get('metrics', {}))
    deltas = []
    for key, cur_val in sorted(cur_nums.items()):
        if key not in base_nums:
            continue
        base_val = base_nums[key]
        diff = cur_val - base_val
        if abs(diff) < 1e-6:
            continue
        pct = (diff / abs(base_val) * 100.0) if abs(base_val) > 1e-6 else None
        # Focus on meaningful shifts (>15% and >0.1 absolute, or >1.0 absolute)
        if (pct is not None and abs(pct) >= 15.0 and abs(diff) >= 0.1) or abs(diff) >= 1.0:
            deltas.append(dict(
                metric=key,
                baseline=round(base_val, 4),
                current=round(cur_val, 4),
                delta=round(diff, 4),
                delta_pct=round(pct, 1) if pct is not None else None,
            ))

    return dict(
        baseline_file=str(base_file),
        baseline_run=baseline.get('run'),
        baseline_verdict=baseline.get('verdict'),
        newly_failed_checks=newly_failed,
        newly_fixed_checks=newly_fixed,
        notable_metric_deltas=deltas[:40],
    )


# ── Compact Agent Diagnosis Markdown Generator ─────────────────────────────

def render_diagnosis_md(summary):
    lines = []
    lines.append(f"# Agent Suite Diagnosis — `{summary['scenario']}` ({summary['verdict']})")
    lines.append('')
    lines.append(f"- **Run:** `{summary['run']}` | **Verdict:** `{summary['verdict']}` | **Exit:** `{summary['exit_code']}` | **Duration:** `{summary['duration_sec']}s`")
    lines.append(f"- **Peers:** `{', '.join(summary['roles'])}` | **DLL SHA-256:** `{summary.get('build_sha256', 'unknown')[:16]}...` | **UTC:** `{summary['utc']}`")
    checks = summary.get('checks', [])
    failed = [c for c in checks if c['status'] == 'FAIL']
    warned = [c for c in checks if c['status'] == 'WARN']
    passed = [c for c in checks if c['status'] == 'PASS']
    lines.append(f"- **Checks:** `{len(passed)} PASS`, `{len(warned)} WARN`, `{len(failed)} FAIL`")
    lines.append('')

    if failed or warned:
        lines.append('## Failures & Warnings (Actionable)')
        for c in failed + warned:
            loc = '/'.join(x for x in (c.get('phase'), c.get('peer')) if x)
            lines.append(f"- **[{c['status']}] `{c['id']}`** ({loc}): actual=`{c['actual']} {c['unit']}` expected `{c['expected']} {c['unit']}`")
            if c.get('hint'):
                lines.append(f"  - *Hint:* {c['hint']}")
            if c.get('evidence'):
                lines.append(f"  - *Evidence:* `{json.dumps(c['evidence'], separators=(',', ':'))[:300]}`")
        lines.append('')

    phase_summaries = summary.get('metrics', {}).get('phase_summaries', {})
    if phase_summaries:
        lines.append('## Scenario Phase Outcomes')
        for pname, desc in phase_summaries.items():
            lines.append(f'- **`{pname}`:** {desc}')
        lines.append('')

    phases = summary.get('metrics', {}).get('phases', {})
    if phases:
        lines.append('## Phase Metrics Summary')
        lines.append('| Phase | Host Lat Sep p95 (m) | Client Lat Sep p95 (m) | Host->Client XTrack p95 (m) | Client->Host XTrack p95 (m) | Alt Err max (m) | Along Lag p50 (m) | Rot Err p95 (deg) | Jump max (m) | Origin Shifts |')
        lines.append('| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |')
        for pname, pm in phases.items():
            h_lat = pm.get('formation_host_view', {}).get('lateral_err_m', {}).get('p95')
            c_lat = pm.get('formation_client_view', {}).get('lateral_err_m', {}).get('p95')
            hc_xt = pm.get('world_error_client_viewing_host', {}).get('cross_track_err_m', {}).get('p95')
            ch_xt = pm.get('world_error_host_viewing_client', {}).get('cross_track_err_m', {}).get('p95')
            alt_max = max(
                pm.get('world_error_client_viewing_host', {}).get('altitude_err_m', {}).get('max') or 0,
                pm.get('world_error_host_viewing_client', {}).get('altitude_err_m', {}).get('max') or 0,
            )
            lag_p50 = pm.get('world_error_client_viewing_host', {}).get('along_track_m', {}).get('p50')
            rot_p95 = max(
                pm.get('world_error_client_viewing_host', {}).get('rotation_err_deg', {}).get('p95') or 0,
                pm.get('world_error_host_viewing_client', {}).get('rotation_err_deg', {}).get('p95') or 0,
            )
            jump_max = max(
                pm.get('continuity', {}).get('host_replica_max_jump_m') or 0,
                pm.get('continuity', {}).get('client_replica_max_jump_m') or 0,
            )
            shifts = pm.get('origin', {}).get('host_shifts', 0) + pm.get('origin', {}).get('client_shifts', 0)
            lines.append(f'| `{pname}` | {h_lat} | {c_lat} | {hc_xt} | {ch_xt} | {round(alt_max, 3)} | {lag_p50} | {round(rot_p95, 2)} | {round(jump_max, 3)} | {shifts} |')
        lines.append('')

    forensics = summary.get('log_forensics', {})
    if forensics:
        lines.append(f"## Log Forensics (errors={forensics.get('total_errors', 0)}, engine_warnings={forensics.get('total_engine_warnings', 0)})")
        for role, rf in forensics.get('peers', {}).items():
            if not rf.get('anomalies'):
                lines.append(f"- `{role}`: clean (0 anomalies, origin_shift_logs={rf.get('origin_shift_logs', 0)})")
            else:
                lines.append(f"- `{role}`: errors={rf['error_count']}, engine_warnings={rf['engine_warning_count']}, origin_shift_logs={rf.get('origin_shift_logs', 0)}")
                for a in rf['anomalies'][:5]:
                    lines.append(f"  - `{a['file']}:{a['first_line']}` [{a['category']}] x{a['count']}: `{a['sample'][:180]}`")
        lines.append('')

    bdiff = summary.get('baseline_diff')
    if bdiff and not bdiff.get('error'):
        lines.append(f"## Baseline Diff vs `{bdiff.get('baseline_run')}` ({bdiff.get('baseline_verdict')})")
        if bdiff.get('newly_failed_checks'):
            lines.append(f"- **NEWLY FAILED:** {', '.join(bdiff['newly_failed_checks'])}")
        if bdiff.get('newly_fixed_checks'):
            lines.append(f"- **NEWLY FIXED:** {', '.join(bdiff['newly_fixed_checks'])}")
        for d in bdiff.get('notable_metric_deltas', [])[:10]:
            lines.append(f"- `{d['metric']}`: {d['baseline']} -> {d['current']} ({d['delta']:+}, {d['delta_pct']}%)")
        lines.append('')

    lines.append('## Artifacts')
    for k, v in summary.get('artifacts', {}).items():
        lines.append(f'- `{k}`: `{v}`')
    return '\n'.join(lines) + '\n'


def write_reports(run_dir, summary):
    run_path = Path(run_dir)
    summary_path = run_path / 'agent-summary.json'
    diag_path = run_path / 'agent-diagnosis.md'
    summary.setdefault('artifacts', {})
    summary['artifacts']['summary_json'] = str(summary_path)
    summary['artifacts']['diagnosis_md'] = str(diag_path)
    summary_path.write_text(json.dumps(summary, indent=2), encoding='utf-8')
    diag_path.write_text(render_diagnosis_md(summary), encoding='utf-8')
    return summary_path, diag_path
