"""Scenario #13: Modded Aircrafts, Modded Weapons & 3-Player Team Dogfight (2v1 TDM).

Exercises real community-modded aircraft & weapons across 3 headless game instances in Team Dogfight:
  1. modded_catalog_and_3ship_formation : Host (Team 1, modded NATO fighter e.g. F-15C MSIP II),
     Client (Team 1 teammate, modded F-16C 50 / F/A-18C), and Observer (Team 2 enemy, modded Su-33 / Su-27SM)
     spawn with exact modded archetypes/loadouts and hold tight 3-ship formation across all 6 pairwise views.
  2. tdm_teammate_friendly_fire_guard   : Team 1 Client fires modded cannon burst squarely into Team 1
     teammate Host -> TDM friendly-fire suppression blocks damage (Host HP stays 100%, 0 team-kill).
  3. modded_weapons_vs_enemy_team_wan   : Under 140 ms WAN / 4% loss, Team 1 engages Team 2 Observer
     with modded cannon & modded IR/AAM missile -> real damage/kill sync across all 3 peers, Team 1
     scoreboard increments identically (T1=1/1/1, T2=0/0/0), and Observer respawns into fresh modded jet.
"""
import math
import time

from agent_suite.framework import CheckRegistry
from agent_suite.scenarios.formation_sync import _health_stats, _wait_until_host_time
from agent_suite.scenarios.three_peer_mixed_wan import _pair_lag_stats


def _player(status, peer_id):
    return next((p for p in (status.get('players') or []) if p['peer'] == peer_id), None)


def _pick_aircraft(catalog, preferred, exclude=()):
    cat_set = set(catalog or [])
    for name in preferred:
        if name in cat_set and name not in exclude:
            return name
    for name in (catalog or []):
        if name not in exclude:
            return name
    return 'AV8B'


def _pick_a2a_loadout(loadouts):
    names = list(loadouts or [])
    for kw in ('Air Superiority', 'CAP', 'Interceptor', 'Air-to-Air', 'Dogfight', 'A2A', 'Fleet Defense', 'Standard'):
        for n in names:
            if kw.lower() in n.lower():
                return n
    non_clean = [n for n in names if 'clean' not in n.lower()]
    return non_clean[0] if non_clean else (names[0] if names else 'Clean')


def _pick_missile_store(ac):
    stores = (ac or {}).get('stores') or []
    # Prefer IR / short-to-medium AAMs that lock cleanly without needing long SARH burn.
    for kw in ('AIM-9', 'AIM9', 'R-73', 'R73', 'R-60', 'R60', 'Magic', 'Python', 'IRIS', 'AIM-120', 'AIM120', 'AIM-7', 'AIM7', 'R-27', 'R27'):
        for s in stores:
            t = str(s.get('type') or '')
            if kw.lower() in t.lower() and int(s.get('count') or 0) > 0:
                return t
    for s in stores:
        if int(s.get('count') or 0) > 0 and s.get('type'):
            return str(s['type'])
    return None


def _all_6_pair_p95(traces, t_start, t_end):
    pairs = {
        'H->C': _pair_lag_stats(traces, 'Host', 1, 2, t_start, t_end, target_gap_x=-35.0),
        'H->O': _pair_lag_stats(traces, 'Host', 1, 3, t_start, t_end, target_gap_x=35.0),
        'C->H': _pair_lag_stats(traces, 'Client', 2, 1, t_start, t_end, target_gap_x=35.0),
        'C->O': _pair_lag_stats(traces, 'Client', 2, 3, t_start, t_end, target_gap_x=70.0),
        'O->H': _pair_lag_stats(traces, 'Observer', 3, 1, t_start, t_end, target_gap_x=-35.0),
        'O->C': _pair_lag_stats(traces, 'Observer', 3, 2, t_start, t_end, target_gap_x=-70.0),
    }
    return {k: round(abs(v['along_p95']) if v['along_p95'] is not None else 999.0, 3) for k, v in pairs.items()}


