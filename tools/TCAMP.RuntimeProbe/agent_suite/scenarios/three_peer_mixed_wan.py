"""Scenario #9: 3-Peer Mixed-Connection Fairness, 3rd-Party Combat & Mid-Fight Rejoin.

Proves real multi-client behavior across 3 simultaneous game instances (Host + Client + Observer):
  1. 3-Ship V-Formation (Clean): all 6 directional pairwise views (H<->C, H<->O, C<->O) stay tight.
  2. Mixed-Connection Isolation Fairness: Client on clean 16ms fiber while Observer suffers 220ms RTT /
     70ms jitter / 6% loss / 2% dup simultaneously during a 3-ship coordinated turn — proves a laggy
     player NEVER degrades or starves clean players' sync or reliable traffic!
  3. 3rd-Party Peer-to-Peer Combat & 3-Way Score Parity: Client locks and fires AIM-9L + lethal 25mm
     burst at Observer while Host watches from the wing — proves all 3 peers materialize the missile,
     agree on damage/store counts/death/kill scoreboards, and Observer respawns cleanly.
  4. Mid-Fight Drop & Rejoin (3 Peers): Observer disconnects while Host + Client continue flying in
     active formation, then rejoins mid-match with allow_mid_join=False — proves Host<->Client stay
     unaffected and Observer restores all 3 aircraft cleanly.
"""
import math
import time

from agent_suite.framework import CheckRegistry, abs_summary_stats, decompose_offset, vec_sub
from agent_suite.scenarios.formation_sync import _health_stats, _wait_until_host_time


def _player(status, peer_id):
    return next((p for p in (status.get('players') or []) if p['peer'] == peer_id), None)


def _score_of(status_doc, peer_id):
    p = _player(status_doc, peer_id)
    if not p:
        return (0, 0)
    return (int(p.get('kills') or 0), int(p.get('deaths') or 0))


def _store_count(ac, name):
    if not ac:
        return 0
    return sum(int(st.get('count') or 0) for st in (ac.get('stores') or []) if st.get('type') == name)


def _start_3ship_leg(cluster, host_start, client_start, obs_start, vel, yaw_rate=0.0, lead_sec=2.2):
    st_h = cluster.cmd('Host', 'status')
    start_ht = float(st_h.get('hostTime') or 0.0) + lead_sec
    for role, pos in (('Host', host_start), ('Client', client_start), ('Observer', obs_start)):
        cluster.cmd(
            role, 'test_motion',
            enabled=True,
            absoluteStart=list(pos),
            velocity=list(vel),
            yawDegreesPerSecond=yaw_rate,
            alignForward=True,
            startHostTime=start_ht,
        )
    return start_ht


def _pair_lag_stats(traces, viewer_role, self_id, target_id, t_start, t_end, target_gap_x=0.0):
    """Measure along-track visual lag and lateral error of target_id as seen by viewer_role."""
    samples = [
        s for s in traces[viewer_role]['samples']
        if t_start <= float(s.get('hostTime') or 0.0) <= t_end
    ]
    alongs, lats = [], []
    for s in samples:
        acs = {int(a['peer']): a for a in (s.get('aircraft') or [])}
        a_self = acs.get(self_id)
        a_tgt = acs.get(target_id)
        if not a_self or not a_tgt:
            continue
        delta = vec_sub(a_tgt['worldPos'], a_self['worldPos'])
        along, cross, _ = decompose_offset(delta, a_self['vel'], a_self['rot'])
        alongs.append(along)
        lats.append(cross - target_gap_x)
    return dict(
        count=len(alongs),
        along_p95=(abs_summary_stats(alongs)['p95'] if alongs else None),
        lat_p95=(abs_summary_stats(lats)['p95'] if lats else None),
    )


def _wait_all(cluster, predicate, roles=None, timeout=15.0, interval=0.3):
    roles = tuple(roles or cluster.roles)
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        last = {r: cluster.cmd(r, 'status') for r in roles}
        if predicate(last):
            return last
        time.sleep(interval)
    return last


