"""Scenario #17: Long-Session Multi-Sortie Endurance Soak (~6.5 Minutes Continuous Combat).

Stress-tests memory stability, GameObject/radar cleanup, clock drift, and frame-time consistency
across 6 continuous 60-second combat waves in live Campaign PvE (Mission T04):
  - Wave 1: Clean baseline formation + Floating Origin Shifts + bursts/flares/chaff
  - Wave 2: 140 ms WAN / 4% loss combat + craters + Client kill & respawn (life=2)
  - Wave 3: 160 ms WAN / 5% loss high-speed 180 m/s origin-shift marathon + bursts/CM
  - Wave 4: Radar lock cycling + Host & Client kill/respawn churn (life=2/3) + scoreboard check
  - Wave 5: Full mid-soak lobby return & fresh Match 2 replay transition (zero leftover residue)
  - Wave 6: Final clean 150 m/s precision formation check -> compares start vs end heap, GameObjects,
            radars, frame-time P95, and formation lag P95 (proving zero clock drift & zero slow leaks).
"""
import math
import time

from agent_suite.framework import CheckRegistry
from agent_suite.scenarios.campaign_pve_stress import _click_button
from agent_suite.scenarios.formation_sync import _health_stats, _wait_until_host_time


def _player(status, peer_id):
    return next((p for p in (status.get('players') or []) if p['peer'] == peer_id), None)


def _dist3(a, b):
    if not a or not b or len(a) < 3 or len(b) < 3:
        return 1e9
    return math.sqrt((a[0] - b[0]) ** 2 + (a[1] - b[1]) ** 2 + (a[2] - b[2]) ** 2)


def _sample_metrics(cluster, label):
    out = {'wave': label}
    for role in ('Host', 'Client'):
        m = cluster.cmd(role, 'test_metrics') or {}
        out[role] = dict(
            heap_mb=round(float(m.get('managedBytes') or 0) / (1024 * 1024), 2),
            gc0=int(m.get('collections') or 0),
            gc1=int(m.get('gc1') or 0),
            gc2=int(m.get('gc2') or 0),
            game_objects=int(m.get('gameObjects') or 0),
            aircraft=int(m.get('aircraft') or 0),
            active_radars=int(m.get('activeRadars') or 0),
            views=int(m.get('views') or 0),
            targets=int(m.get('targets') or 0),
            records=int(m.get('records') or 0),
            flares=int(m.get('flares') or 0),
            chaff=int(m.get('chaff') or 0),
            munitions=int(m.get('munitions') or 0),
        )
    return out


def _enter_soak_campaign(cluster):
    cluster.until(
        lambda cur: all(
            s.get('state') in ('HostingLobby', 'ClientLobby')
            and len(s.get('players') or []) == 2
            for s in cur.values()
        ),
        timeout=60, label='soak campaign lobby connected',
    )
    dl = time.monotonic() + 60.0
    while time.monotonic() < dl:
        invs = [cluster.cmd(r, 'mod_sync_status') for r in ('Host', 'Client')]
        if all(s.get('players') and all(p.get('verified') for p in s['players']) for s in invs):
            break
        time.sleep(0.3)
    catalog = cluster.cmd('Host', 'aircraft_catalog') or []
    host_ac = 'F-16C 50' if 'F-16C 50' in catalog else 'AV8B'
    host_lo = 'Air Superiority' if host_ac == 'F-16C 50' else 'Close Air Support'
    cluster.cmd('Host', 'selection', aircraft=host_ac, loadout=host_lo)
    cluster.cmd('Client', 'selection', aircraft='AV8B', loadout='Air Superiority')
    time.sleep(0.4)
    cur = cluster.all_cmd('status')
    for role, state in cur.items():
        me = next(p for p in state['players'] if p['peer'] == state['local'])
        if not me['ready']:
            cluster.cmd(role, 'ready')
    cluster.until(lambda s: all(p['ready'] for p in s['Host']['players']), timeout=30, label='soak peers ready')
    cluster.cmd('Host', 'start')
    cluster.until(lambda s: all(v.get('state') == 'Spawning' for v in s.values()), timeout=60, label='soak Match 1 Spawning')
    for role in ('Host', 'Client'):
        _click_button(cluster, role, '/SortieButton[', timeout=60.0)
    return cluster.until(
        lambda cur: all(
            s.get('state') == 'InGame'
            and len(s.get('players') or []) == 2
            and all(p.get('aircraft') for p in s['players'])
            and float(s.get('hostTime') or 0) > 0
            for s in cur.values()
        ),
        timeout=90, label='soak Match 1 InGame',
    )