def _enter_modded_tdm_flight(cluster):
    # Ensure all 3 peers connect to Host lobby (with late fallback join only if truly Disconnected).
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

    # Wait for Mod Sync verification across all 3 peers.
    deadline = time.monotonic() + 60.0
    while time.monotonic() < deadline:
        invs = [cluster.cmd(r, 'mod_sync_status') for r in cluster.roles]
        if all(s.get('players') and len(s['players']) == 3 and all(p.get('verified') for p in s['players']) for s in invs):
            break
        time.sleep(0.3)
    else:
        raise TimeoutError('Timed out waiting for 3-peer mod verification')

    catalog = cluster.cmd('Host', 'aircraft_catalog') or []
    host_ac = _pick_aircraft(catalog, ('F-15C MSIP II', 'F-15C 32nd', 'F-16C 50', 'F/A-18C', 'F4E', 'AV8B'))
    client_ac = _pick_aircraft(catalog, ('F-16C 50', 'F/A-18C', 'Mirage 2000-5F', 'F-15E', 'F5E', 'AV8B'), exclude=(host_ac,))
    obs_ac = _pick_aircraft(catalog, ('Su-33', 'Su-27SM', 'MiG-29S', 'Su-27S', 'Mig23MLA', 'AV8B'), exclude=(host_ac, client_ac))

    host_lo = _pick_a2a_loadout(cluster.cmd('Host', 'catalog', aircraft=host_ac))
    client_lo = _pick_a2a_loadout(cluster.cmd('Host', 'catalog', aircraft=client_ac))
    obs_lo = _pick_a2a_loadout(cluster.cmd('Host', 'catalog', aircraft=obs_ac))

    # Mode 1 = TeamDogfight, Spawn 0 = Air, Map = ActionIsland2
    cluster.cmd('Host', 'selection', map='ActionIsland2', mode=1, spawn=0, aircraft=host_ac, loadout=host_lo)
    cluster.cmd('Client', 'selection', aircraft=client_ac, loadout=client_lo)
    cluster.cmd('Observer', 'selection', aircraft=obs_ac, loadout=obs_lo)
    cluster.cmd('Host', 'team', team=1)
    cluster.cmd('Client', 'team', team=1)
    cluster.cmd('Observer', 'team', team=2)
    time.sleep(0.5)

    cur = cluster.all_cmd('status')
    for role, state in cur.items():
        me = next(p for p in state['players'] if p['peer'] == state['local'])
        if not me['ready']:
            cluster.cmd(role, 'ready')
    cluster.until(lambda s: all(p['ready'] for p in s['Host']['players']), timeout=30, label='3 TDM peers ready')
    cluster.cmd('Host', 'start')
    flight = cluster.until(
        lambda s: all(
            v.get('state') == 'InGame'
            and len(v.get('players') or []) == 3
            and all(p.get('aircraft') for p in v['players'])
            and float(v.get('hostTime') or 0) > 0
            for v in s.values()
        ),
        timeout=90, label='3 modded TDM peers InGame',
    )
    return flight, dict(Host=(host_ac, host_lo), Client=(client_ac, client_lo), Observer=(obs_ac, obs_lo), catalog_count=len(catalog))


