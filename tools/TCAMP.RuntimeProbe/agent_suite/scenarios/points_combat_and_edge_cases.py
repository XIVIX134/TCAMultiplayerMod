"""Scenario #16: Points System — Combat, Assists, Forced Ejection vs Bailout, FF Cooldown, Self-Crash & Reconnect UI.

Exercises every PvP / TDM Points System rule and edge case across 3 real headless game instances
while capturing live Unity ScoreboardHUD UI (compact K/D/Points chips, live +PTS/-PTS toast pills,
top-right Kill/Points feed, and full TAB scoreboard):
  1. points_full_kill_and_assist       : Observer deals assist damage -> Host finishes kill ->
                                         Host +100 (1K), Observer +35 (1A), Client 0 (1D), Team1 +135.
  2. points_forced_ejection_vs_bailout : Host damages Client into critical burn -> Client ejects -> Forced Ejection:
                                         Host +60 (2K), Client +25 Pilot Survived (0D).
                                         Then Client respawns at 100% HP with 0 combat damage and ejects ->
                                         Healthy Jet Bailout: Client -25 (0 pts, 0D), Host unchanged!
  3. points_friendly_fire_and_crash    : Host hits Team 1 teammate Observer 5x rapidly ->
                                         TDM blocks damage + rate-limited Friendly Fire Hit -25 ONCE (Host 135).
                                         Client crashes -> Self-Crash -50 (Client -50, 2D -> negative total!).
  4. points_reconnect_and_tab_ui       : AllowMidJoin=OFF -> Client disconnects & reconnects mid-match ->
                                         Exact canonical Points (+135, +35, -50) & TeamPoints (+170, -50) preserved;
                                         opens live TAB Scoreboard UI across Host & Client for visual verification.
"""
import math
import time

from agent_suite.framework import CheckRegistry


def _player(status, peer_id):
    return next((p for p in (status.get('players') or []) if int(p['peer']) == int(peer_id)), None)


def _score_player(scores_payload, peer_id):
    return next((p for p in (scores_payload.get('players') or []) if int(p['PeerId']) == int(peer_id)), None)


def _dist3(a, b):
    if not a or not b or len(a) < 3 or len(b) < 3:
        return 999999.0
    return math.sqrt((a[0] - b[0]) ** 2 + (a[1] - b[1]) ** 2 + (a[2] - b[2]) ** 2)


def _wait_all_scores(cluster, predicate, timeout=14.0, interval=0.3):
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        last = cluster.all_cmd('scores')
        if predicate(last):
            return last
        time.sleep(interval)
    return last


def _wait_all_status(cluster, predicate, timeout=20.0, interval=0.3):
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        last = cluster.all_cmd('status')
        if predicate(last):
            return last
        time.sleep(interval)
    return last


def _wait_role(cluster, role, predicate, timeout=20.0, interval=0.3):
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        last = cluster.cmd(role, 'status')
        if predicate(last):
            return last
        time.sleep(interval)
    return last