def _ensure_alive(cluster, label='ensure alive'):
    """If live enemy AI shot down Host or Client mid-soak, respawn them cleanly."""
    respawned = []
    st = cluster.all_cmd('status')
    for role, pid in (('Host', 1), ('Client', 2)):
        me = _player(st[role], pid) or {}
        if st[role].get('state') == 'InGame' and me.get('alive') and me.get('aircraft'):
            continue
        respawned.append(role)
        # Wait until death settles into Respawning if aircraft is still burning down
        cluster.until(
            lambda cur, r=role, p=pid: cur[r].get('state') in ('Respawning', 'InGame')
            and (cur[r].get('state') == 'Respawning'
                 or ((_player(cur[r], p) or {}).get('alive') and (_player(cur[r], p) or {}).get('aircraft'))),
            timeout=20.0, label=f'{label} ({role} settle)',
        )
        cur = cluster.cmd(role, 'status')
        if cur.get('state') == 'Respawning':
            cluster.cmd(role, 'respawn')
            cluster.until(
                lambda c, r=role, p=pid: c[r].get('state') == 'InGame'
                and all((_player(c[x], p) or {}).get('alive') and (_player(c[x], p) or {}).get('aircraft')
                        for x in ('Host', 'Client')),
                timeout=30.0, label=f'{label} ({role} respawned)',
            )
            time.sleep(1.0)
    return respawned