def _dist3(a, b):
    if not a or not b or len(a) < 3 or len(b) < 3:
        return 999999.0
    return math.sqrt((a[0] - b[0]) ** 2 + (a[1] - b[1]) ** 2 + (a[2] - b[2]) ** 2)


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    cluster.wait_ready(timeout=60)
    flight, picks = _enter_modded_tdm_flight(cluster)
    time.sleep(1.5)

    # Team Dogfight spawns Team 1 & Team 2 at separate airfields (~16-21 km apart).
    # Stage all 3 modded aircraft onto the Host anchor and allow Host's anti-teleport gate
    # to smoothly admit the cross-map staging BEFORE starting telemetry & video capture.
    for role in cluster.roles:
        cluster.cmd(role, 'hold', enabled=True)
    st_init = cluster.all_cmd('status')
    anchor = _player(st_init['Host'], 1)['aircraft']['absolutePosition']
    bx, by, bz = anchor[0], max(anchor[1], 1400.0), anchor[2]
    t_stage = float(st_init['Host']['hostTime']) + 0.5
    cluster.cmd('Host', 'test_motion', enabled=True, absoluteStart=[bx, by, bz],
                velocity=[0.0, 0.0, 1.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_stage)
    cluster.cmd('Client', 'test_motion', enabled=True, absoluteStart=[bx - 35.0, by, bz],
                velocity=[0.0, 0.0, 1.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_stage)
    cluster.cmd('Observer', 'test_motion', enabled=True, absoluteStart=[bx + 35.0, by, bz],
                velocity=[0.0, 0.0, 1.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_stage)
    stage_deadline = time.monotonic() + 24.0
    while time.monotonic() < stage_deadline:
        st_chk = cluster.all_cmd('status')
        h_pos = ((_player(st_chk['Host'], 1) or {}).get('aircraft') or {}).get('absolutePosition')
        c_on_h = ((_player(st_chk['Host'], 2) or {}).get('aircraft') or {}).get('absolutePosition')
        o_on_h = ((_player(st_chk['Host'], 3) or {}).get('aircraft') or {}).get('absolutePosition')
        o_on_c = ((_player(st_chk['Client'], 3) or {}).get('aircraft') or {}).get('absolutePosition')
        c_on_o = ((_player(st_chk['Observer'], 2) or {}).get('aircraft') or {}).get('absolutePosition')
        if (
            _dist3(h_pos, c_on_h) < 120.0
            and _dist3(h_pos, o_on_h) < 120.0
            and _dist3(h_pos, o_on_c) < 140.0
            and _dist3(h_pos, c_on_o) < 140.0
        ):
            break
        time.sleep(0.35)
    time.sleep(0.6)

    cluster.telemetry_start(interval_ms=50, phase='modded_tdm_setup', capacity=16000)
    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        cluster.cmd('Host', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=-20.0, backDist=55.0, upDist=16.0, lookAhead=32.0, fov=62.0)
        cluster.cmd('Client', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=20.0, backDist=55.0, upDist=16.0, lookAhead=32.0, fov=62.0)

    phase_summaries = {}
    meta, traces = {}, {}
    tdm_ff_ok = False
    modded_types_ok = False
    wan_cannon_ok = False
    wan_missile_ok = False
    tdm_score_ok = False
    obs_respawn_ok = False
    chosen_missile = None

    try:
        # ── Phase 1: Modded Catalog Verification & 3-Ship Formation ────────
        st0 = cluster.all_cmd('status')
        expected_types = {1: picks['Host'][0], 2: picks['Client'][0], 3: picks['Observer'][0]}
        seen_types = {
            role: {pid: ((_player(st0[role], pid) or {}).get('aircraft') or {}).get('type') for pid in (1, 2, 3)}
            for role in cluster.roles
        }
        modded_types_ok = all(seen_types[r] == expected_types for r in cluster.roles)
        checks.add('modded_catalog_and_3ship_formation.all_3_modded_aircraft_synced',
                   1 if modded_types_ok else 0, '==', 1, 'flag',
                   phase='modded_catalog_and_3ship_formation',
                   hint=f'Modded aircraft archetype mismatch across peers: expected={expected_types}, seen={seen_types}')

        anchor = _player(st0['Host'], 1)['aircraft']['absolutePosition']
        bx, by, bz = anchor[0], max(anchor[1], 1400.0), anchor[2]
        t1 = float(st0['Host']['hostTime']) + 1.5
        cluster.cmd('Host', 'test_motion', enabled=True, absoluteStart=[bx, by, bz],
                    velocity=[0.0, 0.0, 145.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t1)
        cluster.cmd('Client', 'test_motion', enabled=True, absoluteStart=[bx - 35.0, by, bz],
                    velocity=[0.0, 0.0, 145.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t1)
        cluster.cmd('Observer', 'test_motion', enabled=True, absoluteStart=[bx + 35.0, by, bz],
                    velocity=[0.0, 0.0, 145.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t1)
        _wait_until_host_time(cluster, t1 + 1.4)
        cluster.telemetry_mark('modded_catalog_and_3ship_formation')
        p1_t_start = float(cluster.cmd('Host', 'status').get('hostTime') or 0.0)
        time.sleep(6.0)
        p1_t_end = float(cluster.cmd('Host', 'status').get('hostTime') or 0.0)

        # ── Phase 2: Team Dogfight Friendly-Fire Guard (Team 1 Client -> Team 1 Host) ──
        cluster.telemetry_mark('tdm_teammate_friendly_fire_guard')
        for role in cluster.roles:
            cluster.cmd(role, 'test_motion', enabled=False)
        st_ff_pre = cluster.all_cmd('status')
        h_hp_before = int(_player(st_ff_pre['Host'], 1)['aircraft']['hp'])
        c_ammo_before_ff = int(_player(st_ff_pre['Client'], 2)['aircraft']['gunAmmo'] or 0)

        # Move Observer cleanly off-axis while Team 1 Client lines up a point-blank 160m burst on Team 1 Host!
        h_now = _player(st_ff_pre['Host'], 1)['aircraft']['absolutePosition']
        cluster.cmd('Observer', 'test_motion', enabled=True, absoluteStart=[h_now[0] + 350.0, h_now[1] + 50.0, h_now[2] + 350.0],
                    velocity=[0.0, 0.0, 1.0], yawDegreesPerSecond=0.0, alignForward=True,
                    startHostTime=float(st_ff_pre['Host']['hostTime']) + 0.3)
        time.sleep(0.5)
        cluster.cmd('Observer', 'test_motion', enabled=False)

        cluster.cmd('Client', 'aim_at', target=1, distance=160.0)
        time.sleep(0.55)
        cluster.cmd('Client', 'gun', seconds=0.45)
        time.sleep(1.3)

        st_ff_post = cluster.all_cmd('status')
        h_hp_after = {r: int(_player(st_ff_post[r], 1)['aircraft']['hp']) for r in cluster.roles}
        c_ammo_after_ff = int(_player(st_ff_post['Client'], 2)['aircraft']['gunAmmo'] or 0)
        sc_ff = cluster.all_cmd('scores')
        t1_kills_ff = {r: int((sc_ff[r].get('teams') or [0])[0]) for r in cluster.roles}
        tdm_ff_ok = (
            c_ammo_after_ff < c_ammo_before_ff
            and all(hp == h_hp_before for hp in h_hp_after.values())
            and all(k == 0 for k in t1_kills_ff.values())
        )
        checks.add('tdm_teammate_friendly_fire_guard.teammate_cannon_suppressed',
                   1 if tdm_ff_ok else 0, '==', 1, 'flag',
                   phase='tdm_teammate_friendly_fire_guard',
                   hint=f'TDM teammate friendly fire was NOT suppressed! Host HP {h_hp_before}->{h_hp_after}, ammo {c_ammo_before_ff}->{c_ammo_after_ff}, T1 kills={t1_kills_ff}.')
        phase_summaries['tdm_teammate_friendly_fire_guard'] = (
            f'Team 1 {picks["Client"][0]} shot Team 1 {picks["Host"][0]} at 160m (ammo {c_ammo_before_ff}->{c_ammo_after_ff}): '
            f'Host HP={h_hp_before}->{h_hp_after}, T1 kills={t1_kills_ff}'
        )

        # ── Phase 3: Modded Weapons vs Enemy Team 2 Under 140ms WAN / 4% Loss ──
        cluster.telemetry_mark('modded_weapons_vs_enemy_team_wan')
        cluster.set_network(delay_ms=70, jitter_ms=20, loss=0.04, duplicate=0.01)
        time.sleep(0.4)

        st_wan_pre = cluster.all_cmd('status')
        obs_hp_before = int(_player(st_wan_pre['Host'], 3)['aircraft']['hp'])
        # 3a. Team 1 Client fires modded cannon into Team 2 Observer (modded Su-33/Su-27SM) at 170m under WAN!
        cluster.cmd('Client', 'aim_at', target=3, distance=170.0)
        time.sleep(0.85)  # Allow 140ms WAN pose to converge cleanly on Host before firing.
        cluster.cmd('Client', 'gun', seconds=0.30)
        time.sleep(1.5)

        try:
            st_gun_post = cluster.until(
                lambda s: (
                    int((_player(s['Host'], 3).get('aircraft') or {}).get('hp') or -1)
                    == int((_player(s['Client'], 3).get('aircraft') or {}).get('hp') or -2)
                    == int((_player(s['Observer'], 3).get('aircraft') or {}).get('hp') or -3)
                ),
                timeout=8.0, interval=0.25, label='3-way modded cannon HP convergence',
            )
        except TimeoutError:
            st_gun_post = cluster.all_cmd('status')
        obs_hp_gun = {r: int(((_player(st_gun_post[r], 3) or {}).get('aircraft') or {}).get('hp') or -1) for r in cluster.roles}
        wan_cannon_ok = all(hp < obs_hp_before for hp in obs_hp_gun.values()) and len(set(obs_hp_gun.values())) == 1
        checks.add('modded_weapons_vs_enemy_team_wan.modded_cannon_3way_hit_parity',
                   1 if wan_cannon_ok else 0, '==', 1, 'flag',
                   phase='modded_weapons_vs_enemy_team_wan',
                   hint=f'Modded cannon hit on Team 2 {picks["Observer"][0]} failed to converge: {obs_hp_before}->{obs_hp_gun}')

        # 3b. Team 1 Host locks & launches a modded missile at Team 2 Observer -> kill + 3-way Team scoreboard!
        h_ac_now = _player(st_gun_post['Host'], 1)['aircraft']
        chosen_missile = _pick_missile_store(h_ac_now)
        obs_pos = _player(st_gun_post['Host'], 3)['aircraft']['absolutePosition']
        t_msl = float(st_gun_post['Host']['hostTime']) + 1.0
        # Put Observer flying smoothly away at 130 m/s, Host 900 m directly behind on 6 o'clock!
        cluster.cmd('Observer', 'test_motion', enabled=True,
                    absoluteStart=[obs_pos[0], max(obs_pos[1], 1400.0), obs_pos[2]],
                    velocity=[0.0, 0.0, 130.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_msl)
        cluster.cmd('Host', 'test_motion', enabled=True,
                    absoluteStart=[obs_pos[0], max(obs_pos[1], 1400.0), obs_pos[2] - 850.0],
                    velocity=[0.0, 0.0, 130.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_msl)
        cluster.cmd('Client', 'test_motion', enabled=True,
                    absoluteStart=[obs_pos[0] - 180.0, max(obs_pos[1], 1400.0) + 60.0, obs_pos[2] - 900.0],
                    velocity=[0.0, 0.0, 130.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_msl)
        time.sleep(1.5)
        cluster.cmd('Host', 'radar', active=True, target=3)
        time.sleep(0.5)

        seen_msl = {'Host': False, 'Client': False, 'Observer': False}
        if chosen_missile:
            cluster.cmd('Host', 'select_weapon', weapon=chosen_missile)
            time.sleep(0.25)
            cluster.cmd('Host', 'release', weapon=chosen_missile)
            msl_deadline = time.monotonic() + 10.0
            while time.monotonic() < msl_deadline:
                ms = cluster.all_cmd('missile_status')
                any_air = False
                for r in cluster.roles:
                    m_list = [m for m in (ms[r].get('launched') or []) if m.get('name') == chosen_missile and not m.get('hasExploded')]
                    if m_list:
                        seen_msl[r] = True
                        any_air = True
                if all(seen_msl.values()) and not any_air:
                    break
                time.sleep(0.14)
        wan_missile_ok = bool(chosen_missile) and all(seen_msl.values())
        checks.add('modded_weapons_vs_enemy_team_wan.modded_missile_replicated_all_3',
                   1 if wan_missile_ok else 0, '==', 1, 'flag',
                   phase='modded_weapons_vs_enemy_team_wan',
                   hint=f'Modded missile {chosen_missile} failed to replicate across all 3 peers: {seen_msl}')

        # Ensure Team 2 Observer is killed cleanly (either by the modded missile or finishing canonical hit)
        # so we verify 3-way TDM team score parity AND modded aircraft respawn!
        cluster.set_network()
        time.sleep(0.8)
        st_post_msl = cluster.all_cmd('status')
        if _player(st_post_msl['Host'], 3).get('alive'):
            cluster.cmd('Host', 'hit', peer=3, source=1, amount=10000)

        try:
            cluster.until(
                lambda s: all(not (_player(s[r], 3) or {}).get('alive') for r in cluster.roles),
                timeout=10.0, interval=0.25, label='Team 2 Observer killed on all 3 peers',
            )
        except TimeoutError:
            pass
        time.sleep(0.5)
        sc_kill = cluster.all_cmd('scores')
        t1_kills = {r: int((sc_kill[r].get('teams') or [0, 0])[0]) for r in cluster.roles}
        t2_kills = {r: int((sc_kill[r].get('teams') or [0, 0])[1]) for r in cluster.roles}
        tdm_score_ok = all(v == 1 for v in t1_kills.values()) and all(v == 0 for v in t2_kills.values())
        checks.add('modded_weapons_vs_enemy_team_wan.tdm_team_score_3way_parity',
                   1 if tdm_score_ok else 0, '==', 1, 'flag',
                   phase='modded_weapons_vs_enemy_team_wan',
                   hint=f'TDM team scores diverged across 3 peers: T1={t1_kills}, T2={t2_kills}')

        # Respawn Observer into a fresh life of its modded jet!
        cluster.cmd('Observer', 'respawn')
        obs_respawn_ok = False
        try:
            cluster.until(
                lambda s: all(
                    (_player(s[r], 3) or {}).get('alive')
                    and int((_player(s[r], 3) or {}).get('life') or 0) >= 2
                    and ((_player(s[r], 3) or {}).get('aircraft') or {}).get('type') == picks['Observer'][0]
                    for r in cluster.roles
                ),
                timeout=20.0, interval=0.35, label='Observer respawned in modded aircraft',
            )
            obs_respawn_ok = True
        except TimeoutError:
            pass
        checks.add('modded_weapons_vs_enemy_team_wan.modded_respawn_clean',
                   1 if obs_respawn_ok else 0, '==', 1, 'flag',
                   phase='modded_weapons_vs_enemy_team_wan',
                   hint='Observer failed to respawn into fresh modded aircraft.')
        phase_summaries['modded_weapons_vs_enemy_team_wan'] = (
            f'WAN 140ms/4%: cannon on {picks["Observer"][0]} HP={obs_hp_before}->{obs_hp_gun} | '
            f'missile {chosen_missile} seen={seen_msl} | TDM T1={t1_kills} T2={t2_kills} | respawn={obs_respawn_ok}'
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

    p1_lag = _all_6_pair_p95(traces, p1_t_start, p1_t_end)
    worst_p1 = max(p1_lag.values()) if p1_lag else 999.0
    checks.add('modded_catalog_and_3ship_formation.all_6_views_along_lag_p95',
               worst_p1, '<=', 5.5, 'm', phase='modded_catalog_and_3ship_formation',
               hint=f'Modded 3-ship formation lagged on one or more pairwise views: {p1_lag}')
    phase_summaries['modded_catalog_and_3ship_formation'] = (
        f'Catalog={picks["catalog_count"]} aircraft | H={picks["Host"][0]} ({picks["Host"][1]}), '
        f'C={picks["Client"][0]} ({picks["Client"][1]}), O={picks["Observer"][0]} ({picks["Observer"][1]}) | '
        f'6-view p95={p1_lag}'
    )

    gh = _health_stats(traces['Host']['samples'])
    gc = _health_stats(traces['Client']['samples'])
    go = _health_stats(traces['Observer']['samples'])
    checks.add('global.host_dt_p95', gh['dt_ms']['p95'] or 0, '<=', 65.0, 'ms', phase='global', peer='Host',
               hint='Host P95 frame time degraded during modded TDM.')
    checks.add('global.client_dt_p95', gc['dt_ms']['p95'] or 0, '<=', 65.0, 'ms', phase='global', peer='Client',
               hint='Client P95 frame time degraded during modded TDM.')
    checks.add('global.observer_dt_p95', go['dt_ms']['p95'] or 0, '<=', 65.0, 'ms', phase='global', peer='Observer',
               hint='Observer P95 frame time degraded during modded TDM.')
    checks.add('global.dropped_reliable',
               int(gh.get('dropped_reliable_delta') or 0) + int(gc.get('dropped_reliable_delta') or 0) + int(go.get('dropped_reliable_delta') or 0),
               '==', 0, 'packets', phase='global',
               hint='Reliable packets were dropped during modded TDM.')

    return dict(
        checks=checks,
        metrics=dict(
            phase_summaries=phase_summaries,
            global_health=dict(host=gh, client=gc, observer=go),
            phases=dict(modded_catalog_and_3ship_formation=p1_lag),
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
