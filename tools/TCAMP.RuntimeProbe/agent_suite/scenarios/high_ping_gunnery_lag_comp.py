"""Scenario: high_ping_gunnery_lag_comp — High-ping (180-200 ms RTT) dogfight gunnery lag compensation & fairness verification.

Exercises three high-ping air-to-air cannon phases across 2 real headless game instances:
  1. lagcomp_crossing_180ms             : 180 ms RTT crossing pass (195 m/s) -> Client tracks visible Host jet & fires 25 mm burst -> hits & HP parity
  2. lagcomp_break_turn_200ms           : 200 ms RTT / 3% loss hard break-turn (-18 deg/s) -> Client tracks visible turning Host -> hits & HP parity
  3. lagcomp_no_ghost_miss_and_fairness : 200 ms RTT intentionally aiming 28 m wide -> 0 ghost hits + clean bullet/pool cleanup
"""
import time
from agent_suite.framework import CheckRegistry
from agent_suite.scenarios.formation_sync import (
    _health_stats,
    _wait_until_host_time,
)
from agent_suite.scenarios.missile_guidance_and_flares import _respawn_if_needed


def _player(status, peer_id):
    return next((p for p in (status.get('players') or []) if p['peer'] == peer_id), None)


def _wait_both(cluster, predicate, timeout=12.0, interval=0.25):
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        last = cluster.all_cmd('status')
        if predicate(last):
            return last
        time.sleep(interval)
    return last


def _wait_bullets_cleared(cluster, timeout=10.0, interval=0.35):
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        last = cluster.all_cmd('bullet_status')
        active = int(last['Host'].get('activeCount') or 0) + int(last['Client'].get('activeCount') or 0)
        if active == 0:
            return 0, last
        time.sleep(interval)
    active = int(last['Host'].get('activeCount') or 0) + int(last['Client'].get('activeCount') or 0)
    return active, last


def _host_hp(status_dict, role):
    p = _player(status_dict[role], 1) or {}
    if not p.get('alive'):
        return 0
    return int((p.get('aircraft') or {}).get('hp') or 0)


def _client_ammo(status_dict, role):
    p = _player(status_dict[role], 2) or {}
    return int((p.get('aircraft') or {}).get('gunAmmo') or 0)