def _enter_3peer_tdm(cluster):
    t0 = time.monotonic()
    deadline = t0 + 75.0
    rejoined = set()
    while time.monotonic() < deadline:
        cur = cluster.all_cmd('status')
        if all(s.get('state') in ('HostingLobby', 'ClientLobby') and len(s.get('players') or []) == 3 for s in cur.values()):
            break
        if cur['Host'].get('state') == 'HostingLobby' and (time.monotonic() - t0) > 12.0:
            for role, port in (('Client', 17844), ('Observer', 17845)):
                if cur[role].get('state') in ('Disconnected', 'MainMenu', None) and role not in rejoined:
                    try:
                        cluster.cmd(role, 'join', port=port)
                        rejoined.add(role)
                    except Exception:
                        pass
        time.sleep(0.5)
    else:
        raise TimeoutError('Timed out waiting for all 3 peers in TDM lobby')

    deadline = time.monotonic() + 60.0
    while time.monotonic() < deadline:
        invs = [cluster.cmd(r, 'mod_sync_status') for r in cluster.roles]
        if all(s.get('players') and len(s['players']) == 3 and all(p.get('verified') for p in s['players']) for s in invs):
            break
        time.sleep(0.3)
    else:
        raise TimeoutError('Timed out waiting for 3-peer mod verification')

    # Pick stock AV8B so startup is rock-solid and fast.
    loadouts = cluster.cmd('Host', 'catalog', aircraft='AV8B') or []
    lo = next((n for n in loadouts if 'air' in n.lower() or 'cap' in n.lower()), loadouts[0] if loadouts else 'Clean')

    # Mode 1 = TeamDogfight, Spawn 0 = Air, Map = ActionIsland2
    # Team 1 = Host + Observer | Team 2 = Client
    cluster.cmd('Host', 'selection', map='ActionIsland2', mode=1, spawn=0, aircraft='AV8B', loadout=lo)
    cluster.cmd('Client', 'selection', aircraft='AV8B', loadout=lo)
    cluster.cmd('Observer', 'selection', aircraft='AV8B', loadout=lo)
    cluster.cmd('Host', 'team', team=1)
    cluster.cmd('Client', 'team', team=2)
    cluster.cmd('Observer', 'team', team=1)
    time.sleep(0.5)

    cur = cluster.all_cmd('status')
    for role, state in cur.items():
        me = next(p for p in state['players'] if p['peer'] == state['local'])
        if not me['ready']:
            cluster.cmd(role, 'ready')
    cluster.until(lambda s: all(p['ready'] for p in s['Host']['players']), timeout=30, label='3 TDM peers ready')
    cluster.cmd('Host', 'start')
    return cluster.until(
        lambda s: all(
            v.get('state') == 'InGame'
            and len(v.get('players') or []) == 3
            and all(p.get('aircraft') for p in v['players'])
            and float(v.get('hostTime') or 0) > 0
            for v in s.values()
        ),
        timeout=90, label='3 TDM peers InGame',
    )