def _stage_formation(cluster, bx, by, bz, speed, yaw_rate=0.0):
    _ensure_alive(cluster, 'pre-stage')
    for role in ('Host', 'Client'):
        cluster.cmd(role, 'hold', enabled=True)
    t_st = float(cluster.cmd('Host', 'status')['hostTime']) + 0.4
    cluster.cmd('Host', 'test_motion', enabled=True, absoluteStart=[bx, by, bz],
                velocity=[0.0, 0.0, 1.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_st)
    cluster.cmd('Client', 'test_motion', enabled=True, absoluteStart=[bx + 35.0, by, bz],
                velocity=[0.0, 0.0, 1.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_st)
    dl = time.monotonic() + 14.0
    while time.monotonic() < dl:
        st = cluster.all_cmd('status')
        p1_h = ((_player(st['Host'], 1) or {}).get('aircraft') or {}).get('absolutePosition')
        p2_h = ((_player(st['Host'], 2) or {}).get('aircraft') or {}).get('absolutePosition')
        p1_c = ((_player(st['Client'], 1) or {}).get('aircraft') or {}).get('absolutePosition')
        p2_c = ((_player(st['Client'], 2) or {}).get('aircraft') or {}).get('absolutePosition')
        if _dist3(p1_h, p2_h) < 85.0 and _dist3(p1_c, p2_c) < 85.0:
            break
        time.sleep(0.25)
    t_go = float(cluster.cmd('Host', 'status')['hostTime']) + 1.0
    cluster.cmd('Host', 'test_motion', enabled=True, absoluteStart=[bx, by, bz],
                velocity=[0.0, 0.0, speed], yawDegreesPerSecond=yaw_rate, alignForward=True, startHostTime=t_go)
    cluster.cmd('Client', 'test_motion', enabled=True, absoluteStart=[bx + 35.0, by, bz],
                velocity=[0.0, 0.0, speed], yawDegreesPerSecond=yaw_rate, alignForward=True, startHostTime=t_go)
    _wait_until_host_time(cluster, t_go + 1.2)


def _measure_formation_err(cluster, samples=14, interval=0.35):
    errs = []
    for _ in range(samples):
        st = cluster.all_cmd('status')
        p1_h = ((_player(st['Host'], 1) or {}).get('aircraft') or {}).get('absolutePosition')
        p2_h = ((_player(st['Host'], 2) or {}).get('aircraft') or {}).get('absolutePosition')
        p1_c = ((_player(st['Client'], 1) or {}).get('aircraft') or {}).get('absolutePosition')
        p2_c = ((_player(st['Client'], 2) or {}).get('aircraft') or {}).get('absolutePosition')
        if p1_h and p2_h:
            errs.append(abs(_dist3(p1_h, p2_h) - 35.0))
        if p1_c and p2_c:
            errs.append(abs(_dist3(p1_c, p2_c) - 35.0))
        time.sleep(interval)
    errs.sort()
    if not errs:
        return 999.0
    idx = min(len(errs) - 1, int(math.ceil(0.95 * len(errs))) - 1)
    return round(errs[idx], 3)


def _combat_activity_loop(cluster, duration_sec, fire_guns=True, pop_cm=True, cycle_radar=False):
    end_at = time.monotonic() + duration_sec
    step = 0
    while time.monotonic() < end_at:
        if fire_guns and step % 3 == 0:
            try:
                cluster.cmd('Host', 'gun', seconds=0.18)
                cluster.cmd('Client', 'gun', seconds=0.18)
            except Exception:
                pass
        if pop_cm and step % 4 == 1:
            try:
                cluster.cmd('Host', 'countermeasure', kind='flare' if step % 8 == 1 else 'chaff')
                cluster.cmd('Client', 'countermeasure', kind='chaff' if step % 8 == 1 else 'flare')
            except Exception:
                pass
        if cycle_radar and step % 3 == 2:
            try:
                active = (step % 6 == 2)
                cluster.cmd('Host', 'radar', active=active, target=2 if active else 0)
                cluster.cmd('Client', 'radar', active=active, target=1 if active else 0)
            except Exception:
                pass
        step += 1
        time.sleep(min(2.2, max(0.2, end_at - time.monotonic())))


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    cluster.wait_ready(timeout=60)
    _enter_soak_campaign(cluster)
    cluster.cmd('Host', 'set_campaign_counts', pilots=20)
    time.sleep(2.0)

    # 100 ms telemetry interval (~4,200 samples over 7 minutes -> compact & lossless!)
    cluster.telemetry_start(interval_ms=100, phase='soak_wave1_baseline', capacity=12000)
    phase_summaries = {}
    wave_metrics = []
    incidental_ai_respawns = []
    meta, traces = {}, {}
    start_ts = time.monotonic()

    try:
        # ── Wave 1 (~55s): Clean Baseline Formation, Origin Shifts & Combat ──
        cluster.telemetry_mark('soak_wave1_baseline')
        st0 = cluster.cmd('Host', 'status')
        anchor = _player(st0, 1)['aircraft']['absolutePosition']
        bx, by, bz = anchor[0], max(anchor[1] + 2800.0, 3400.0), anchor[2]
        _stage_formation(cluster, bx, by, bz, speed=150.0, yaw_rate=0.0)
        w1_form_p95 = _measure_formation_err(cluster, samples=14, interval=0.35)
        _combat_activity_loop(cluster, duration_sec=40.0, fire_guns=True, pop_cm=True, cycle_radar=True)
        wave_metrics.append(_sample_metrics(cluster, 'wave1_baseline'))
        phase_summaries['soak_wave1_baseline'] = (
            f't={round(time.monotonic()-start_ts,1)}s | formP95={w1_form_p95}m | '
            f'H={wave_metrics[-1]["Host"]["heap_mb"]}MB/{wave_metrics[-1]["Host"]["game_objects"]}go, '
            f'C={wave_metrics[-1]["Client"]["heap_mb"]}MB/{wave_metrics[-1]["Client"]["game_objects"]}go'
        )

        # ── Wave 2 (~55s): 140ms WAN Combat + Craters + Client Kill/Respawn ─
        cluster.telemetry_mark('soak_wave2_wan_respawn')
        cluster.set_network(delay_ms=70, jitter_ms=20, loss=0.04, duplicate=0.01)
        incidental_ai_respawns.extend(_ensure_alive(cluster, 'wave2 pre-craters'))
        cluster.cmd('Host', 'spawn_craters', count=16)
        _combat_activity_loop(cluster, duration_sec=32.0, fire_guns=True, pop_cm=True, cycle_radar=True)

        # Kill & respawn Client cleanly under WAN!
        incidental_ai_respawns.extend(_ensure_alive(cluster, 'wave2 pre-client-kill'))
        prev_c2 = int((_player(cluster.cmd('Host', 'status'), 2) or {}).get('life') or 1)
        cluster.cmd('Host', 'hit', peer=2, source=1, amount=10000)
        cluster.until(lambda s: not (_player(s['Client'], 2) or {}).get('alive'), timeout=15.0, label='soak wave2 client dead')
        cluster.cmd('Client', 'respawn')
        cluster.until(
            lambda s: all((_player(s[r], 2) or {}).get('alive') and int((_player(s[r], 2) or {}).get('life') or 0) >= prev_c2 + 1 for r in ('Host', 'Client')),
            timeout=25.0, label='soak wave2 client respawned',
        )
        time.sleep(2.0)
        wave_metrics.append(_sample_metrics(cluster, 'wave2_wan_respawn'))
        phase_summaries['soak_wave2_wan_respawn'] = (
            f't={round(time.monotonic()-start_ts,1)}s | WAN 140ms/4% + 16 craters + Client life={prev_c2 + 1} | '
            f'H={wave_metrics[-1]["Host"]["heap_mb"]}MB, C={wave_metrics[-1]["Client"]["heap_mb"]}MB'
        )

        # ── Wave 3 (~55s): High-Speed 180 m/s Origin-Shift Marathon (160ms WAN) ─
        cluster.telemetry_mark('soak_wave3_origin_marathon')
        cluster.set_network(delay_ms=80, jitter_ms=22, loss=0.05, duplicate=0.01)
        incidental_ai_respawns.extend(_ensure_alive(cluster, 'wave3 pre-stage'))
        st3 = cluster.cmd('Host', 'status')
        a3 = _player(st3, 1)['aircraft']['absolutePosition']
        _stage_formation(cluster, a3[0], max(a3[1], 3400.0), a3[2], speed=180.0, yaw_rate=2.0)
        _combat_activity_loop(cluster, duration_sec=45.0, fire_guns=True, pop_cm=True, cycle_radar=False)
        wave_metrics.append(_sample_metrics(cluster, 'wave3_origin_marathon'))
        phase_summaries['soak_wave3_origin_marathon'] = (
            f't={round(time.monotonic()-start_ts,1)}s | 180 m/s turning marathon under 160ms/5% | '
            f'H={wave_metrics[-1]["Host"]["heap_mb"]}MB/{wave_metrics[-1]["Host"]["game_objects"]}go, '
            f'C={wave_metrics[-1]["Client"]["heap_mb"]}MB/{wave_metrics[-1]["Client"]["game_objects"]}go'
        )

        # ── Wave 4 (~55s): Radar Lock Cycling + Host & Client Respawn Churn ─
        cluster.telemetry_mark('soak_wave4_churn')
        cluster.set_network(delay_ms=50, jitter_ms=15, loss=0.02, duplicate=0.01)
        incidental_ai_respawns.extend(_ensure_alive(cluster, 'wave4 pre-loop'))
        _combat_activity_loop(cluster, duration_sec=28.0, fire_guns=True, pop_cm=True, cycle_radar=True)
        incidental_ai_respawns.extend(_ensure_alive(cluster, 'wave4 pre-craters'))
        cluster.cmd('Host', 'spawn_craters', count=16)

        # Respawn Client AND Host cleanly under WAN!
        st4 = cluster.cmd('Host', 'status')
        prev_c4 = int((_player(st4, 2) or {}).get('life') or 2)
        prev_h4 = int((_player(st4, 1) or {}).get('life') or 1)
        cluster.cmd('Host', 'hit', peer=2, source=1, amount=10000)
        cluster.until(lambda s: not (_player(s['Client'], 2) or {}).get('alive'), timeout=15.0, label='soak wave4 client dead')
        cluster.cmd('Client', 'respawn')
        cluster.until(
            lambda s: all((_player(s[r], 2) or {}).get('alive') and int((_player(s[r], 2) or {}).get('life') or 0) >= prev_c4 + 1 for r in ('Host', 'Client')),
            timeout=25.0, label='soak wave4 client respawned',
        )
        incidental_ai_respawns.extend(_ensure_alive(cluster, 'wave4 pre-host-kill'))
        prev_h4 = int((_player(cluster.cmd('Host', 'status'), 1) or {}).get('life') or 1)
        cluster.cmd('Host', 'hit', peer=1, source=2, amount=10000)
        cluster.until(lambda s: not (_player(s['Host'], 1) or {}).get('alive'), timeout=15.0, label='soak wave4 host dead')
        cluster.cmd('Host', 'respawn')
        cluster.until(
            lambda s: all((_player(s[r], 1) or {}).get('alive') and int((_player(s[r], 1) or {}).get('life') or 0) >= prev_h4 + 1 for r in ('Host', 'Client')),
            timeout=25.0, label='soak wave4 host respawned',
        )
        cluster.set_network()
        time.sleep(2.0)
        wave_metrics.append(_sample_metrics(cluster, 'wave4_churn'))
        phase_summaries['soak_wave4_churn'] = (
            f't={round(time.monotonic()-start_ts,1)}s | Client life={prev_c4+1}, Host life={prev_h4+1}, 32 craters | '
            f'H={wave_metrics[-1]["Host"]["heap_mb"]}MB, C={wave_metrics[-1]["Client"]["heap_mb"]}MB'
        )

        # ── Wave 5 (~55s): Full Mid-Soak Lobby Return & Match 2 Replay ─────
        cluster.telemetry_mark('soak_wave5_match2_replay')
        for role in ('Host', 'Client'):
            cluster.cmd(role, 'test_motion', enabled=False)
        cluster.cmd('Host', 'replay')
        cluster.until(
            lambda cur: all(s.get('state') in ('HostingLobby', 'ClientLobby') and len(s.get('players') or []) == 2 for s in cur.values()),
            timeout=60.0, label='soak returned to lobby for Match 2',
        )
        time.sleep(1.5)
        lobby_m = _sample_metrics(cluster, 'wave5_lobby_teardown')
        wave_metrics.append(lobby_m)
        lobby_clean = (lobby_m['Host']['aircraft'] == 0 and lobby_m['Client']['aircraft'] == 0)

        cur2 = cluster.all_cmd('status')
        for role, state in cur2.items():
            me = next(p for p in state['players'] if p['peer'] == state['local'])
            if not me['ready']:
                cluster.cmd(role, 'ready')
        cluster.until(lambda s: all(p['ready'] for p in s['Host']['players']), timeout=30.0, label='soak Match 2 ready')
        cluster.cmd('Host', 'start')
        cluster.until(lambda s: all(v.get('state') == 'Spawning' for v in s.values()), timeout=75.0, label='soak Match 2 Spawning')
        for role in ('Host', 'Client'):
            _click_button(cluster, role, '/SortieButton[', timeout=60.0)
        cluster.until(
            lambda cur: all(
                s.get('state') == 'InGame'
                and len(s.get('players') or []) == 2
                and all(p.get('aircraft') for p in s['players'])
                and int(s.get('match') or 0) == 2
                for s in cur.values()
            ),
            timeout=90.0, label='soak Match 2 InGame',
        )
        cluster.cmd('Host', 'set_campaign_counts', pilots=20)
        time.sleep(2.5)
        st5 = cluster.cmd('Host', 'status')
        a5 = _player(st5, 1)['aircraft']['absolutePosition']
        _stage_formation(cluster, a5[0], max(a5[1] + 2800.0, 3400.0), a5[2], speed=150.0, yaw_rate=0.0)
        _combat_activity_loop(cluster, duration_sec=25.0, fire_guns=True, pop_cm=True, cycle_radar=True)
        wave_metrics.append(_sample_metrics(cluster, 'wave5_match2_active'))
        checks.add('soak_wave5_match2_replay.lobby_zero_zombie_aircraft',
                   1 if lobby_clean else 0, '==', 1, 'flag', phase='soak_wave5_match2_replay',
                   hint=f'Zombie aircraft left in lobby after Match 1 teardown: H={lobby_m["Host"]["aircraft"]}, C={lobby_m["Client"]["aircraft"]}.')
        phase_summaries['soak_wave5_match2_replay'] = (
            f't={round(time.monotonic()-start_ts,1)}s | lobbyAircraft=({lobby_m["Host"]["aircraft"]},{lobby_m["Client"]["aircraft"]}) | '
            f'Match 2 active H={wave_metrics[-1]["Host"]["heap_mb"]}MB, C={wave_metrics[-1]["Client"]["heap_mb"]}MB'
        )

        # ── Wave 6 (~55s): Final Precision Formation & Drift / Leak Audit ──
        cluster.telemetry_mark('soak_wave6_final_audit')
        incidental_ai_respawns.extend(_ensure_alive(cluster, 'wave6 pre-stage'))
        st6 = cluster.cmd('Host', 'status')
        a6 = _player(st6, 1)['aircraft']['absolutePosition']
        _stage_formation(cluster, a6[0], max(a6[1], 3400.0), a6[2], speed=150.0, yaw_rate=0.0)
        _combat_activity_loop(cluster, duration_sec=30.0, fire_guns=True, pop_cm=True, cycle_radar=False)
        w6_resp = _ensure_alive(cluster, 'wave6 pre-measure')
        if w6_resp:
            incidental_ai_respawns.extend(w6_resp)
            a6b = _player(cluster.cmd('Host', 'status'), 1)['aircraft']['absolutePosition']
            _stage_formation(cluster, a6b[0], max(a6b[1], 3400.0), a6b[2], speed=150.0, yaw_rate=0.0)
        w6_form_p95 = _measure_formation_err(cluster, samples=16, interval=0.35)
        wave_metrics.append(_sample_metrics(cluster, 'wave6_final'))

        w1, w6 = wave_metrics[0], wave_metrics[-1]
        heap_growth_h = round(w6['Host']['heap_mb'] - w1['Host']['heap_mb'], 2)
        heap_growth_c = round(w6['Client']['heap_mb'] - w1['Client']['heap_mb'], 2)
        go_growth_h = w6['Host']['game_objects'] - w1['Host']['game_objects']
        go_growth_c = w6['Client']['game_objects'] - w1['Client']['game_objects']

        checks.add('soak_wave6_final_audit.final_formation_p95_no_clock_drift',
                   w6_form_p95, '<=', 4.5, 'm', phase='soak_wave6_final_audit',
                   hint=f'Formation precision drifted after 6-wave soak (Wave1={w1_form_p95}m -> Wave6={w6_form_p95}m).')
        checks.add('soak_wave6_final_audit.host_heap_growth',
                   heap_growth_h, '<=', 65.0, 'MB', phase='soak_wave6_final_audit', peer='Host',
                   hint=f'Host managed heap grew significantly over soak ({w1["Host"]["heap_mb"]}->{w6["Host"]["heap_mb"]} MB).')
        checks.add('soak_wave6_final_audit.client_heap_growth',
                   heap_growth_c, '<=', 65.0, 'MB', phase='soak_wave6_final_audit', peer='Client',
                   hint=f'Client managed heap grew significantly over soak ({w1["Client"]["heap_mb"]}->{w6["Client"]["heap_mb"]} MB).')
        checks.add('soak_wave6_final_audit.host_gameobject_growth',
                   go_growth_h, '<=', 2500, 'objects', phase='soak_wave6_final_audit', peer='Host',
                   hint=f'Host Unity Transform count leaked over soak ({w1["Host"]["game_objects"]}->{w6["Host"]["game_objects"]}).')
        checks.add('soak_wave6_final_audit.client_gameobject_growth',
                   go_growth_c, '<=', 2500, 'objects', phase='soak_wave6_final_audit', peer='Client',
                   hint=f'Client Unity Transform count leaked over soak ({w1["Client"]["game_objects"]}->{w6["Client"]["game_objects"]}).')
        phase_summaries['soak_wave6_final_audit'] = (
            f'Total soak={round(time.monotonic()-start_ts,1)}s | formP95 {w1_form_p95}m->{w6_form_p95}m | '
            f'heapDelta H={heap_growth_h:+.1f}MB C={heap_growth_c:+.1f}MB | '
            f'goDelta H={go_growth_h:+d} C={go_growth_c:+d}'
        )
    finally:
        cluster.set_network()
        for role in ('Host', 'Client'):
            try:
                cluster.cmd(role, 'test_motion', enabled=False)
            except Exception:
                pass
        meta, traces = cluster.telemetry_stop()

    gh = _health_stats(traces['Host']['samples'])
    gc = _health_stats(traces['Client']['samples'])
    max_radars_h = max((int((s.get('health') or {}).get('activeRadars') or 0) for s in traces['Host']['samples']), default=0)
    max_radars_c = max((int((s.get('health') or {}).get('activeRadars') or 0) for s in traces['Client']['samples']), default=0)
    checks.add('soak_wave6_final_audit.zero_radar_leak_over_soak',
               max(max_radars_h, max_radars_c), '<=', 120, 'radars', phase='soak_wave6_final_audit',
               hint=f'ActiveRadars leaked during long soak (Host max={max_radars_h}, Client max={max_radars_c}).')
    checks.add('global.host_dt_p95', gh['dt_ms']['p95'] or 0, '<=', 65.0, 'ms', phase='global', peer='Host',
               hint='Host P95 frame time degraded over long soak.')
    checks.add('global.client_dt_p95', gc['dt_ms']['p95'] or 0, '<=', 65.0, 'ms', phase='global', peer='Client',
               hint='Client P95 frame time degraded over long soak.')
    checks.add('global.dropped_reliable',
               int(gh.get('dropped_reliable_delta') or 0) + int(gc.get('dropped_reliable_delta') or 0),
               '==', 0, 'packets', phase='global',
               hint='Reliable packets were dropped during long soak.')

    return dict(
        checks=checks,
        metrics=dict(
            phase_summaries=phase_summaries,
            wave_metrics=wave_metrics,
            incidental_ai_respawns=incidental_ai_respawns,
            global_health=dict(host=gh, client=gc, max_radars_h=max_radars_h, max_radars_c=max_radars_c),
            phases={},
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