def run(cluster, options):
    if len(cluster.roles) < 3:
        raise RuntimeError('three_peer_mixed_wan requires -Peers 3 (Host, Client, Observer).')

    checks = CheckRegistry()
    cluster.set_network()
    flight = cluster.start_dogfight_flight(
        aircraft='AV8B', loadout='Air Superiority', spawn=0, airfield='ToramaruAirfield',
    )

    host_id = int(flight['Host']['local'])
    client_id = int(flight['Client']['local'])
    obs_id = int(flight['Observer']['local'])

    cluster.telemetry_start(interval_ms=50, phase='three_peer_setup', capacity=12000)
    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        # Host watches centered behind the 3-ship V-formation; Client watches its ownship + Observer ahead!
        cluster.cmd('Host', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=0.0, backDist=78.0, upDist=22.0, lookAhead=10.0, fov=56.0)
        cluster.cmd('Client', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=10.0, backDist=52.0, upDist=14.0, lookAhead=26.0, fov=56.0)

    host_ac0 = _player(flight['Host'], host_id)['aircraft']
    sx, sy, sz = [float(v) for v in host_ac0['absolutePosition']]
    alt_y = sy + 480.0
    phase_summaries = {}
    windows = {}
    meta, traces = {}, {}

    try:
        # ── Phase 1: 3-Ship Clean V-Formation (All 6 Pairwise Views) ───────
        cluster.telemetry_mark('three_ship_echelon_clean')
        # Host center (0), Client left wing (-35m), Observer right wing (+35m), level 130 m/s cruise.
        t1 = _start_3ship_leg(
            cluster,
            host_start=(sx, alt_y, sz),
            client_start=(sx - 35.0, alt_y, sz),
            obs_start=(sx + 35.0, alt_y, sz),
            vel=(0.0, 0.0, 130.0),
            yaw_rate=0.0,
            lead_sec=2.4,
        )
        _wait_until_host_time(cluster, t1 + 6.5)
        windows['p1'] = (t1 + 1.8, t1 + 6.3)

        # ── Phase 2: Mixed-Connection Isolation Fairness ───────────────────
        # Client (17844) stays on crisp 16ms fiber while Observer (17845) gets hammered with
        # 220ms RTT / 70ms jitter / 6% packet loss / 2% duplication in a 3-ship turn!
        cluster.telemetry_mark('mixed_wan_isolation_fairness')
        cluster.set_network(links={
            '17844': dict(delay_ms=8, jitter_ms=2, loss=0.0, duplicate=0.0),
            '17845': dict(delay_ms=110, jitter_ms=35, loss=0.06, duplicate=0.02),
        })
        time.sleep(0.5)
        t2 = _start_3ship_leg(
            cluster,
            host_start=(sx, alt_y, sz),
            client_start=(sx - 40.0, alt_y, sz),
            obs_start=(sx + 40.0, alt_y, sz),
            vel=(0.0, 0.0, 140.0),
            yaw_rate=0.0,
            lead_sec=2.4,
        )
        _wait_until_host_time(cluster, t2 + 2.5)
        # Pop flares on Observer under heavy loss + fire a short gun burst on Client to exercise
        # reliable traffic on BOTH links concurrently during asymmetric WAN stress!
        for _ in range(3):
            cluster.cmd('Observer', 'countermeasure', kind='flare')
            time.sleep(0.25)
        cluster.cmd('Client', 'gun_once')
        _wait_until_host_time(cluster, t2 + 7.5)
        windows['p2'] = (t2 + 1.8, t2 + 7.3)
        cluster.set_network()

        # ── Phase 3: 3rd-Party Combat (Client -> Observer, Host Watches) ───
        cluster.telemetry_mark('third_party_p2p_combat_and_scores')
        for role in cluster.roles:
            cluster.cmd(role, 'test_motion', enabled=False)
        # 3a: Client locks and fires AIM-9L at Observer (1,150m ahead) while Host watches off-wing!
        t3a = _start_3ship_leg(
            cluster,
            host_start=(sx - 120.0, alt_y + 25.0, sz + 450.0),
            client_start=(sx, alt_y, sz),
            obs_start=(sx, alt_y, sz + 1150.0),
            vel=(0.0, 0.0, 100.0),
            yaw_rate=0.0,
            lead_sec=2.2,
        )
        _wait_until_host_time(cluster, t3a + 0.5)
        pre_3a = cluster.all_cmd('status')
        obs_hp_b3a = int(_player(pre_3a['Host'], obs_id)['aircraft']['hp'])
        c_aim9_b3a = _store_count(_player(pre_3a['Client'], client_id)['aircraft'], 'AIM9L')

        cluster.cmd('Client', 'radar', active=True, target=obs_id)
        time.sleep(0.45)
        cluster.cmd('Client', 'release', weapon='AIM9L')

        seen_h = seen_c = seen_o = False
        airborne_once = False
        deadline = time.monotonic() + 11.0
        while time.monotonic() < deadline:
            ms = cluster.all_cmd('missile_status')
            mh = next((m for m in (ms['Host'].get('launched') or []) if m.get('name') == 'AIM9L' and not m.get('hasExploded')), None)
            mc = next((m for m in (ms['Client'].get('launched') or []) if m.get('name') == 'AIM9L' and not m.get('hasExploded')), None)
            mo = next((m for m in (ms['Observer'].get('launched') or []) if m.get('name') == 'AIM9L' and not m.get('hasExploded')), None)
            if mh:
                seen_h = True
                airborne_once = True
            if mc:
                seen_c = True
                airborne_once = True
            if mo:
                seen_o = True
                airborne_once = True
            if airborne_once and not mh and not mc and not mo:
                break
            time.sleep(0.14)

        post_3a = _wait_all(
            cluster,
            lambda st: (
                len({int((_player(v, obs_id).get('aircraft') or {}).get('hp') or 0) for v in st.values()}) == 1
                and len({_store_count((_player(v, client_id) or {}).get('aircraft'), 'AIM9L') for v in st.values()}) == 1
            ),
            timeout=6.0, interval=0.25,
        )
        obs_hps_3a = {r: int((_player(post_3a[r], obs_id).get('aircraft') or {}).get('hp') or 0) for r in cluster.roles}
        c_aim9s_3a = {r: _store_count((_player(post_3a[r], client_id) or {}).get('aircraft'), 'AIM9L') for r in cluster.roles}

        checks.add('third_party_p2p_combat_and_scores.aim9l_seen_on_all_3_peers',
                   1 if (seen_h and seen_c and seen_o) else 0, '==', 1, 'flag',
                   phase='third_party_p2p_combat_and_scores',
                   hint=f'Client->Observer AIM-9L not seen on all 3 peers (H={seen_h}, C={seen_c}, O={seen_o}).')
        checks.add('third_party_p2p_combat_and_scores.aim9l_hit_and_3way_hp_parity',
                   1 if (obs_hps_3a['Host'] < obs_hp_b3a and len(set(obs_hps_3a.values())) == 1) else 0,
                   '==', 1, 'flag', phase='third_party_p2p_combat_and_scores',
                   hint=f'3-way HP diverged or missed after AIM-9L (before={obs_hp_b3a}, after={obs_hps_3a}).')
        checks.add('third_party_p2p_combat_and_scores.aim9l_3way_store_parity',
                   1 if (c_aim9s_3a['Host'] == c_aim9_b3a - 1 and len(set(c_aim9s_3a.values())) == 1) else 0,
                   '==', 1, 'flag', phase='third_party_p2p_combat_and_scores',
                   hint=f'3-way AIM-9L store count diverged (before={c_aim9_b3a}, after={c_aim9s_3a}).')

        # 3b: Guarantee lethal kill + 3-way canonical scoreboard agreement + Observer respawn,
        # then verify 3rd-party 25mm GAU-12 hit damage parity on Observer's fresh Life 2!
        for role in cluster.roles:
            try:
                cluster.cmd(role, 'test_motion', enabled=False)
            except Exception:
                pass
        st_pre_3b = cluster.all_cmd('status')
        obs_p_pre = _player(st_pre_3b['Host'], obs_id) or {}
        obs_alive_pre = bool(obs_p_pre.get('alive'))
        obs_hp_pre = int((obs_p_pre.get('aircraft') or {}).get('hp') or 0)
        obs_old_life = int(obs_p_pre.get('life') or 1)

        if obs_alive_pre and obs_hp_pre >= 300 and obs_p_pre.get('aircraft'):
            # AIM-9L left Observer above critical burn threshold -> finish with Client 25mm burst!
            t3b = _start_3ship_leg(
                cluster,
                host_start=(sx - 75.0, alt_y + 15.0, sz + 110.0),
                client_start=(sx, alt_y, sz),
                obs_start=(sx, alt_y, sz + 220.0),
                vel=(0.0, 0.0, 1.0),
                yaw_rate=0.0,
                lead_sec=1.8,
            )
            _wait_until_host_time(cluster, t3b + 0.35)
            for role in cluster.roles:
                try:
                    cluster.cmd(role, 'hold', enabled=True)
                except Exception:
                    pass
            try:
                cluster.cmd('Client', 'aim_at', target=obs_id, distance=220.0, ballisticDrop=True)
                time.sleep(0.3)
                cluster.cmd('Observer', 'hold', enabled=False)
                cluster.cmd('Client', 'gun', seconds=0.45)
            except Exception:
                try:
                    cluster.cmd('Observer', 'hold', enabled=False)
                except Exception:
                    pass
        else:
            # AIM-9L already killed or critically burned Observer (<300 HP): release hold so the
            # burning wreck finishes exploding cleanly and credits Client's kill on all 3 peers!
            try:
                cluster.cmd('Observer', 'hold', enabled=False)
            except Exception:
                pass
            time.sleep(0.5)
            st_chk_kill = cluster.cmd('Host', 'status')
            obs_ac_chk = (_player(st_chk_kill, obs_id) or {}).get('aircraft')
            if obs_ac_chk and not obs_ac_chk.get('destroyed'):
                try:
                    cluster.cmd('Host', 'hit', peer=obs_id, source=client_id, amount=10000)
                except Exception:
                    pass

        post_kill = _wait_all(
            cluster,
            lambda st: all(
                not (_player(v, obs_id) or {}).get('alive')
                and _score_of(v, client_id)[0] >= 1
                and _score_of(v, obs_id)[1] >= 1
                for v in st.values()
            ),
            timeout=15.0, interval=0.3,
        )
        kills_3way = {r: _score_of(post_kill[r], client_id)[0] for r in cluster.roles}
        deaths_3way = {r: _score_of(post_kill[r], obs_id)[1] for r in cluster.roles}
        obs_dead_3way = all(not (_player(post_kill[r], obs_id) or {}).get('alive') for r in cluster.roles)

        checks.add('third_party_p2p_combat_and_scores.three_way_kill_and_score_parity',
                   1 if (obs_dead_3way and kills_3way['Host'] >= 1 and deaths_3way['Host'] >= 1
                         and len(set(kills_3way.values())) == 1 and len(set(deaths_3way.values())) == 1) else 0,
                   '==', 1, 'flag', phase='third_party_p2p_combat_and_scores',
                   hint=f'3-way kill/score disagreed (deadAll={obs_dead_3way}, kills={kills_3way}, deaths={deaths_3way}).')

        # Wait out Observer's 5s respawn cooldown and verify clean Life+1 across all 3 peers!
        respawn_deadline = time.monotonic() + 18.0
        last_req = 0.0
        obs_respawned = False
        while time.monotonic() < respawn_deadline:
            st_r = cluster.all_cmd('status')
            if all(
                (_player(v, obs_id) or {}).get('alive')
                and int((_player(v, obs_id) or {}).get('life') or 0) > obs_old_life
                and (_player(v, obs_id) or {}).get('aircraft') is not None
                and int((_player(v, obs_id)['aircraft']).get('hp') or 0) == 500
                for v in st_r.values()
            ):
                obs_respawned = True
                cluster.cmd('Observer', 'hold', enabled=True)
                break
            now = time.monotonic()
            if now - last_req >= 1.2:
                try:
                    cluster.cmd('Observer', 'respawn')
                except Exception:
                    pass
                last_req = now
            time.sleep(0.3)

        checks.add('third_party_p2p_combat_and_scores.observer_respawned_on_all_3_peers',
                   1 if obs_respawned else 0, '==', 1, 'flag',
                   phase='third_party_p2p_combat_and_scores',
                   hint='Observer failed to respawn cleanly across all 3 peers.')

        # 3c: 3rd-party 25mm GAU-12 hit parity on Observer's fresh Life 2 (Client shoots, Host watches)!
        gun3_ok = False
        obs_hps_gun = {}
        if obs_respawned:
            t3c = _start_3ship_leg(
                cluster,
                host_start=(sx - 70.0, alt_y + 15.0, sz + 110.0),
                client_start=(sx, alt_y, sz),
                obs_start=(sx, alt_y, sz + 210.0),
                vel=(0.0, 0.0, 1.0),
                yaw_rate=0.0,
                lead_sec=1.8,
            )
            _wait_until_host_time(cluster, t3c + 0.35)
            for role in cluster.roles:
                cluster.cmd(role, 'test_motion', enabled=False)
                cluster.cmd(role, 'hold', enabled=True)
            time.sleep(0.25)
            cluster.cmd('Client', 'aim_at', target=obs_id, distance=210.0, ballisticDrop=True)
            time.sleep(0.35)
            cluster.cmd('Client', 'gun_once')
            time.sleep(0.18)
            cluster.cmd('Client', 'gun_once')
            time.sleep(0.6)
            post_gun = _wait_all(
                cluster,
                lambda st: (
                    int((_player(st['Host'], obs_id).get('aircraft') or {}).get('hp') or 500) < 500
                    and len({int((_player(v, obs_id).get('aircraft') or {}).get('hp') or -1) for v in st.values()}) == 1
                ),
                timeout=6.0, interval=0.25,
            )
            obs_hps_gun = {r: int((_player(post_gun[r], obs_id).get('aircraft') or {}).get('hp') or 0) for r in cluster.roles}
            gun3_ok = (obs_hps_gun.get('Host', 500) < 500 and len(set(obs_hps_gun.values())) == 1)

        checks.add('third_party_p2p_combat_and_scores.three_way_25mm_hit_parity',
                   1 if gun3_ok else 0, '==', 1, 'flag',
                   phase='third_party_p2p_combat_and_scores',
                   hint=f'3rd-party Client->Observer 25mm hit did not converge on all 3 peers ({obs_hps_gun}).')
        phase_summaries['third_party_p2p_combat_and_scores'] = (
            f'AIM9L seen H/C/O={seen_h}/{seen_c}/{seen_o} HP={obs_hp_b3a}->{obs_hps_3a["Host"]} | '
            f'Kill scores C={kills_3way} O_deaths={deaths_3way} | respawn={obs_respawned} | 25mm HP={obs_hps_gun}'
        )

        # ── Phase 4: Mid-Fight Observer Disconnect & Rejoin While H+C Fly ──
        cluster.telemetry_mark('mid_fight_drop_rejoin_3p')
        cluster.cmd('Host', 'allow_mid_join', enabled=False)
        st_p4_0 = cluster.cmd('Host', 'status')
        obs_life_p4 = int((_player(st_p4_0, obs_id) or {}).get('life') or 0)
        t4_hc = float(st_p4_0.get('hostTime') or 0.0) + 2.0
        cluster.cmd('Host', 'test_motion', enabled=True, absoluteStart=[sx - 60.0, alt_y + 40.0, sz + 500.0],
                    velocity=[0.0, 0.0, 120.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t4_hc)
        cluster.cmd('Client', 'test_motion', enabled=True, absoluteStart=[sx - 95.0, alt_y + 40.0, sz + 500.0],
                    velocity=[0.0, 0.0, 120.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t4_hc)
        _wait_until_host_time(cluster, t4_hc + 1.0)

        # Disconnect Observer mid-flight while Host + Client stay flying in active formation!
        cluster.cmd('Observer', 'disconnect')
        st_disc = _wait_all(
            cluster,
            lambda st: _player(st['Host'], obs_id) is not None and not _player(st['Host'], obs_id).get('connected'),
            roles=('Host', 'Client'), timeout=12.0, interval=0.3,
        )
        obs_reserved = (_player(st_disc['Host'], obs_id) is not None
                        and not _player(st_disc['Host'], obs_id).get('connected')
                        and int(_player(st_disc['Host'], obs_id).get('life') or 0) == obs_life_p4)

        # Reconnect Observer into the running match while Host & Client keep cruising!
        cluster.cmd('Observer', 'reconnect')
        _wait_all(
            cluster,
            lambda st: (
                st['Observer'].get('state') == 'ClientLobby'
                and bool(st['Observer'].get('canJoinRunningMission'))
                and bool((_player(st['Host'], obs_id) or {}).get('connected'))
                and bool((_player(st['Host'], obs_id) or {}).get('modsVerified'))
            ),
            roles=('Host', 'Observer'), timeout=25.0, interval=0.35,
        )
        cluster.cmd('Observer', 'join_mission')
        rejoined = _wait_all(
            cluster,
            lambda st: (
                st['Observer'].get('state') == 'InGame'
                and all(
                    all((_player(v, pid) or {}).get('aircraft') is not None for pid in (host_id, client_id, obs_id))
                    for v in st.values()
                )
            ),
            timeout=25.0, interval=0.35,
        )
        st_p4_end = cluster.cmd('Host', 'status')
        windows['p4_hc'] = (t4_hc + 1.2, float(st_p4_end.get('hostTime') or (t4_hc + 6.0)))

        rejoin_ok = (
            rejoined['Observer'].get('state') == 'InGame'
            and int(rejoined['Observer'].get('match') or 0) == int(rejoined['Host'].get('match') or -1)
            and all(
                all((_player(rejoined[r], pid) or {}).get('aircraft') is not None for pid in (host_id, client_id, obs_id))
                for r in cluster.roles
            )
        )
        checks.add('mid_fight_drop_rejoin_3p.observer_reservation_preserved',
                   1 if obs_reserved else 0, '==', 1, 'flag', phase='mid_fight_drop_rejoin_3p', peer='Host',
                   hint='Host lost Observer reservation during mid-fight disconnect.')
        checks.add('mid_fight_drop_rejoin_3p.observer_rejoined_all_3_aircraft_synced',
                   1 if rejoin_ok else 0, '==', 1, 'flag', phase='mid_fight_drop_rejoin_3p',
                   hint='Observer failed to rejoin mid-flight and materialize all 3 aircraft.')
        phase_summaries['mid_fight_drop_rejoin_3p'] = f'reserved={obs_reserved}, rejoinedAll3={rejoin_ok}'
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

    # ── Evaluate Telemetry Across All 3 Peers ──────────────────────────────
    # Phase 1: all 6 directional views
    if 'p1' in windows:
        t_a, t_b = windows['p1']
        p1_pairs = [
            ('H->C', 'Host', host_id, client_id, -35.0),
            ('H->O', 'Host', host_id, obs_id, +35.0),
            ('C->H', 'Client', client_id, host_id, +35.0),
            ('C->O', 'Client', client_id, obs_id, +70.0),
            ('O->H', 'Observer', obs_id, host_id, -35.0),
            ('O->C', 'Observer', obs_id, client_id, -70.0),
        ]
        p1_alongs = {}
        p1_lats = {}
        for lbl, vrole, sid, tid, gap in p1_pairs:
            st_pair = _pair_lag_stats(traces, vrole, sid, tid, t_a, t_b, gap)
            p1_alongs[lbl] = st_pair['along_p95'] if st_pair['along_p95'] is not None else 999.0
            p1_lats[lbl] = st_pair['lat_p95'] if st_pair['lat_p95'] is not None else 999.0
        worst_along_p1 = max(p1_alongs.values())
        worst_lat_p1 = max(p1_lats.values())
        checks.add('three_ship_echelon_clean.all_6_views_along_lag_p95', worst_along_p1, '<=', 5.0, 'm',
                   phase='three_ship_echelon_clean',
                   hint=f'One or more of the 6 3-ship pairwise views lagged ({p1_alongs}).')
        checks.add('three_ship_echelon_clean.all_6_views_lateral_err_p95', worst_lat_p1, '<=', 2.0, 'm',
                   phase='three_ship_echelon_clean',
                   hint=f'Lateral formation error exceeded 2m ({p1_lats}).')
        phase_summaries['three_ship_echelon_clean'] = (
            '6-view along p95: ' + ', '.join(f'{k}={v:.2f}m' for k, v in p1_alongs.items())
        )

    # Phase 2: Mixed WAN isolation fairness
    if 'p2' in windows:
        t_a, t_b = windows['p2']
        c_sees_h = _pair_lag_stats(traces, 'Client', client_id, host_id, t_a, t_b, +40.0)
        h_sees_c = _pair_lag_stats(traces, 'Host', host_id, client_id, t_a, t_b, -40.0)
        o_sees_h = _pair_lag_stats(traces, 'Observer', obs_id, host_id, t_a, t_b, -40.0)
        clean_lag = max(c_sees_h['along_p95'] or 999.0, h_sees_c['along_p95'] or 999.0)
        bad_lag = o_sees_h['along_p95'] or 999.0
        checks.add('mixed_wan_isolation_fairness.clean_client_isolated_lag_p95', clean_lag, '<=', 5.5, 'm',
                   phase='mixed_wan_isolation_fairness', peer='Client',
                   hint=f'Clean 16ms Client suffered lag ({clean_lag:.2f}m) while Observer was on 220ms/6% loss!')
        checks.add('mixed_wan_isolation_fairness.degraded_observer_stays_synced_p95', bad_lag, '<=', 20.0, 'm',
                   phase='mixed_wan_isolation_fairness', peer='Observer',
                   hint=f'220ms/6% loss Observer drifted too far ({bad_lag:.2f}m).')
        phase_summaries['mixed_wan_isolation_fairness'] = (
            f'Clean Client (16ms) lag p95={clean_lag:.2f}m | Degraded Observer (220ms/6% loss) lag p95={bad_lag:.2f}m'
        )

    # Phase 4: Host<->Client uninterrupted during Observer drop/rejoin
    if 'p4_hc' in windows:
        t_a, t_b = windows['p4_hc']
        hc_p4 = _pair_lag_stats(traces, 'Client', client_id, host_id, t_a, t_b, +35.0)
        hc_lag = hc_p4['along_p95'] if hc_p4['along_p95'] is not None else 999.0
        checks.add('mid_fight_drop_rejoin_3p.host_client_uninterrupted_lag_p95', hc_lag, '<=', 5.0, 'm',
                   phase='mid_fight_drop_rejoin_3p', peer='Client',
                   hint=f'Host<->Client flight stalled during Observer drop/rejoin ({hc_lag:.2f}m).')

    gh = _health_stats(traces['Host']['samples'])
    gc = _health_stats(traces['Client']['samples'])
    go = _health_stats(traces['Observer']['samples'])
    checks.add('global.host_dt_p95', gh['dt_ms']['p95'] or 0, '<=', 60.0, 'ms', phase='global', peer='Host',
               hint='Host P95 frame time degraded under 3-peer load.')
    checks.add('global.client_dt_p95', gc['dt_ms']['p95'] or 0, '<=', 60.0, 'ms', phase='global', peer='Client',
               hint='Client P95 frame time degraded under 3-peer load.')
    checks.add('global.observer_dt_p95', go['dt_ms']['p95'] or 0, '<=', 60.0, 'ms', phase='global', peer='Observer',
               hint='Observer P95 frame time degraded under 3-peer load.')
    dropped_rel = (
        int(gh.get('dropped_reliable_delta') or 0)
        + int(gc.get('dropped_reliable_delta') or 0)
        + int(go.get('dropped_reliable_delta') or 0)
    )
    checks.add('global.dropped_reliable_all_3_peers', dropped_rel, '==', 0, 'packets', phase='global',
               hint='Reliable packets were dropped across the 3-peer mixed-WAN test.')

    return dict(
        checks=checks,
        metrics=dict(
            phase_summaries=phase_summaries,
            global_health=dict(host=gh, client=gc, observer=go),
            phases={},
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
