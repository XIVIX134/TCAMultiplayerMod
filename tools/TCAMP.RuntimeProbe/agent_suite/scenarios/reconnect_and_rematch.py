"""Scenario #5: reconnect_and_rematch — Mid-match disconnect/reconnect state preservation, return-to-lobby teardown & Match 2 reset.

Exercises four AAA session-lifecycle & recovery phases across 2 real headless game instances:
  1. match1_combat_state_seed       : Damage Client (500 -> 370 HP), expend flares/gun ammo, confirm canonical parity
  2. mid_match_disconnect_reconnect : Disable mid-session joins, hard-disconnect Client, reconnect & rejoin SAME Match 1 + SAME LifeId with preserved HP/ammo + formation flight
  3. return_to_lobby_clean_teardown : Host returns both peers to lobby -> verify zero zombie aircraft & zero leaked world records
  4. match2_fresh_rematch_isolation : Launch Match 2 -> verify MatchId==2, fresh LifeId, full 500 HP, restored flares/ammo & clean formation flight
"""
import time
from agent_suite.framework import CheckRegistry
from agent_suite.scenarios.formation_sync import (
    FORMATION_GAP_M,
    _analyze_same_frame_formation,
    _analyze_world_coordinate_error,
    _health_stats,
    _max_replica_continuity_jump,
    _start_formation_leg,
    _wait_until_host_time,
)


def _player(status, peer_id):
    return next((p for p in (status.get('players') or []) if p['peer'] == peer_id), None)


def _wait_role(cluster, role, predicate, timeout=20.0, interval=0.3):
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        last = cluster.cmd(role, 'status')
        if predicate(last):
            return last
        time.sleep(interval)
    return last


