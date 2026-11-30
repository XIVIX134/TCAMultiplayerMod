"""Scenario #4: campaign_pve_stress — Dynamic Campaign PvE world parity, ground-unit repair, origin shifts, WAN outage & mission replay cleanup.

Exercises four Campaign PvE & lifecycle edge cases across 2 real headless game instances (-Campaign):
  1. campaign_world_parity               : Mission T04 launch, objectives/tickets/pilots parity, PvE entity replication
  2. pve_damage_repair_and_attrition_wan : Authoritative PvE damage, forced client replica deletion self-heal, destruction under 160ms/6% WAN loss
  3. campaign_flight_origin_wan_blackout : Two-plane nose-to-nose flight over active PvE battlefield across origin shifts, WAN chaos & 2.5s blackout
  4. sortie_end_and_mission_replay       : Safe end-sortie + re-sortie life increment, then full mission replay (new MatchId, clean scene & radar teardown)
"""
import time
from agent_suite.framework import CheckRegistry
from agent_suite.scenarios.formation_sync import (
    FORMATION_GAP_M,
    _analyze_same_frame_formation,
    _analyze_world_coordinate_error,
    _health_stats,
    _max_replica_continuity_jump,
    _origin_stats,
    _start_formation_leg,
    _wait_until_host_time,
)


def _player(status, peer_id):
    return next((p for p in (status.get('players') or []) if p['peer'] == peer_id), None)