def _respawn_client(cluster, client_id, expected_life):
    cluster.cmd('Client', 'respawn')
    st = _wait_all_status(
        cluster,
        lambda s: all(
            (_player(v, client_id) or {}).get('alive')
            and int((_player(v, client_id) or {}).get('life') or 0) >= expected_life
            and (_player(v, client_id) or {}).get('aircraft') is not None
            and int(((_player(v, client_id) or {}).get('aircraft') or {}).get('hp') or 0) >= 490
            for v in s.values()
        ),
        timeout=18.0, interval=0.35,
    )
    cluster.cmd('Client', 'hold', enabled=True)
    return st


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    cluster.wait_ready(timeout=60)
    _enter_3peer_tdm(cluster)
    time.sleep(1.2)

    for role in cluster.roles:
        cluster.cmd(role, 'hold', enabled=True)

    # Dynamically resolve peer IDs — Observer can connect before Client so IDs are not always 1/2/3!
    st_init = cluster.all_cmd('status')
    host_id = int(st_init['Host']['local'])
    client_id = int(st_init['Client']['local'])
    obs_id = int(st_init['Observer']['local'])

    # Stage all 3 jets into a clean high-altitude scenic flight formation before starting UI video.
    anchor = _player(st_init['Host'], host_id)['aircraft']['absolutePosition']
    bx, by, bz = anchor[0], max(anchor[1], 1450.0), anchor[2]
    t_stage = float(st_init['Host']['hostTime']) + 0.6
    cluster.cmd('Host', 'test_motion', enabled=True, absoluteStart=[bx, by, bz],
                velocity=[0.0, 0.0, 95.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_stage)
    cluster.cmd('Observer', 'test_motion', enabled=True, absoluteStart=[bx - 38.0, by, bz + 8.0],
                velocity=[0.0, 0.0, 95.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_stage)
    cluster.cmd('Client', 'test_motion', enabled=True, absoluteStart=[bx + 38.0, by, bz + 12.0],
                velocity=[0.0, 0.0, 95.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_stage)

    stage_deadline = time.monotonic() + 20.0
    while time.monotonic() < stage_deadline:
        st_chk = cluster.all_cmd('status')
        h_pos = ((_player(st_chk['Host'], host_id) or {}).get('aircraft') or {}).get('absolutePosition')
        c_on_h = ((_player(st_chk['Host'], client_id) or {}).get('aircraft') or {}).get('absolutePosition')
        o_on_h = ((_player(st_chk['Host'], obs_id) or {}).get('aircraft') or {}).get('absolutePosition')
        if _dist3(h_pos, c_on_h) < 140.0 and _dist3(h_pos, o_on_h) < 140.0:
            break
        time.sleep(0.35)
    time.sleep(0.8)

    cluster.telemetry_start(interval_ms=50, phase='points_combat_setup', capacity=16000)
    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        cluster.cmd('Host', 'video_capture', op='start', width=960, height=540, fps=20, captureUi=True,
                    slotOffsetRight=0.0, backDist=48.0, upDist=14.0, lookAhead=24.0, fov=56.0)
        cluster.cmd('Client', 'video_capture', op='start', width=960, height=540, fps=20, captureUi=True,
                    slotOffsetRight=0.0, backDist=48.0, upDist=14.0, lookAhead=24.0, fov=56.0)

    phase_summaries = {}
    meta, traces = {}, {}

    try:
        # ── Phase 1: Full Air Kill (+100) & Kill Assist (+35) ──────────────
        cluster.telemetry_mark('points_full_kill_and_assist')
        time.sleep(0.8)
        st1_pre = cluster.all_cmd('status')
        c_life1 = int(_player(st1_pre['Host'], client_id)['life'])

        # Observer deals 140 assist damage, then Host finishes Client with AIM-9M-8 -> +100 Kill / +35 Assist!
        cluster.cmd('Host', 'points_trigger', op='damage_peer', victim=client_id, attacker=obs_id, amount=140, weapon='GAU-12')
        time.sleep(0.6)
        cluster.cmd('Host', 'points_trigger', op='damage_peer', victim=client_id, attacker=host_id, amount=650, weapon='AIM-9M-8')

        sc1 = _wait_all_scores(
            cluster,
            lambda sc: all(
                int(_score_player(v, host_id)['Points']) == 100
                and int(_score_player(v, host_id)['Kills']) == 1
                and int(_score_player(v, obs_id)['Points']) == 35
                and int(_score_player(v, obs_id)['Assists']) == 1
                and int(_score_player(v, client_id)['Deaths']) == 1
                and int((v.get('teamPoints') or [0])[0]) == 135
                for v in sc.values()
            ),
            timeout=14.0,
        )
        p1_ok = all(
            int(_score_player(sc1[r], host_id)['Points']) == 100
            and int(_score_player(sc1[r], host_id)['Kills']) == 1
            and int(_score_player(sc1[r], obs_id)['Points']) == 35
            and int(_score_player(sc1[r], obs_id)['Assists']) == 1
            and int(_score_player(sc1[r], client_id)['Points']) == 0
            and int(_score_player(sc1[r], client_id)['Deaths']) == 1
            and int((sc1[r].get('teamPoints') or [0])[0]) == 135
            for r in cluster.roles
        )
        checks.add('points_full_kill_and_assist.kill_100_assist_35_3way_parity',
                   1 if p1_ok else 0, '==', 1, 'flag', phase='points_full_kill_and_assist',
                   hint=f'Phase 1 kill+assist parity failed (ids H={host_id},C={client_id},O={obs_id}): H={sc1["Host"]["players"]} C={sc1["Client"]["players"]}')
        phase_summaries['points_full_kill_and_assist'] = (
            f'Host=+100(1K), Observer=+35(1A), Client=0(1D), Team1=+135 (3-way parity={p1_ok})'
        )
        # Dwell so +100 PTS Air Kill toast & updated Points chip shine cleanly in video!
        time.sleep(2.4)

        # ── Phase 2: Forced Combat Ejection (+60/+25) vs Healthy Bailout (-25) ──
        _respawn_client(cluster, client_id, c_life1 + 1)
        time.sleep(0.8)
        cluster.telemetry_mark('points_forced_ejection_vs_bailout')
        time.sleep(0.5)

        # 2a) Combat Forced Ejection DURING critical burn: Host hits Client (180 dmg -> critical burn!),
        #     then Client punches out (eject) during the burn window!
        #     Expected: Host +60 PTS & +1 Kill (160 pts, 2K); Client +25 PTS Pilot Survived & 0 extra Deaths!
        cluster.cmd('Host', 'points_trigger', op='damage_peer', victim=client_id, attacker=host_id, amount=180, weapon='M61A1C')
        time.sleep(0.55)
        cluster.cmd('Client', 'eject')

        sc2a = _wait_all_scores(
            cluster,
            lambda sc: all(
                int(_score_player(v, host_id)['Points']) == 160
                and int(_score_player(v, host_id)['Kills']) == 2
                and int(_score_player(v, client_id)['Points']) == 25
                and int(_score_player(v, client_id)['Deaths']) == 1
                and int((v.get('teamPoints') or [0])[0]) == 195
                and int((v.get('teamPoints') or [0, 0])[1]) == 25
                for v in sc.values()
            ),
            timeout=14.0,
        )
        p2a_ok = all(
            int(_score_player(sc2a[r], host_id)['Points']) == 160
            and int(_score_player(sc2a[r], host_id)['Kills']) == 2
            and int(_score_player(sc2a[r], client_id)['Points']) == 25
            and int(_score_player(sc2a[r], client_id)['Deaths']) == 1
            for r in cluster.roles
        )
        checks.add('points_forced_ejection_vs_bailout.combat_eject_60_and_25_zero_death',
                   1 if p2a_ok else 0, '==', 1, 'flag', phase='points_forced_ejection_vs_bailout',
                   hint=f'Forced ejection mismatch: H={sc2a["Host"]["players"]} C={sc2a["Client"]["players"]}')
        # Dwell so BOTH Host "+60 PTS Forced Ejection" and Client "+25 PTS Pilot Survived" toasts show clearly!
        time.sleep(2.4)

        # 2b) Healthy Jet Bailout edge case: Client respawns at 100% HP with ZERO combat damage and ejects!
        #     Expected: Client -25 PTS (25 -> 0), 0 extra Deaths; Host stays 160 PTS, 2K (0 attacker credit)!
        _respawn_client(cluster, client_id, c_life1 + 2)
        time.sleep(0.9)
        cluster.cmd('Client', 'eject')

        sc2b = _wait_all_scores(
            cluster,
            lambda sc: all(
                int(_score_player(v, host_id)['Points']) == 160
                and int(_score_player(v, host_id)['Kills']) == 2
                and int(_score_player(v, client_id)['Points']) == 0
                and int(_score_player(v, client_id)['Deaths']) == 1
                and int((v.get('teamPoints') or [0, 0])[1]) == 0
                for v in sc.values()
            ),
            timeout=14.0,
        )
        p2b_ok = all(
            int(_score_player(sc2b[r], host_id)['Points']) == 160
            and int(_score_player(sc2b[r], host_id)['Kills']) == 2
            and int(_score_player(sc2b[r], client_id)['Points']) == 0
            and int(_score_player(sc2b[r], client_id)['Deaths']) == 1
            for r in cluster.roles
        )
        checks.add('points_forced_ejection_vs_bailout.healthy_bailout_minus_25_no_kill',
                   1 if p2b_ok else 0, '==', 1, 'flag', phase='points_forced_ejection_vs_bailout',
                   hint=f'Healthy bailout mismatch: H={sc2b["Host"]["players"]} C={sc2b["Client"]["players"]}')
        phase_summaries['points_forced_ejection_vs_bailout'] = (
            f'CombatEject(+60/+25, 0D)={p2a_ok}, HealthyBailout(-25, 0K/0D)={p2b_ok}'
        )
        time.sleep(2.0)

        # ── Phase 3: Friendly Fire Cooldown (-25 ONCE) & Self-Crash (-50 Negative Total) ──
        _respawn_client(cluster, client_id, c_life1 + 3)
        time.sleep(0.8)
        cluster.telemetry_mark('points_friendly_fire_and_crash')
        time.sleep(0.5)

        obs_hp_before = int(_player(cluster.cmd('Host', 'status'), obs_id)['aircraft']['hp'])
        # Fire 5 rapid friendly-fire hits from Host onto Team 1 teammate Observer within 0.4s ->
        # TDM must suppress ALL damage AND rate-limit Friendly Fire Hit to ONE -25 penalty (160 -> 135)!
        for _ in range(5):
            cluster.cmd('Host', 'points_trigger', op='damage_peer', victim=obs_id, attacker=host_id, amount=60, weapon='GAU-12')
            time.sleep(0.06)

        _wait_all_scores(
            cluster,
            lambda sc: all(int(_score_player(v, host_id)['Points']) == 135 for v in sc.values()),
            timeout=10.0,
        )
        time.sleep(0.7)
        sc3a_settle = cluster.all_cmd('scores')
        obs_ac_after = (_player(cluster.cmd('Host', 'status'), obs_id) or {}).get('aircraft') or {}
        obs_hp_after = int(obs_ac_after.get('hp') or -1)
        ff_ok = (
            obs_hp_after == obs_hp_before
            and all(int(_score_player(sc3a_settle[r], host_id)['Points']) == 135 for r in cluster.roles)
            and all(int((sc3a_settle[r].get('teamPoints') or [0])[0]) == 170 for r in cluster.roles)
        )
        checks.add('points_friendly_fire_and_crash.ff_cooldown_minus_25_once_and_zero_dmg',
                   1 if ff_ok else 0, '==', 1, 'flag', phase='points_friendly_fire_and_crash',
                   hint=f'FF cooldown failed: obs_hp {obs_hp_before}->{obs_hp_after}, Host pts={[int(_score_player(sc3a_settle[r], host_id)["Points"]) for r in cluster.roles]}')
        time.sleep(1.5)

        # Self-Crash on Client -> Client drops from 0 to -50 PTS (negative total allowed!) + 2nd Death!
        cluster.cmd('Host', 'points_trigger', op='crash_peer', victim=client_id)
        sc3b = _wait_all_scores(
            cluster,
            lambda sc: all(
                int(_score_player(v, client_id)['Points']) == -50
                and int(_score_player(v, client_id)['Deaths']) == 2
                and int((v.get('teamPoints') or [0, 0])[1]) == -50
                for v in sc.values()
            ),
            timeout=14.0,
        )
        crash_ok = all(
            int(_score_player(sc3b[r], client_id)['Points']) == -50
            and int(_score_player(sc3b[r], client_id)['Deaths']) == 2
            and int((sc3b[r].get('teamPoints') or [0, 0])[1]) == -50
            for r in cluster.roles
        )
        checks.add('points_friendly_fire_and_crash.self_crash_negative_50_synced',
                   1 if crash_ok else 0, '==', 1, 'flag', phase='points_friendly_fire_and_crash',
                   hint=f'Self-crash negative total mismatch: {sc3b}')
        phase_summaries['points_friendly_fire_and_crash'] = (
            f'FFCooldown(-25 once, ObsHP={obs_hp_after})={ff_ok}, SelfCrash(Client=-50, 2D)={crash_ok}'
        )
        time.sleep(2.2)

        # ── Phase 4a: Mid-Match Disconnect & Reserved Reconnect Preservation ──
        _respawn_client(cluster, client_id, c_life1 + 4)
        time.sleep(0.8)
        cluster.telemetry_mark('points_reconnect_preservation')
        cluster.cmd('Host', 'allow_mid_join', enabled=False)
        time.sleep(0.25)
        cluster.cmd('Client', 'disconnect')
        _wait_role(
            cluster, 'Host',
            lambda st: _player(st, client_id) is not None and not _player(st, client_id)['connected'],
            timeout=15.0,
        )
        cluster.cmd('Client', 'reconnect')
        _wait_all_status(
            cluster,
            lambda st: (
                st['Client'].get('state') == 'ClientLobby'
                and bool(st['Client'].get('canJoinRunningMission'))
                and bool((_player(st['Client'], client_id) or {}).get('modsVerified'))
                and bool((_player(st['Host'], client_id) or {}).get('connected'))
            ),
            timeout=25.0,
        )
        cluster.cmd('Client', 'join_mission')
        _wait_all_status(
            cluster,
            lambda st: (
                st['Client'].get('state') == 'InGame'
                and (_player(st['Client'], client_id) or {}).get('aircraft') is not None
                and (_player(st['Host'], client_id) or {}).get('aircraft') is not None
            ),
            timeout=35.0,
        )
        cluster.cmd('Client', 'hold', enabled=True)
        time.sleep(1.0)

        sc4 = _wait_all_scores(
            cluster,
            lambda sc: all(
                int(_score_player(v, host_id)['Points']) == 135
                and int(_score_player(v, obs_id)['Points']) == 35
                and int(_score_player(v, client_id)['Points']) == -50
                and int((v.get('teamPoints') or [0, 0])[0]) == 170
                and int((v.get('teamPoints') or [0, 0])[1]) == -50
                for v in sc.values()
            ),
            timeout=14.0,
        )
        reconn_ok = all(
            int(_score_player(sc4[r], host_id)['Points']) == 135
            and int(_score_player(sc4[r], host_id)['Kills']) == 2
            and int(_score_player(sc4[r], obs_id)['Points']) == 35
            and int(_score_player(sc4[r], obs_id)['Assists']) == 1
            and int(_score_player(sc4[r], client_id)['Points']) == -50
            and int(_score_player(sc4[r], client_id)['Deaths']) == 2
            and int((sc4[r].get('teamPoints') or [0, 0])[0]) == 170
            and int((sc4[r].get('teamPoints') or [0, 0])[1]) == -50
            for r in cluster.roles
        )
        checks.add('points_reconnect_preservation.canonical_points_and_negative_total_preserved',
                   1 if reconn_ok else 0, '==', 1, 'flag', phase='points_reconnect_preservation',
                   hint=f'Points diverged after mid-match reconnect: {sc4}')

        # ── Phase 4b: Open Live TAB Scoreboard UI for Visual Showcase ──────
        cluster.cmd('Host', 'scoreboard_ui', open=True)
        cluster.cmd('Client', 'scoreboard_ui', open=True)
        cluster.telemetry_mark('points_live_tab_scoreboard')
        time.sleep(4.0)
        cluster.cmd('Host', 'scoreboard_ui', open=False)
        cluster.cmd('Client', 'scoreboard_ui', open=False)
        time.sleep(0.5)
        phase_summaries['points_live_tab_scoreboard'] = (
            f'ReconnectPreserved={reconn_ok} (Host=+135/2K, Observer=+35/1A, Client=-50/2D, T1=+170, T2=-50)'
        )
    finally:
        for r in ('Host', 'Client'):
            try:
                cluster.cmd(r, 'scoreboard_ui', open=False)
            except Exception:
                pass
        if capture_video:
            for r in ('Host', 'Client'):
                try:
                    cluster.cmd(r, 'video_capture', op='stop')
                except Exception:
                    pass
        for r in cluster.roles:
            try:
                cluster.cmd(r, 'test_motion', enabled=False)
            except Exception:
                pass
        cluster.set_network()
        meta, traces = cluster.telemetry_stop()

    return dict(
        checks=checks,
        metrics=dict(phase_summaries=phase_summaries),
        telemetry_files={r: m.get('file') for r, m in meta.items()},
    )