def _wait_both(cluster, predicate, timeout=25.0, interval=0.35):
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        last = cluster.all_cmd('status')
        if predicate(last):
            return last
        time.sleep(interval)
    return last


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    flight = cluster.start_dogfight_flight(
        aircraft='AV8B', loadout='Air Superiority', spawn=0, airfield='ToramaruAirfield',
    )

    cluster.telemetry_start(interval_ms=50, phase='match1_setup', capacity=10000)
    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        cluster.cmd('Host', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=FORMATION_GAP_M * 0.5, backDist=68.0, upDist=21.0, lookAhead=6.0, fov=50.0)
        cluster.cmd('Client', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=-FORMATION_GAP_M * 0.5, backDist=68.0, upDist=21.0, lookAhead=6.0, fov=50.0)
    host_ac0 = _player(flight['Host'], 1)['aircraft']
    sx, sy, sz = [float(v) for v in host_ac0['absolutePosition']]
    cruise_y = sy + 280.0
    phase_summaries = {}
    reconnect_form_window = None
    match2_form_window = None

    try:
        # Lift both aircraft cleanly above airfield before seeding Match 1 state.
        stage_t0 = _start_formation_leg(
            cluster,
            host_start=(sx, cruise_y, sz),
            client_start=(sx + FORMATION_GAP_M, cruise_y, sz),
            host_vel=(0.0, 0.0, 1.0),
            client_vel=(0.0, 0.0, 1.0),
            yaw_rate=0.0,
            lead_sec=2.4,
        )
        _wait_until_host_time(cluster, stage_t0 + 0.4)
        for role in cluster.roles:
            cluster.cmd(role, 'hold', enabled=True)
        time.sleep(0.4)

        # ── Phase 1: Seed Match 1 Canonical Damage, Ammo & Flares ──────────
        cluster.telemetry_mark('match1_combat_state_seed')
        pre_seed = cluster.all_cmd('status')
        m1_match_id = int(pre_seed['Host']['match'])
        m1_life_id = int(_player(pre_seed['Host'], 2)['life'])
        m1_flares_init = int(_player(pre_seed['Client'], 2)['aircraft']['flares'])
        m1_gun_init = int(_player(pre_seed['Client'], 2)['aircraft']['gunAmmo'])

        # Host deals non-lethal 130 damage to Client (500 -> 370 HP, safely above 300 HP critical burn).
        cluster.cmd('Host', 'hit', peer=2, source=1, amount=130)
        cluster.cmd('Client', 'countermeasure', kind='flare')
        time.sleep(0.25)
        cluster.cmd('Client', 'countermeasure', kind='flare')
        time.sleep(0.25)
        cluster.cmd('Client', 'gun_once')

        seeded = _wait_both(
            cluster,
            lambda st: (
                int(_player(st['Host'], 2)['aircraft']['hp']) == 370
                and int(_player(st['Client'], 2)['aircraft']['hp']) == 370
                and int(_player(st['Host'], 2)['aircraft']['flares']) == int(_player(st['Client'], 2)['aircraft']['flares'])
                and int(_player(st['Host'], 2)['aircraft']['flares']) <= m1_flares_init - 2
                and int(_player(st['Host'], 2)['aircraft']['gunAmmo']) == int(_player(st['Client'], 2)['aircraft']['gunAmmo'])
                and int(_player(st['Host'], 2)['aircraft']['gunAmmo']) < m1_gun_init
            ),
            timeout=10.0, interval=0.3,
        )
        seeded_hp_h = int(_player(seeded['Host'], 2)['aircraft']['hp'])
        seeded_hp_c = int(_player(seeded['Client'], 2)['aircraft']['hp'])
        seeded_flares = int(_player(seeded['Host'], 2)['aircraft']['flares'])
        seeded_gun = int(_player(seeded['Host'], 2)['aircraft']['gunAmmo'])

        checks.add('match1_combat_state_seed.damage_parity', abs(seeded_hp_h - 370) + abs(seeded_hp_c - 370), '==', 0, 'hp',
                   phase='match1_combat_state_seed',
                   hint='Non-lethal Match 1 seed hit did not converge to 370 HP on both Host and Client.')
        checks.add('match1_combat_state_seed.ammo_spent_parity',
                   1 if (seeded_flares <= m1_flares_init - 2 and seeded_gun < m1_gun_init) else 0, '==', 1, 'flag',
                   phase='match1_combat_state_seed',
                   hint='Flare/gun consumption did not sync before disconnect.')
        phase_summaries['match1_combat_state_seed'] = (
            f'match={m1_match_id}, life={m1_life_id}, HP H={seeded_hp_h}/C={seeded_hp_c}, flares={seeded_flares}, gun={seeded_gun}'
        )

        # ── Phase 2: Mid-Match Disconnect & Reserved-Pilot Reconnect ───────
        cluster.telemetry_mark('mid_match_disconnect_reconnect')
        # Disable new mid-session entrants: returning reserved player MUST still be admitted!
        cluster.cmd('Host', 'allow_mid_join', enabled=False)
        time.sleep(0.3)

        # Hard-disconnect Client and confirm Host observes disconnect while keeping Client's reserved slot.
        cluster.cmd('Client', 'disconnect')
        host_after_disc = _wait_role(
            cluster, 'Host',
            lambda st: _player(st, 2) is not None and not _player(st, 2)['connected'],
            timeout=15.0, interval=0.3,
        )
        host_reserved = _player(host_after_disc, 2)
        checks.add('mid_match_disconnect_reconnect.host_preserves_reserved_pilot',
                   1 if (host_reserved is not None and not host_reserved['connected'] and int(host_reserved['life']) == m1_life_id) else 0,
                   '==', 1, 'flag', phase='mid_match_disconnect_reconnect', peer='Host',
                   hint='Host did not retain disconnected player reservation / LifeId.')

        # Reconnect Client back into the session and wait until mod verification AND
        # HostGameInProgress/CanJoinRunningMission are complete before calling join_mission!
        cluster.cmd('Client', 'reconnect')
        _wait_both(
            cluster,
            lambda st: (
                st['Client'].get('state') == 'ClientLobby'
                and bool(st['Client'].get('canJoinRunningMission'))
                and _player(st['Client'], 2) is not None
                and bool(_player(st['Client'], 2).get('connected'))
                and bool(_player(st['Client'], 2).get('modsVerified'))
                and _player(st['Host'], 2) is not None
                and bool(_player(st['Host'], 2).get('connected'))
                and bool(_player(st['Host'], 2).get('modsVerified'))
            ),
            timeout=25.0, interval=0.35,
        )
        cluster.cmd('Client', 'join_mission')

        rejoined = _wait_both(
            cluster,
            lambda st: (
                st['Client'].get('state') == 'InGame'
                and _player(st['Client'], 2) is not None
                and _player(st['Client'], 2).get('aircraft') is not None
                and _player(st['Client'], 1) is not None
                and _player(st['Client'], 1).get('aircraft') is not None
                and _player(st['Host'], 2) is not None
                and _player(st['Host'], 2).get('aircraft') is not None
            ),
            timeout=30.0, interval=0.4,
        )
        rejoin_state_c = rejoined['Client'].get('state')
        rejoin_match_c = int(rejoined['Client'].get('match') or 0)
        rejoin_life_c = int((_player(rejoined['Client'], 2) or {}).get('life') or 0)
        rejoin_life_h = int((_player(rejoined['Host'], 2) or {}).get('life') or 0)
        rejoin_ac_c = (_player(rejoined['Client'], 2) or {}).get('aircraft') or {}
        rejoin_ac_h = (_player(rejoined['Host'], 2) or {}).get('aircraft') or {}
        rejoin_hp_c = int(rejoin_ac_c.get('hp') or -1)
        rejoin_hp_h = int(rejoin_ac_h.get('hp') or -1)
        rejoin_flares_c = int(rejoin_ac_c.get('flares') or -1)
        rejoin_gun_c = int(rejoin_ac_c.get('gunAmmo') or -1)
        tm_h = cluster.cmd('Host', 'test_metrics')
        tm_c = cluster.cmd('Client', 'test_metrics')

        checks.add('mid_match_disconnect_reconnect.client_rejoined_ingame',
                   1 if (rejoin_state_c == 'InGame' and rejoin_match_c == m1_match_id) else 0, '==', 1, 'flag',
                   phase='mid_match_disconnect_reconnect', peer='Client',
                   hint='Returning reserved client failed to rejoin running match with AllowMidSessionJoin=false.')
        checks.add('mid_match_disconnect_reconnect.same_life_preserved',
                   1 if (rejoin_life_c == m1_life_id and rejoin_life_h == m1_life_id) else 0, '==', 1, 'flag',
                   phase='mid_match_disconnect_reconnect',
                   hint='Reconnecting living pilot did not preserve the exact canonical LifeId.')
        checks.add('mid_match_disconnect_reconnect.canonical_damage_preserved',
                   abs(rejoin_hp_c - 370) + abs(rejoin_hp_h - 370), '==', 0, 'hp',
                   phase='mid_match_disconnect_reconnect',
                   hint='Reconnected aircraft reset HP to 500 or diverged instead of preserving canonical 370 HP!')
        checks.add('mid_match_disconnect_reconnect.canonical_ammo_preserved',
                   abs(rejoin_flares_c - seeded_flares) + abs(rejoin_gun_c - seeded_gun), '==', 0, 'rounds',
                   phase='mid_match_disconnect_reconnect', peer='Client',
                   hint='Reconnected aircraft did not restore canonical flare/gun ammo totals.')
        checks.add('mid_match_disconnect_reconnect.zero_zombie_aircraft',
                   max(int(tm_h['aircraft']), int(tm_c['aircraft'])), '<=', 2, 'aircraft',
                   phase='mid_match_disconnect_reconnect',
                   hint='Reconnect leaked duplicate UniAircraft instances.')

        # Fly 4.5s of formation immediately after reconnect to verify resumed SOTA motion sync!
        if rejoin_state_c == 'InGame' and (_player(rejoined['Client'], 2) or {}).get('aircraft') is not None:
            for role in cluster.roles:
                cluster.cmd(role, 'hold', enabled=True)
            rec_t0 = _start_formation_leg(
                cluster,
                host_start=(sx, cruise_y, sz + 300.0),
                client_start=(sx + FORMATION_GAP_M, cruise_y, sz + 300.0),
                host_vel=(0.0, 0.0, 150.0),
                client_vel=(0.0, 0.0, 150.0),
                yaw_rate=0.0,
                lead_sec=2.4,
            )
            _wait_until_host_time(cluster, rec_t0 + 5.0)
            reconnect_form_window = (rec_t0 + 1.0, rec_t0 + 4.8)
        phase_summaries['mid_match_disconnect_reconnect'] = (
            f'rejoined match={rejoin_match_c}, life={rejoin_life_c}, HP H={rejoin_hp_h}/C={rejoin_hp_c}, '
            f'flares={rejoin_flares_c}, gun={rejoin_gun_c}, live_ac H={tm_h["aircraft"]}/C={tm_c["aircraft"]}'
        )

        # ── Phase 3: Return to Lobby & Clean Teardown ──────────────────────
        cluster.telemetry_mark('return_to_lobby_clean_teardown')
        for role in cluster.roles:
            cluster.cmd(role, 'test_motion', enabled=False)
        cluster.cmd('Host', 'return')

        in_lobby = _wait_both(
            cluster,
            lambda st: (
                st['Host'].get('state') == 'HostingLobby'
                and st['Client'].get('state') == 'ClientLobby'
            ),
            timeout=25.0, interval=0.4,
        )
        time.sleep(1.0)
        in_lobby = cluster.all_cmd('status')
        tm_lobby_h = cluster.cmd('Host', 'test_metrics')
        tm_lobby_c = cluster.cmd('Client', 'test_metrics')
        lobby_records = len(in_lobby['Host'].get('records') or []) + len(in_lobby['Client'].get('records') or [])
        lobby_ac = int(tm_lobby_h['aircraft']) + int(tm_lobby_c['aircraft'])

        checks.add('return_to_lobby_clean_teardown.both_in_lobby',
                   1 if (in_lobby['Host'].get('state') == 'HostingLobby' and in_lobby['Client'].get('state') == 'ClientLobby') else 0,
                   '==', 1, 'flag', phase='return_to_lobby_clean_teardown',
                   hint='Host and Client did not cleanly return to lobby state.')
        checks.add('return_to_lobby_clean_teardown.zero_leaked_aircraft', lobby_ac, '==', 0, 'aircraft',
                   phase='return_to_lobby_clean_teardown',
                   hint='Return-to-lobby leaked UniAircraft objects in the scene!')
        checks.add('return_to_lobby_clean_teardown.zero_leaked_world_records', lobby_records, '==', 0, 'records',
                   phase='return_to_lobby_clean_teardown',
                   hint='Return-to-lobby did not reset ReplicatedWorld records to empty.')
        phase_summaries['return_to_lobby_clean_teardown'] = (
            f'states H={in_lobby["Host"].get("state")}/C={in_lobby["Client"].get("state")}, '
            f'leaked_ac={lobby_ac}, leaked_records={lobby_records}'
        )

        # ── Phase 4: Match 2 Fresh Rematch & Clean Scope Isolation ─────────
        cluster.telemetry_mark('match2_fresh_rematch_isolation')
        cluster.cmd('Client', 'ready')
        _wait_role(
            cluster, 'Host',
            lambda st: _player(st, 2) is not None and _player(st, 2).get('ready'),
            timeout=12.0, interval=0.3,
        )
        cluster.cmd('Host', 'start')

        m2 = _wait_both(
            cluster,
            lambda st: (
                st['Host'].get('state') == 'InGame'
                and st['Client'].get('state') == 'InGame'
                and int(st['Host'].get('match') or 0) == m1_match_id + 1
                and int(st['Client'].get('match') or 0) == m1_match_id + 1
                and all(
                    _player(st[r], pid) is not None and _player(st[r], pid).get('aircraft') is not None
                    for r in ('Host', 'Client') for pid in (1, 2)
                )
            ),
            timeout=45.0, interval=0.5,
        )
        m2_match_h = int(m2['Host'].get('match') or 0)
        m2_match_c = int(m2['Client'].get('match') or 0)
        m2_hp_c = int(((_player(m2['Client'], 2) or {}).get('aircraft') or {}).get('hp') or -1)
        m2_hp_h = int(((_player(m2['Host'], 2) or {}).get('aircraft') or {}).get('hp') or -1)
        m2_flares_c = int(((_player(m2['Client'], 2) or {}).get('aircraft') or {}).get('flares') or -1)
        m2_gun_c = int(((_player(m2['Client'], 2) or {}).get('aircraft') or {}).get('gunAmmo') or -1)
        tm_m2_h = cluster.cmd('Host', 'test_metrics')
        tm_m2_c = cluster.cmd('Client', 'test_metrics')

        checks.add('match2_fresh_rematch_isolation.match_id_incremented',
                   1 if (m2_match_h == m1_match_id + 1 and m2_match_c == m1_match_id + 1) else 0, '==', 1, 'flag',
                   phase='match2_fresh_rematch_isolation',
                   hint='Match 2 did not advance MatchId cleanly on both Host and Client.')
        checks.add('match2_fresh_rematch_isolation.full_hp_restored',
                   abs(m2_hp_c - 500) + abs(m2_hp_h - 500), '==', 0, 'hp',
                   phase='match2_fresh_rematch_isolation',
                   hint='Match 1 damage leaked into Match 2 or Match 2 did not spawn at canonical 500 HP.')
        checks.add('match2_fresh_rematch_isolation.ammo_and_flares_restored',
                   1 if (m2_flares_c == m1_flares_init and m2_gun_c == m1_gun_init) else 0, '==', 1, 'flag',
                   phase='match2_fresh_rematch_isolation', peer='Client',
                   hint='Match 2 did not start with fresh full ammo and flares.')
        checks.add('match2_fresh_rematch_isolation.zero_zombie_aircraft',
                   max(int(tm_m2_h['aircraft']), int(tm_m2_c['aircraft'])), '<=', 2, 'aircraft',
                   phase='match2_fresh_rematch_isolation',
                   hint='Match 2 had extra/leaked UniAircraft instances.')

        # Fly 4.5s of Match 2 side-by-side formation to prove zero stale clock/interpolation residue.
        for role in cluster.roles:
            cluster.cmd(role, 'hold', enabled=True)
        m2_ac0 = _player(m2['Host'], 1)['aircraft']
        m2x, m2y, m2z = [float(v) for v in m2_ac0['absolutePosition']]
        m2_t0 = _start_formation_leg(
            cluster,
            host_start=(m2x, m2y + 260.0, m2z),
            client_start=(m2x + FORMATION_GAP_M, m2y + 260.0, m2z),
            host_vel=(0.0, 0.0, 155.0),
            client_vel=(0.0, 0.0, 155.0),
            yaw_rate=0.0,
            lead_sec=2.6,
        )
        _wait_until_host_time(cluster, m2_t0 + 5.2)
        match2_form_window = (m2_t0 + 1.0, m2_t0 + 4.8)
        phase_summaries['match2_fresh_rematch_isolation'] = (
            f'match H={m2_match_h}/C={m2_match_c}, HP H={m2_hp_h}/C={m2_hp_c}, '
            f'flares={m2_flares_c}, gun={m2_gun_c}, live_ac H={tm_m2_h["aircraft"]}/C={tm_m2_c["aircraft"]}'
        )
    finally:
        cluster.set_network()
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
    phase_metrics = {}

    for label, win in (('post_reconnect_formation', reconnect_form_window), ('match2_formation', match2_form_window)):
        if not win:
            continue
        h_s = [s for s in host_all if win[0] <= s['hostTime'] <= win[1]]
        c_s = [s for s in client_all if win[0] <= s['hostTime'] <= win[1]]
        h_form = _analyze_same_frame_formation(h_s, local_peer=1, remote_peer=2, expected_lateral_sign=+1.0)
        c_form = _analyze_same_frame_formation(c_s, local_peer=2, remote_peer=1, expected_lateral_sign=-1.0)
        h_err = _analyze_world_coordinate_error(c_s, h_s, owner_peer=2)
        c_err = _analyze_world_coordinate_error(h_s, c_s, owner_peer=1)
        h_jmp, h_jev = _max_replica_continuity_jump(h_s, remote_peer=2)
        c_jmp, c_jev = _max_replica_continuity_jump(c_s, remote_peer=1)
        phase_metrics[label] = dict(
            samples=dict(host=len(h_s), client=len(c_s)),
            formation_host_view=h_form,
            formation_client_view=c_form,
            world_error_host_viewing_client=h_err,
            world_error_client_viewing_host=c_err,
            max_replica_jump_m=dict(host_view=round(h_jmp, 3), client_view=round(c_jmp, 3)),
        )
        checks.add(f'{label}.lateral_err_p95',
                   max(h_form['lateral_err_m']['p95'] or 0, c_form['lateral_err_m']['p95'] or 0), '<=', 2.5, 'm',
                   phase=label, hint=f'{label} formation drifted laterally.')
        checks.add(f'{label}.along_lag_p95',
                   max(h_form['along_track_abs_m']['p95'] or 0, c_form['along_track_abs_m']['p95'] or 0), '<=', 4.5, 'm',
                   phase=label, hint=f'{label} along-track latency compensation drifted.')
        checks.add(f'{label}.max_jump', max(h_jmp, c_jmp), '<=', 12.0, 'm',
                   phase=label, evidence=c_jev if c_jmp >= h_jmp else h_jev,
                   hint=f'{label} remote replica jumped/snapped.')

    gh = _health_stats(host_all)
    gc = _health_stats(client_all)
    checks.add('global.host_dt_p95', gh['dt_ms']['p95'] or 0, '<=', 50.0, 'ms', phase='global', peer='Host',
               hint='Host P95 frame time degraded critically during reconnect/rematch scenario.')
    checks.add('global.client_dt_p95', gc['dt_ms']['p95'] or 0, '<=', 50.0, 'ms', phase='global', peer='Client',
               hint='Client P95 frame time degraded critically during reconnect/rematch scenario.')
    checks.add('global.dropped_reliable',
               int(gh.get('dropped_reliable_delta') or 0) + int(gc.get('dropped_reliable_delta') or 0),
               '==', 0, 'packets', phase='global',
               hint='Reliable packets were dropped during reconnect/rematch.')

    return dict(
        checks=checks,
        metrics=dict(
            phase_summaries=phase_summaries,
            global_health=dict(host=gh, client=gc),
            phases=phase_metrics,
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