def _stage_passing_run(cluster, sx, alt_y, sz, host_start, host_vel, host_yaw_rate, client_pos, lead_sec=2.2):
    st_now = cluster.cmd('Host', 'status')
    start_ht = float(st_now.get('hostTime') or 0.0) + lead_sec
    cluster.cmd(
        'Host', 'test_motion',
        enabled=True,
        absoluteStart=list(host_start),
        velocity=list(host_vel),
        yawDegreesPerSecond=float(host_yaw_rate),
        alignForward=True,
        startHostTime=start_ht,
    )
    cluster.cmd(
        'Client', 'test_motion',
        enabled=True,
        absoluteStart=list(client_pos),
        velocity=[0.0, 0.0, 0.0],
        yawDegreesPerSecond=0.0,
        alignForward=False,
        startHostTime=start_ht,
    )
    return start_ht


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    flight = cluster.start_dogfight_flight(
        aircraft='AV8B', loadout='Air Superiority', spawn=0, airfield='ToramaruAirfield',
    )

    cluster.telemetry_start(interval_ms=50, phase='lagcomp_setup', capacity=14000)
    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        # Host view: crisp 3rd-person chase cam on the target jet showing incoming tracers & impacts.
        cluster.cmd('Host', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=3.5, backDist=25.0, upDist=8.0, lookAhead=4.0, fov=48.0,
                    captureUi=True)
        # Client view: tight over-the-tail gun-cam locked onto the Host target right down Client's tracer stream.
        cluster.cmd('Client', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=0.0, backDist=18.0, upDist=4.8, lookAhead=140.0, fov=38.0,
                    lookAtPeer=1, captureUi=True)

    host_ac0 = _player(flight['Host'], 1)['aircraft']
    sx, sy, sz = [float(v) for v in host_ac0['absolutePosition']]
    alt_y = sy + 560.0
    phase_summaries = {}

    try:
        # ── Phase 1: 180 ms RTT Crossing Deflection Pass (195 m/s) ───────
        cluster.telemetry_mark('lagcomp_crossing_180ms')
        # Set 180 ms RTT (90 ms each way) + realistic jitter & 2% loss BEFORE staging so clocks/interp settle.
        cluster.set_network(delay_ms=90, jitter_ms=10, loss=0.02, duplicate=0.01)
        time.sleep(0.8)

        t1 = _stage_passing_run(
            cluster, sx, alt_y, sz,
            host_start=(sx - 230.0, alt_y, sz + 175.0),
            host_vel=(195.0, 0.0, 0.0),
            host_yaw_rate=0.0,
            client_pos=(sx, alt_y, sz),
            lead_sec=2.4,
        )
        cluster.cmd('Client', 'track_aim', enabled=True, target=1, lead=True, ballisticDrop=True, missMeters=0.0)
        _wait_until_host_time(cluster, t1 + 0.65)

        st_b1 = cluster.all_cmd('status')
        h_hp_b1 = _host_hp(st_b1, 'Host')
        c_ammo_b1 = _client_ammo(st_b1, 'Client')

        # Fire a 0.65 s 25 mm cannon burst as Host crosses squarely 175 m in front of Client at 195 m/s!
        cluster.cmd('Client', 'gun', seconds=0.65)
        _wait_until_host_time(cluster, t1 + 2.35)

        cluster.cmd('Client', 'track_aim', enabled=False)
        for role in cluster.roles:
            try:
                cluster.cmd(role, 'test_motion', enabled=False)
            except Exception:
                pass

        st_a1 = _wait_both(
            cluster,
            lambda s: (
                _host_hp(s, 'Host') == _host_hp(s, 'Client')
                and _client_ammo(s, 'Host') == _client_ammo(s, 'Client')
            ),
            timeout=6.0,
        )
        h_hp_h1 = _host_hp(st_a1, 'Host')
        h_hp_c1 = _host_hp(st_a1, 'Client')
        c_ammo_h1 = _client_ammo(st_a1, 'Host')
        c_ammo_c1 = _client_ammo(st_a1, 'Client')
        dmg1 = max(0, h_hp_b1 - h_hp_h1)
        rounds1 = max(0, c_ammo_b1 - c_ammo_h1)

        checks.add('lagcomp_crossing_180ms.crossing_hits_and_damage',
                   dmg1, '>=', 60, 'hp',
                   phase='lagcomp_crossing_180ms',
                   hint=f'180ms RTT 195 m/s crossing burst dealt only {dmg1} HP damage (HP {h_hp_b1}->H:{h_hp_h1}/C:{h_hp_c1}, rounds={rounds1}).')
        checks.add('lagcomp_crossing_180ms.hp_and_ammo_parity',
                   1 if (h_hp_h1 == h_hp_c1 and c_ammo_h1 == c_ammo_c1 and rounds1 >= 8) else 0, '==', 1, 'flag',
                   phase='lagcomp_crossing_180ms',
                   hint=f'Parity failed after 180ms crossing burst (HP H:{h_hp_h1}/C:{h_hp_c1}, ammo H:{c_ammo_h1}/C:{c_ammo_c1}, rounds={rounds1}).')
        phase_summaries['lagcomp_crossing_180ms'] = (
            f'180ms RTT 195m/s pass: Host HP {h_hp_b1}->H:{h_hp_h1}/C:{h_hp_c1} (-{dmg1} HP, {rounds1} rounds)'
        )

        # ── Phase 2: 200 ms RTT Hard Break-Turn Dogfight (-18 deg/s) ─────
        cluster.telemetry_mark('lagcomp_break_turn_200ms')
        cluster.set_network()
        _respawn_if_needed(cluster, 'Host', 1, hp_threshold=499)
        time.sleep(0.4)

        # Step up to 200 ms RTT (100 ms each way) + 15 ms jitter + 3% packet loss!
        cluster.set_network(delay_ms=100, jitter_ms=15, loss=0.03, duplicate=0.01)
        time.sleep(0.8)

        t2 = _stage_passing_run(
            cluster, sx, alt_y, sz,
            host_start=(sx - 200.0, alt_y, sz + 170.0),
            host_vel=(175.0, 0.0, 0.0),
            host_yaw_rate=-18.0,
            client_pos=(sx, alt_y, sz),
            lead_sec=2.4,
        )
        cluster.cmd('Client', 'track_aim', enabled=True, target=1, lead=True, ballisticDrop=True, missMeters=0.0)
        _wait_until_host_time(cluster, t2 + 0.65)

        st_b2 = cluster.all_cmd('status')
        h_hp_b2 = _host_hp(st_b2, 'Host')
        c_ammo_b2 = _client_ammo(st_b2, 'Client')

        cluster.cmd('Client', 'gun', seconds=0.75)
        _wait_until_host_time(cluster, t2 + 2.45)

        cluster.cmd('Client', 'track_aim', enabled=False)
        for role in cluster.roles:
            try:
                cluster.cmd(role, 'test_motion', enabled=False)
            except Exception:
                pass

        st_a2 = _wait_both(
            cluster,
            lambda s: (
                _host_hp(s, 'Host') == _host_hp(s, 'Client')
                and _client_ammo(s, 'Host') == _client_ammo(s, 'Client')
            ),
            timeout=6.0,
        )
        h_hp_h2 = _host_hp(st_a2, 'Host')
        h_hp_c2 = _host_hp(st_a2, 'Client')
        c_ammo_h2 = _client_ammo(st_a2, 'Host')
        c_ammo_c2 = _client_ammo(st_a2, 'Client')
        dmg2 = max(0, h_hp_b2 - h_hp_h2)
        rounds2 = max(0, c_ammo_b2 - c_ammo_h2)

        checks.add('lagcomp_break_turn_200ms.turning_hits_and_damage',
                   dmg2, '>=', 60, 'hp',
                   phase='lagcomp_break_turn_200ms',
                   hint=f'200ms RTT -18 deg/s break-turn burst dealt only {dmg2} HP damage (HP {h_hp_b2}->H:{h_hp_h2}/C:{h_hp_c2}, rounds={rounds2}).')
        checks.add('lagcomp_break_turn_200ms.hp_and_ammo_parity',
                   1 if (h_hp_h2 == h_hp_c2 and c_ammo_h2 == c_ammo_c2 and rounds2 >= 8) else 0, '==', 1, 'flag',
                   phase='lagcomp_break_turn_200ms',
                   hint=f'Parity failed after 200ms break-turn burst (HP H:{h_hp_h2}/C:{h_hp_c2}, ammo H:{c_ammo_h2}/C:{c_ammo_c2}).')
        phase_summaries['lagcomp_break_turn_200ms'] = (
            f'200ms RTT -18deg/s turn: Host HP {h_hp_b2}->H:{h_hp_h2}/C:{h_hp_c2} (-{dmg2} HP, {rounds2} rounds)'
        )

        # ── Phase 3: 200 ms RTT Fairness Check (Intentionally Aiming 28 m Wide -> 0 Ghost Hits) ─
        cluster.telemetry_mark('lagcomp_no_ghost_miss_and_fairness')
        cluster.set_network()
        _respawn_if_needed(cluster, 'Host', 1, hp_threshold=499)
        time.sleep(0.4)

        cluster.set_network(delay_ms=100, jitter_ms=12, loss=0.02, duplicate=0.01)
        time.sleep(0.6)

        t3 = _stage_passing_run(
            cluster, sx, alt_y, sz,
            host_start=(sx - 200.0, alt_y, sz + 175.0),
            host_vel=(180.0, 0.0, 0.0),
            host_yaw_rate=0.0,
            client_pos=(sx, alt_y, sz),
            lead_sec=2.0,
        )
        # Deliberately miss 28 m ABOVE target to prove lag compensation never inflates hitboxes.
        cluster.cmd('Client', 'track_aim', enabled=True, target=1, lead=True, ballisticDrop=True, missMeters=28.0)
        _wait_until_host_time(cluster, t3 + 0.65)

        st_b3 = cluster.all_cmd('status')
        h_hp_b3 = _host_hp(st_b3, 'Host')
        cluster.cmd('Client', 'gun', seconds=0.45)
        _wait_until_host_time(cluster, t3 + 2.15)

        cluster.cmd('Client', 'track_aim', enabled=False)
        for role in cluster.roles:
            try:
                cluster.cmd(role, 'test_motion', enabled=False)
            except Exception:
                pass
        cluster.set_network()

        bs_end = cluster.cmd('Client', 'bullet_status') or {}
        max_ttl = float(((bs_end.get('gun') or {}).get('maxTtl')) or 2.5)
        leaked, _ = _wait_bullets_cleared(cluster, timeout=max_ttl + 2.5)
        st_a3 = cluster.all_cmd('status')
        h_hp_h3 = _host_hp(st_a3, 'Host')
        h_hp_c3 = _host_hp(st_a3, 'Client')

        checks.add('lagcomp_no_ghost_miss_and_fairness.zero_ghost_hits_when_aiming_wide',
                   1 if (h_hp_h3 == h_hp_b3 and h_hp_c3 == h_hp_b3) else 0, '==', 1, 'flag',
                   phase='lagcomp_no_ghost_miss_and_fairness',
                   hint=f'Wide off-target burst (28 m offset) caused unexpected damage (HP {h_hp_b3}->H:{h_hp_h3}/C:{h_hp_c3})!')
        checks.add('lagcomp_no_ghost_miss_and_fairness.zero_leaked_bullets',
                   leaked, '==', 0, 'bullets',
                   phase='lagcomp_no_ghost_miss_and_fairness',
                   hint=f'{leaked} pooled bullets remained active after high-ping scenario.')
        phase_summaries['lagcomp_no_ghost_miss_and_fairness'] = (
            f'28m wide miss check: Host HP {h_hp_b3}->H:{h_hp_h3}/C:{h_hp_c3} (0 ghost hits), leaked={leaked}'
        )
    finally:
        cluster.set_network()
        try:
            cluster.cmd('Client', 'track_aim', enabled=False)
        except Exception:
            pass
        if capture_video:
            for role in ('Host', 'Client'):
                try:
                    cluster.cmd(role, 'video_capture', op='stop')
                except Exception:
                    pass
        for role in cluster.roles:
            try:
                cluster.cmd(role, 'test_motion', enabled=False)
            except Exception:
                pass
        meta, traces = cluster.telemetry_stop()

    host_all = traces['Host']['samples']
    client_all = traces['Client']['samples']
    gh = _health_stats(host_all)
    gc = _health_stats(client_all)
    checks.add('global.host_dt_p95', gh['dt_ms']['p95'] or 0, '<=', 55.0, 'ms', phase='global', peer='Host',
               hint='Host P95 frame time degraded critically during high_ping_gunnery_lag_comp.')
    checks.add('global.client_dt_p95', gc['dt_ms']['p95'] or 0, '<=', 55.0, 'ms', phase='global', peer='Client',
               hint='Client P95 frame time degraded critically during high_ping_gunnery_lag_comp.')
    checks.add('global.dropped_reliable',
               int(gh.get('dropped_reliable_delta') or 0) + int(gc.get('dropped_reliable_delta') or 0),
               '==', 0, 'packets', phase='global',
               hint='Reliable packets were dropped during high_ping_gunnery_lag_comp.')

    return dict(
        checks=checks,
        metrics=dict(
            phase_summaries=phase_summaries,
            global_health=dict(host=gh, client=gc),
            phases={},
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