def _click_button(cluster, role, fragment, timeout=60.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        buttons = cluster.cmd(role, 'buttons')
        btn = next((b for b in (buttons or []) if fragment in b.get('path', '') and b.get('enabled')), None)
        if btn:
            cluster.cmd(role, 'click', target=btn['id'])
            return True
        time.sleep(0.35)
    raise TimeoutError(f'{role}: timed out waiting for enabled button matching "{fragment}"')


def _wait_all(cluster, predicate, timeout=60.0, interval=0.35):
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        last = cluster.all_cmd('status')
        if predicate(last):
            return last
        time.sleep(interval)
    return last


def _enter_campaign_mission(cluster):
    """Ready both peers in Campaign lobby, start mission, and click Sortie on both."""
    cluster.until(
        lambda cur: all(
            s.get('state') in ('HostingLobby', 'ClientLobby')
            and len(s.get('players') or []) == len(cluster.roles)
            for s in cur.values()
        ),
        timeout=60, label='campaign lobby connected',
    )
    # Wait for mod verification
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        invs = [cluster.cmd(role, 'mod_sync_status') for role in cluster.roles]
        if all(s.get('players') and all(p.get('verified') for p in s['players']) for s in invs):
            break
        time.sleep(0.3)
    else:
        raise TimeoutError('Timed out waiting for campaign mod verification')

    cur = cluster.all_cmd('status')
    for role, state in cur.items():
        me = next(p for p in state['players'] if p['peer'] == state['local'])
        if not me['ready']:
            cluster.cmd(role, 'ready')
    cluster.until(
        lambda s: all(p['ready'] for p in s['Host']['players']),
        timeout=30, label='campaign peers ready',
    )
    cluster.cmd('Host', 'start')
    cluster.until(
        lambda s: all(v.get('state') == 'Spawning' for v in s.values()),
        timeout=60, label='campaign briefing/Spawning',
    )
    for role in cluster.roles:
        _click_button(cluster, role, '/SortieButton[', timeout=60.0)
    flight = cluster.until(
        lambda cur: all(
            s.get('state') == 'InGame'
            and len(s.get('players') or []) == len(cluster.roles)
            and all(p.get('aircraft') for p in s['players'])
            and float(s.get('hostTime') or 0) > 0
            and len(s.get('campaign') or []) > 0
            for s in cur.values()
        ),
        timeout=90, label='campaign InGame with players and PvE entities',
    )
    return flight


def _entity_by_id(status, eid):
    return next((c for c in (status.get('campaign') or []) if c.get('id') == eid), None)


def _entity_hp(ent):
    if not ent or not ent.get('damage'):
        return None
    return int(ent['damage'][0]['hp'])


def _runtime_matches(rt_h, rt_c):
    for key in ('TicketsBlue', 'TicketsRed', 'PilotsAvailable', 'IsMissionComplete', 'Objectives', 'StrategicTargets'):
        if rt_h.get(key) != rt_c.get(key):
            return False, key
    return True, None


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    cluster.wait_ready(timeout=60)
    flight = _enter_campaign_mission(cluster)
    time.sleep(1.5)

    cluster.telemetry_start(interval_ms=50, phase='campaign_world_parity', capacity=10000)
    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        cluster.cmd('Host', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=FORMATION_GAP_M * 0.5, backDist=72.0, upDist=24.0, lookAhead=6.0, fov=52.0)
        cluster.cmd('Client', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=-FORMATION_GAP_M * 0.5, backDist=72.0, upDist=24.0, lookAhead=6.0, fov=52.0)
    phase_summaries = {}
    flight_windows = {}
    match_id_1 = int(flight['Host'].get('match') or 0)

    try:
        # ── Phase 1: Campaign World & PvE Entity Parity ─────────────────────
        st1 = cluster.all_cmd('status')
        rt1 = cluster.all_cmd('campaign_runtime')
        rt_ok, rt_mismatch = _runtime_matches(rt1['Host'], rt1['Client'])
        h_camp = st1['Host'].get('campaign') or []
        c_camp = st1['Client'].get('campaign') or []
        h_live = [c for c in h_camp if c.get('instance')]
        c_live = [c for c in c_camp if c.get('instance')]
        obj_names = sorted({o['ObjectiveName'] for o in (rt1['Host'].get('Objectives') or [])})

        checks.add('campaign_world_parity.runtime_fields_match', 1 if rt_ok else 0, '==', 1, 'flag',
                   phase='campaign_world_parity',
                   hint=f'Campaign runtime diverged on field "{rt_mismatch}" between Host and Client.')
        checks.add('campaign_world_parity.pve_entities_materialized', min(len(h_live), len(c_live)), '>=', 6, 'entities',
                   phase='campaign_world_parity',
                   hint='Too few native PvE entities materialized in Campaign mission T04.')
        checks.add('campaign_world_parity.pve_entity_count_diff', abs(len(h_live) - len(c_live)), '<=', 3, 'entities',
                   phase='campaign_world_parity',
                   hint='Host and Client materialized different numbers of live PvE entities.')
        phase_summaries['campaign_world_parity'] = (
            f'match={match_id_1}, live_pve H={len(h_live)}/C={len(c_live)}, '
            f'tickets B={rt1["Host"]["TicketsBlue"]}/R={rt1["Host"]["TicketsRed"]}, objectives={obj_names}'
        )

        # ── Phase 2: PvE Damage, Client Replica Self-Heal & Attrition Under WAN Loss ─
        cluster.telemetry_mark('pve_damage_repair_and_attrition_wan')
        target_ent = next(
            (c for c in h_live if c.get('archetype') == 'M113' and (_entity_hp(c) or 0) >= 50),
            next((c for c in h_live if (_entity_hp(c) or 0) >= 50), None),
        )
        if not target_ent:
            raise RuntimeError('No live campaign PvE target with HP >= 50 found')
        eid = target_ent['id']
        hp0 = _entity_hp(target_ent)
        c_ent0 = _entity_by_id(st1['Client'], eid)
        c_inst0 = int(c_ent0['instance']) if c_ent0 else 0

        # Authoritative damage on Host -> verify exact replication to Client
        cluster.cmd('Host', 'campaign_hit', entity=eid, amount=10)
        st_dmg = _wait_all(
            cluster,
            lambda st: (
                _entity_hp(_entity_by_id(st['Host'], eid)) == hp0 - 10
                and _entity_hp(_entity_by_id(st['Client'], eid)) == hp0 - 10
            ),
            timeout=8.0,
        )
        hp_h_dmg = _entity_hp(_entity_by_id(st_dmg['Host'], eid))
        hp_c_dmg = _entity_hp(_entity_by_id(st_dmg['Client'], eid))
        checks.add('pve_damage_repair_and_attrition_wan.damage_parity',
                   abs((hp_h_dmg or -1) - (hp0 - 10)) + abs((hp_c_dmg or -1) - (hp0 - 10)), '==', 0, 'hp',
                   phase='pve_damage_repair_and_attrition_wan',
                   hint='Authoritative PvE unit damage did not replicate identically to Client.')

        # Force-delete Client's PvE unit replica -> must self-heal with exact canonical HP!
        cluster.cmd('Client', 'delete_campaign_replica', entity=eid)
        st_rep = _wait_all(
            cluster,
            lambda st: (
                _entity_by_id(st['Client'], eid) is not None
                and int(_entity_by_id(st['Client'], eid).get('instance') or 0) not in (0, c_inst0)
                and _entity_hp(_entity_by_id(st['Client'], eid)) == hp0 - 10
            ),
            timeout=10.0,
        )
        c_rep = _entity_by_id(st_rep['Client'], eid)
        c_rep_inst = int(c_rep.get('instance') or 0) if c_rep else 0
        c_rep_hp = _entity_hp(c_rep)
        checks.add('pve_damage_repair_and_attrition_wan.pve_replica_rebuilt',
                   1 if (c_rep_inst not in (0, c_inst0) and c_rep_hp == hp0 - 10) else 0, '==', 1, 'flag',
                   phase='pve_damage_repair_and_attrition_wan', peer='Client',
                   hint='Deleted PvE ground-vehicle replica did not self-heal with canonical HP on Client.')

        # Now destroy the PvE unit under live 160ms RTT / 6% UDP loss -> verify ticket attrition parity!
        tickets_before = int(rt1['Host']['TicketsBlue'])
        cluster.set_network(delay_ms=80, jitter_ms=25, loss=0.06, duplicate=0.02)
        time.sleep(0.4)
        cluster.cmd('Host', 'campaign_hit', entity=eid, amount=10000)
        deadline = time.monotonic() + 12.0
        rt_attr = None
        attr_ok = False
        while time.monotonic() < deadline:
            rt_attr = cluster.all_cmd('campaign_runtime')
            ok, _ = _runtime_matches(rt_attr['Host'], rt_attr['Client'])
            if ok and int(rt_attr['Host']['TicketsBlue']) < tickets_before:
                attr_ok = True
                break
            time.sleep(0.4)
        cluster.set_network()

        checks.add('pve_damage_repair_and_attrition_wan.attrition_parity_under_wan',
                   1 if attr_ok else 0, '==', 1, 'flag',
                   phase='pve_damage_repair_and_attrition_wan',
                   hint='Campaign ticket/objective attrition diverged after PvE destruction under 160ms/6% WAN loss.')
        phase_summaries['pve_damage_repair_and_attrition_wan'] = (
            f'entity={eid} ({target_ent.get("archetype")}) HP {hp0}->{hp_h_dmg}/{hp_c_dmg}, '
            f'rebuilt inst {c_inst0}->{c_rep_inst} (hp={c_rep_hp}), '
            f'TicketsBlue {tickets_before}->{rt_attr["Host"]["TicketsBlue"]}/{rt_attr["Client"]["TicketsBlue"]}'
        )

        # ── Phase 3: Player Formation Flight Over Active Campaign Battlefield + Origin + WAN + Blackout ─
        st_f = cluster.all_cmd('status')
        h_ac = _player(st_f['Host'], 1)['aircraft']
        c_ac = _player(st_f['Client'], 2)['aircraft']
        hx, hy, hz = [float(v) for v in h_ac['absolutePosition']]
        cx, cy, cz = [float(v) for v in c_ac['absolutePosition']]
        # Meet smoothly near midpoint only +200m above runway (never violating Host PoseTravelAllowed),
        # then execute a physical climb to ~900m MSL to clear all island mountains cleanly!
        mx, my, mz = (hx + cx) * 0.5, max(hy, cy) + 200.0, (hz + cz) * 0.5
        climb_dur = 4.5
        vy_climb = 155.0
        vz_climb = 140.0
        launch_climb = _start_formation_leg(
            cluster,
            host_start=(mx, my, mz),
            client_start=(mx + FORMATION_GAP_M, my, mz),
            host_vel=(0.0, vy_climb, vz_climb),
            client_vel=(0.0, vy_climb, vz_climb),
            yaw_rate=0.0,
            lead_sec=3.0,
        )
        _wait_until_host_time(cluster, launch_climb + climb_dur)
        fy = my + vy_climb * climb_dur
        fz = mz + vz_climb * climb_dur
        launch_f = _start_formation_leg(
            cluster,
            host_start=(mx, fy, fz),
            client_start=(mx + FORMATION_GAP_M, fy, fz),
            host_vel=(0.0, 0.0, 160.0),
            client_vel=(0.0, 0.0, 160.0),
            yaw_rate=0.0,
            lead_sec=0.55,
        )
        _wait_until_host_time(cluster, launch_f + 1.5)
        cluster.telemetry_mark('campaign_flight_clean_origin')
        t_clean_lo = launch_f + 1.6
        _wait_until_host_time(cluster, launch_f + 8.5)
        t_clean_hi = launch_f + 8.4
        flight_windows['campaign_flight_clean_origin'] = (t_clean_lo, t_clean_hi)

        # WAN chaos over active PvE battlefield
        cluster.set_network(delay_ms=90, jitter_ms=25, loss=0.05, duplicate=0.02)
        wan_ht = float(cluster.cmd('Host', 'agent_telemetry', op='status')['hostTime'])
        _wait_until_host_time(cluster, wan_ht + 1.5)
        cluster.telemetry_mark('campaign_flight_wan')
        t_wan_lo = wan_ht + 1.6
        _wait_until_host_time(cluster, wan_ht + 7.5)
        t_wan_hi = wan_ht + 7.4
        flight_windows['campaign_flight_wan'] = (t_wan_lo, t_wan_hi)

        # 2.5s complete UDP blackout + recovery over live PvE world
        cluster.telemetry_mark('campaign_blackout')
        cluster.set_network(loss=1.0)
        time.sleep(2.5)
        cluster.set_network()
        heal_ht = float(cluster.cmd('Host', 'agent_telemetry', op='status')['hostTime'])
        cluster.telemetry_mark('campaign_blackout_recovery')
        _wait_until_host_time(cluster, heal_ht + 4.5)
        flight_windows['campaign_blackout_recovery'] = (heal_ht + 1.8, heal_ht + 4.4)

        for role in cluster.roles:
            cluster.cmd(role, 'test_motion', enabled=False)
            cluster.cmd(role, 'hold', enabled=True)

        # Verify Campaign runtime STILL matches cleanly after blackout!
        rt_post_bo = cluster.all_cmd('campaign_runtime')
        bo_rt_ok, bo_rt_key = _runtime_matches(rt_post_bo['Host'], rt_post_bo['Client'])
        checks.add('campaign_flight_origin_wan_blackout.runtime_parity_post_blackout',
                   1 if bo_rt_ok else 0, '==', 1, 'flag',
                   phase='campaign_blackout_recovery',
                   hint=f'Campaign runtime field "{bo_rt_key}" diverged after 2.5s UDP blackout.')

        # ── Phase 4: Safe End-Sortie + Re-Sortie Life + Full Mission Replay Cleanup ─
        cluster.telemetry_mark('sortie_end_and_mission_replay')
        st_pre_sortie = cluster.all_cmd('status')
        c_life0 = int(_player(st_pre_sortie['Host'], 2)['life'])
        pilots_before = int(rt_post_bo['Host']['PilotsAvailable'])

        cluster.cmd('Client', 'end_sortie')
        st_ended = _wait_all(
            cluster,
            lambda st: all(not _player(s, 2)['alive'] and _player(s, 2)['deaths'] == 0 for s in st.values()),
            timeout=10.0,
        )
        checks.add('sortie_end_and_mission_replay.end_sortie_no_death',
                   max(int(_player(st_ended['Host'], 2)['deaths']), int(_player(st_ended['Client'], 2)['deaths'])),
                   '==', 0, 'deaths', phase='sortie_end_and_mission_replay',
                   hint='Ending sortie cleanly should not count as a pilot death.')

        _click_button(cluster, 'Client', '/CloseButton[', timeout=15.0)
        time.sleep(0.4)
        _click_button(cluster, 'Client', '/SortieButton[', timeout=20.0)
        st_res = _wait_all(
            cluster,
            lambda st: all(
                _player(s, 2)['alive']
                and _player(s, 2)['life'] == c_life0 + 1
                and _player(s, 2).get('aircraft') is not None
                for s in st.values()
            ),
            timeout=20.0,
        )
        rt_res = cluster.all_cmd('campaign_runtime')
        checks.add('sortie_end_and_mission_replay.resortie_life_incremented',
                   1 if (int(_player(st_res['Host'], 2)['life']) == c_life0 + 1
                         and int(_player(st_res['Client'], 2)['life']) == c_life0 + 1) else 0,
                   '==', 1, 'flag', phase='sortie_end_and_mission_replay',
                   hint='Re-sortie did not advance Client LifeId identically on Host and Client.')
        checks.add('sortie_end_and_mission_replay.resortie_pilot_pool_preserved',
                   abs(int(rt_res['Host']['PilotsAvailable']) - pilots_before)
                   + abs(int(rt_res['Client']['PilotsAvailable']) - pilots_before),
                   '==', 0, 'pilots', phase='sortie_end_and_mission_replay',
                   hint='Safe end-sortie + re-sortie wrongly consumed from PilotsAvailable pool.')

        # Full Mission Replay -> clean return to lobby with 0 stale records/flight scenes -> re-enter fresh MatchId!
        cluster.cmd('Host', 'replay')
        st_lobby = _wait_all(
            cluster,
            lambda st: all(
                v.get('state') in ('HostingLobby', 'ClientLobby')
                and not v.get('records')
                and not any(sc in ('G2Arena', 'ArenaGame') or 'FlightGame' in sc for sc in (v.get('scenes') or []))
                for v in st.values()
            ),
            timeout=45.0,
        )
        clean_teardown = all(
            v.get('state') in ('HostingLobby', 'ClientLobby') and not v.get('records')
            for v in st_lobby.values()
        )
        checks.add('sortie_end_and_mission_replay.replay_clean_lobby_teardown',
                   1 if clean_teardown else 0, '==', 1, 'flag', phase='sortie_end_and_mission_replay',
                   hint='Campaign mission replay left stale world records or flight scenes in lobby.')

        flight2 = _enter_campaign_mission(cluster)
        time.sleep(1.0)
        match_id_2 = int(flight2['Host'].get('match') or 0)
        rt2 = cluster.all_cmd('campaign_runtime')
        rt2_ok, rt2_key = _runtime_matches(rt2['Host'], rt2['Client'])
        tm2_h = cluster.cmd('Host', 'test_metrics')
        tm2_c = cluster.cmd('Client', 'test_metrics')

        checks.add('sortie_end_and_mission_replay.replay_new_match_id',
                   1 if (match_id_2 > match_id_1 and int(flight2['Client'].get('match') or 0) == match_id_2) else 0,
                   '==', 1, 'flag', phase='sortie_end_and_mission_replay',
                   hint='Replayed campaign mission did not start on a fresh synchronized MatchId.')
        checks.add('sortie_end_and_mission_replay.replay_fresh_tickets_restored',
                   1 if (rt2_ok and int(rt2['Host']['TicketsBlue']) >= tickets_before) else 0,
                   '==', 1, 'flag', phase='sortie_end_and_mission_replay',
                   hint=f'Replayed campaign mission did not restore fresh canonical tickets/state (mismatch={rt2_key}).')
        phase_summaries['sortie_end_and_mission_replay'] = (
            f'end-sortie+resortie life {c_life0}->{c_life0 + 1} (pilots={pilots_before}), '
            f'replay match {match_id_1}->{match_id_2}, tickets restored={rt2["Host"]["TicketsBlue"]}, '
            f'records H={tm2_h["records"]}/C={tm2_c["records"]}'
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
    for pname, (t_lo, t_hi) in flight_windows.items():
        h_s = [s for s in host_all if t_lo <= s['hostTime'] <= t_hi]
        c_s = [s for s in client_all if t_lo <= s['hostTime'] <= t_hi]
        h_form = _analyze_same_frame_formation(h_s, local_peer=1, remote_peer=2, expected_lateral_sign=+1.0)
        c_form = _analyze_same_frame_formation(c_s, local_peer=2, remote_peer=1, expected_lateral_sign=-1.0)
        c_err = _analyze_world_coordinate_error(h_s, c_s, owner_peer=1)
        h_err = _analyze_world_coordinate_error(c_s, h_s, owner_peer=2)
        h_jmp, h_jev = _max_replica_continuity_jump(h_s, remote_peer=2)
        c_jmp, c_jev = _max_replica_continuity_jump(c_s, remote_peer=1)
        h_orig = _origin_stats(h_s)
        c_orig = _origin_stats(c_s)

        phase_metrics[pname] = dict(
            samples=dict(host=len(h_s), client=len(c_s)),
            formation_host_view=h_form,
            formation_client_view=c_form,
            world_error_client_viewing_host=c_err,
            world_error_host_viewing_client=h_err,
            continuity=dict(host_replica_max_jump_m=h_jmp, client_replica_max_jump_m=c_jmp),
            origin=dict(
                host_shifts=h_orig['shifts'],
                client_shifts=c_orig['shifts'],
                host_service_vs_native_m=h_orig['max_service_vs_native_m'],
                client_service_vs_native_m=c_orig['max_service_vs_native_m'],
            ),
        )
        is_wan = pname == 'campaign_flight_wan'
        along_lim = 12.0 if is_wan else (7.5 if 'blackout' in pname else 5.5)
        lat_lim = 8.0 if is_wan else 3.5
        jump_lim = 24.0 if is_wan else 15.0

        checks.add(f'{pname}.samples_present', min(len(h_s), len(c_s)), '>=', 15, 'samples', phase=pname)
        checks.add(f'{pname}.formation_lateral_err_p95',
                   max(h_form['lateral_err_m']['p95'] or 0, c_form['lateral_err_m']['p95'] or 0), '<=', lat_lim, 'm',
                   phase=pname, hint='Formation wingtip separation drifted over active Campaign PvE world.')
        checks.add(f'{pname}.formation_along_lag_p95',
                   max(h_form['along_track_abs_m']['p95'] or 0, c_form['along_track_abs_m']['p95'] or 0), '<=', along_lim, 'm',
                   phase=pname, hint='Player nose-to-nose sync degraded under Campaign PvE traffic load.')
        checks.add(f'{pname}.origin_service_vs_native_max',
                   max(h_orig['max_service_vs_native_m'], c_orig['max_service_vs_native_m']), '<=', 0.5, 'm',
                   phase=pname, hint='FloatingOriginService drifted from native FloatingOrigin in Campaign.')
        checks.add(f'{pname}.continuity.max_jump', max(h_jmp, c_jmp), '<=', jump_lim, 'm',
                   phase=pname, evidence=c_jev if c_jmp >= h_jmp else h_jev,
                   hint='Player aircraft jumped during Campaign PvE flight.')

    gh = _health_stats(host_all)
    gc = _health_stats(client_all)
    checks.add('global.host.runtime_faults', gh.get('fault_count_end', 0), '==', 0, 'faults', peer='Host')
    checks.add('global.client.runtime_faults', gc.get('fault_count_end', 0), '==', 0, 'faults', peer='Client')
    # Campaign T04 has native PvE radars too (SAMs/AI jets), so check reasonable bounded ceiling (no unbounded leak across replay!)
    checks.add('global.radar_list_bounded',
               max(gh.get('active_radars_max', 0), gc.get('active_radars_max', 0)), '<=', 64, 'radars',
               hint='Radar.ActiveRadars grew abnormally high across Campaign PvE + mission replay.')

    return dict(
        checks=checks,
        metrics=dict(
            phase_summaries=phase_summaries,
            global_health=dict(host=gh, client=gc),
            phases=phase_metrics,
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
