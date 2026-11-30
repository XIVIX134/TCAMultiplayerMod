"""Scenario #10: Air-to-Ground Ordnance — Bombs (Mk82), Cluster Bomblets (CBU87/Mk20), Craters & 25mm AP Strafing.

Exercises real Campaign PvE (Mission T04) Air-to-Ground combat across 2 headless game instances:
  1. host_bomb_drop_crater_and_splash : Host drops live Mk82/CBU87 bomb onto live USSR ground vehicle ->
     munition replicated on both peers, store parity, synced crater creation, vehicle damage/kill parity.
  2. client_a2g_ordnance_and_bomblets_wan : Under 120ms WAN / 3% loss, Client releases cluster bomb
     (CBU87/Mk20) or AGM/Mk82 onto live USSR armor -> munition & submunition Bomblets materialize on
     both peers, store count & ground damage/crater parity.
  3. client_25mm_ap_ground_strafing   : Client performs 25mm AP diving strafing run (300m slant range)
     onto live USSR armor -> real ballistic ground hits, vehicle HP/destruction parity, ammo parity &
     campaign ticket parity.
"""
import math
import time

from agent_suite.framework import CheckRegistry
from agent_suite.scenarios.campaign_pve_stress import (
    _click_button,
    _entity_by_id,
    _entity_hp,
    _runtime_matches,
    _wait_all,
)
from agent_suite.scenarios.formation_sync import _health_stats


def _player(status, peer_id):
    return next((p for p in (status.get('players') or []) if p['peer'] == peer_id), None)


def _dist3(a, b):
    if not a or not b:
        return 1e9
    return math.sqrt((a[0] - b[0]) ** 2 + (a[1] - b[1]) ** 2 + (a[2] - b[2]) ** 2)


def _wait_peer_converged(cluster, peer_id, max_dist=18.0, timeout=5.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        st = cluster.all_cmd('status')
        ph = (_player(st['Host'], peer_id) or {}).get('aircraft') or {}
        pc = (_player(st['Client'], peer_id) or {}).get('aircraft') or {}
        ah = ph.get('absolutePosition')
        ac = pc.get('absolutePosition')
        if ah and ac and _dist3(ah, ac) <= max_dist:
            return True
        time.sleep(0.15)
    return False


def _store_count(ac, weapon_name):
    if not ac:
        return 0
    return sum(int(s.get('count') or 0) for s in (ac.get('stores') or []) if s.get('type') == weapon_name)


def _pick_a2g_weapon(ac, prefer):
    for w in prefer:
        if _store_count(ac, w) >= 1:
            return w
    return None


def _pick_live_enemy_vehicle(status_h, status_c, exclude_ids=(), prefer_soft=False):
    c_live = {
        c['id']: c for c in (status_c.get('campaign') or [])
        if c.get('table') == '_clientVehicles' and c.get('instance') and c.get('damage')
        and not c['damage'][0].get('dead') and (_entity_hp(c) or 0) > 0
    }
    candidates = [
        h for h in (status_h.get('campaign') or [])
        if h.get('table') == '_hostVehicles'
        and h.get('id') in c_live
        and h.get('id') not in exclude_ids
        and h.get('coalition') == 'Red'
        and h.get('instance')
        and h.get('worldPos')
        and h.get('damage')
        and not h['damage'][0].get('dead')
        and (_entity_hp(h) or 0) > 0
    ]
    if not candidates:
        return None
    if prefer_soft:
        soft = [c for c in candidates if any(k in str(c.get('archetype') or '') for k in ('BMP', 'BTR', 'ZSU', 'M113', 'Ural', 'Shilka'))]
        if soft:
            return soft[0]
    return candidates[0]


def _poll_a2g_drop(cluster, weapon_name, timeout=12.0, interval=0.14):
    seen_h = seen_c = False
    max_bomblets_h = max_bomblets_c = 0
    airborne_once = False
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        ms = cluster.all_cmd('missile_status')
        mh = [m for m in (ms['Host'].get('launched') or []) if m.get('name') == weapon_name and not m.get('hasExploded')]
        mc = [m for m in (ms['Client'].get('launched') or []) if m.get('name') == weapon_name and not m.get('hasExploded')]
        bh = int(ms['Host'].get('activeBomblets') or 0)
        bc = int(ms['Client'].get('activeBomblets') or 0)
        max_bomblets_h = max(max_bomblets_h, bh)
        max_bomblets_c = max(max_bomblets_c, bc)
        if mh:
            seen_h = True
            airborne_once = True
        if mc:
            seen_c = True
            airborne_once = True
        if airborne_once and not mh and not mc and bh == 0 and bc == 0:
            break
        time.sleep(interval)
    return dict(
        seen_h=seen_h,
        seen_c=seen_c,
        max_bomblets_h=max_bomblets_h,
        max_bomblets_c=max_bomblets_c,
    )


def _enter_a2g_campaign(cluster):
    cluster.until(
        lambda cur: all(
            s.get('state') in ('HostingLobby', 'ClientLobby')
            and len(s.get('players') or []) == len(cluster.roles)
            for s in cur.values()
        ),
        timeout=60, label='campaign lobby connected',
    )
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        invs = [cluster.cmd(role, 'mod_sync_status') for role in cluster.roles]
        if all(s.get('players') and all(p.get('verified') for p in s['players']) for s in invs):
            break
        time.sleep(0.3)
    else:
        raise TimeoutError('Timed out waiting for campaign mod verification')

    # Host takes 'Base Attack' (Mk82/Mk83 dumb bombs on both vanilla & modded);
    # Client takes 'Light Attack' (CBU87 modded / Mk20 vanilla cluster bombs with Bomblets!).
    cluster.cmd('Host', 'selection', aircraft='AV8B', loadout='Base Attack')
    cluster.cmd('Client', 'selection', aircraft='AV8B', loadout='Light Attack')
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
    return cluster.until(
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


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    cluster.wait_ready(timeout=60)
    flight = _enter_a2g_campaign(cluster)
    time.sleep(2.5)  # Let T04 armored Red convoy spawn and settle onto terrain.

    cluster.telemetry_start(interval_ms=50, phase='a2g_setup', capacity=12000)
    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        cluster.cmd('Host', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=0.0, backDist=36.0, upDist=12.0, lookAhead=40.0, fov=58.0)
        cluster.cmd('Client', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=0.0, backDist=36.0, upDist=12.0, lookAhead=40.0, fov=58.0)

    phase_summaries = {}
    used_entities = set()
    meta, traces = {}, {}

    try:
        # Wait until at least 3 live Red USSR vehicles exist on both Host and Client!
        st0 = _wait_all(
            cluster,
            lambda st: sum(
                1 for h in (st['Host'].get('campaign') or [])
                if h.get('table') == '_hostVehicles' and h.get('coalition') == 'Red'
                and h.get('instance') and h.get('damage') and not h['damage'][0].get('dead')
            ) >= 3 and sum(
                1 for c in (st['Client'].get('campaign') or [])
                if c.get('table') == '_clientVehicles' and c.get('coalition') == 'Red'
                and c.get('instance') and c.get('damage') and not c['damage'][0].get('dead')
            ) >= 3,
            timeout=25.0, interval=0.5,
        )
        for role in cluster.roles:
            cluster.cmd(role, 'hold', enabled=True)

        # ── Phase 1: Host Bomb / Cluster Drop Onto Live USSR Armor ─────────
        cluster.telemetry_mark('host_bomb_drop_crater_and_splash')
        h_ac = _player(st0['Host'], 1)['aircraft']
        h_wep = _pick_a2g_weapon(h_ac, ('CBU87', 'Mk20', 'Mk82', 'Mk82SE', 'Mk82AB', 'Mk83', 'AGM65E', 'AGM64C', 'AGM65D'))
        tgt1 = _pick_live_enemy_vehicle(st0['Host'], st0['Client'], exclude_ids=used_entities, prefer_soft=True)
        if not h_wep or not tgt1:
            raise RuntimeError(f'Missing A2G weapon ({h_wep}) or live Red target ({tgt1}) on Host.')
        eid1 = int(tgt1['id'])
        used_entities.add(eid1)
        hp1_before = _entity_hp(tgt1)
        h_store_before = _store_count(h_ac, h_wep)
        craters_before_1 = int((cluster.cmd('Host', 'craters') or {}).get('active') or 0)

        # Position Host above target (with velocity lead for moving armor) and immediately
        # climb to high orbit (3200m AGL) right after release so T-62 tanks cannot snipe us.
        is_cluster_1 = h_wep in ('CBU87', 'Mk20')
        drop_alt_1 = 620.0 if is_cluster_1 else 540.0
        cluster.cmd('Host', 'aim_at_entity', entity=eid1, backDistance=0.0, altitudeOffset=drop_alt_1,
                    pitchDownDeg=10.0 if not is_cluster_1 else 5.0, leadSeconds=4.2, velocity=[0.0, -90.0, 0.0])
        try:
            cluster.cmd('Client', 'aim_at_entity', entity=eid1, backDistance=2500.0, altitudeOffset=3200.0,
                        pitchDownDeg=42.0)
        except Exception:
            pass
        time.sleep(0.25)

        cluster.cmd('Host', 'release', weapon=h_wep, velocity=[0.0, -90.0, 0.0])
        time.sleep(0.20)
        try:
            cluster.cmd('Host', 'aim_at_entity', entity=eid1, backDistance=2500.0, altitudeOffset=3200.0,
                        pitchDownDeg=42.0)
        except Exception:
            pass
        drop1 = _poll_a2g_drop(cluster, h_wep, timeout=14.0, interval=0.14)
        time.sleep(0.8)

        st1_post = _wait_all(
            cluster,
            lambda st: (
                _store_count(_player(st['Host'], 1)['aircraft'], h_wep) == _store_count(_player(st['Client'], 1)['aircraft'], h_wep)
                and _entity_hp(_entity_by_id(st['Host'], eid1)) == _entity_hp(_entity_by_id(st['Client'], eid1))
            ),
            timeout=8.0, interval=0.3,
        )
        h_store_a1_h = _store_count(_player(st1_post['Host'], 1)['aircraft'], h_wep)
        h_store_a1_c = _store_count(_player(st1_post['Client'], 1)['aircraft'], h_wep)
        hp1_h = _entity_hp(_entity_by_id(st1_post['Host'], eid1))
        hp1_c = _entity_hp(_entity_by_id(st1_post['Client'], eid1))
        dead1_h = (_entity_by_id(st1_post['Host'], eid1) is None) or bool(_entity_by_id(st1_post['Host'], eid1)['damage'][0]['dead'])
        dead1_c = (_entity_by_id(st1_post['Client'], eid1) is None) or bool(_entity_by_id(st1_post['Client'], eid1)['damage'][0]['dead'])
        craters_h1 = int((cluster.cmd('Host', 'craters') or {}).get('active') or 0)
        craters_c1 = int((cluster.cmd('Client', 'craters') or {}).get('active') or 0)

        checks.add('host_bomb_drop_crater_and_splash.bomb_replicated_both_peers',
                   1 if (drop1['seen_h'] and drop1['seen_c']) else 0, '==', 1, 'flag',
                   phase='host_bomb_drop_crater_and_splash',
                   hint=f'Host {h_wep} drop was not replicated on both peers (H={drop1["seen_h"]}, C={drop1["seen_c"]}).')
        checks.add('host_bomb_drop_crater_and_splash.store_count_parity',
                   1 if (h_store_a1_h == h_store_before - 1 and h_store_a1_c == h_store_a1_h) else 0, '==', 1, 'flag',
                   phase='host_bomb_drop_crater_and_splash',
                   hint=f'Store count diverged after Host {h_wep} drop ({h_store_before}->H:{h_store_a1_h}/C:{h_store_a1_c}).')
        checks.add('host_bomb_drop_crater_and_splash.ground_damage_and_crater_parity',
                   1 if ((dead1_h == dead1_c and hp1_h == hp1_c) and craters_h1 >= craters_before_1 and abs(craters_h1 - craters_c1) <= 1
                         and (dead1_h or (hp1_h is not None and hp1_h < hp1_before) or craters_h1 > craters_before_1)) else 0,
                   '==', 1, 'flag', phase='host_bomb_drop_crater_and_splash',
                   hint=f'Ground impact/crater diverged (HP {hp1_before}->H:{hp1_h}/C:{hp1_c}, dead H:{dead1_h}/C:{dead1_c}, craters {craters_before_1}->H:{craters_h1}/C:{craters_c1}).')
        if is_cluster_1:
            checks.add('host_bomb_drop_crater_and_splash.cluster_bomblets_synced',
                       1 if (drop1['max_bomblets_h'] >= 1 and drop1['max_bomblets_c'] >= 1) else 0, '==', 1, 'flag',
                       phase='host_bomb_drop_crater_and_splash',
                       hint=f'Cluster bomb {h_wep} bomblets did not replicate to Client (H={drop1["max_bomblets_h"]}, C={drop1["max_bomblets_c"]}).')
        phase_summaries['host_bomb_drop_crater_and_splash'] = (
            f'Host {h_wep} on {tgt1.get("archetype")}#{eid1}: seen H/C={drop1["seen_h"]}/{drop1["seen_c"]}, '
            f'bomblets H/C={drop1["max_bomblets_h"]}/{drop1["max_bomblets_c"]}, '
            f'HP {hp1_before}->H:{hp1_h}/C:{hp1_c}, craters H:{craters_h1}/C:{craters_c1}'
        )

        # ── Phase 2: Client A2G Drop Under 120ms WAN / 3% Loss ─────────────
        cluster.telemetry_mark('client_a2g_ordnance_and_bomblets_wan')
        st2_pre = cluster.all_cmd('status')
        c_ac = _player(st2_pre['Client'], 2)['aircraft']
        c_wep = _pick_a2g_weapon(c_ac, ('CBU87', 'Mk20', 'Mk82', 'Mk82SE', 'Mk82AB', 'AGM65E', 'AGM64C', 'AGM65D'))
        tgt2 = _pick_live_enemy_vehicle(st2_pre['Host'], st2_pre['Client'], exclude_ids=used_entities, prefer_soft=True)
        if not c_wep or not tgt2:
            raise RuntimeError(f'Missing Client A2G weapon ({c_wep}) or live Red target ({tgt2}).')
        eid2 = int(tgt2['id'])
        used_entities.add(eid2)
        hp2_before = _entity_hp(tgt2)
        c_store_before = _store_count(c_ac, c_wep)
        craters_before_2 = int((cluster.cmd('Host', 'craters') or {}).get('active') or 0)

        cluster.set_network(delay_ms=60, jitter_ms=15, loss=0.03, duplicate=0.01)
        time.sleep(0.4)

        is_cluster_2 = c_wep in ('CBU87', 'Mk20')
        drop_alt_2 = 680.0 if is_cluster_2 else 540.0
        cluster.cmd('Client', 'aim_at_entity', entity=eid2, backDistance=0.0, altitudeOffset=drop_alt_2,
                    pitchDownDeg=10.0 if not is_cluster_2 else 5.0, leadSeconds=4.5, velocity=[0.0, -80.0, 0.0])
        try:
            cluster.cmd('Host', 'aim_at_entity', entity=eid2, backDistance=2500.0, altitudeOffset=3200.0,
                        pitchDownDeg=42.0)
        except Exception:
            pass
        # Wait for Host's remote replica of Client to converge across the 120ms WAN teleport
        # so Host's authoritative release spatial gate sees the real release pose.
        _wait_peer_converged(cluster, 2, max_dist=18.0, timeout=4.0)

        cluster.cmd('Client', 'release', weapon=c_wep, velocity=[0.0, -80.0, 0.0])
        time.sleep(0.35)
        try:
            cluster.cmd('Client', 'aim_at_entity', entity=eid2, backDistance=2500.0, altitudeOffset=3200.0,
                        pitchDownDeg=42.0)
        except Exception:
            pass
        drop2 = _poll_a2g_drop(cluster, c_wep, timeout=14.0, interval=0.14)
        cluster.set_network()
        time.sleep(0.8)

        st2_post = _wait_all(
            cluster,
            lambda st: (
                _store_count(_player(st['Host'], 2)['aircraft'], c_wep) == _store_count(_player(st['Client'], 2)['aircraft'], c_wep)
                and _entity_hp(_entity_by_id(st['Host'], eid2)) == _entity_hp(_entity_by_id(st['Client'], eid2))
            ),
            timeout=8.0, interval=0.3,
        )
        c_store_a2_h = _store_count(_player(st2_post['Host'], 2)['aircraft'], c_wep)
        c_store_a2_c = _store_count(_player(st2_post['Client'], 2)['aircraft'], c_wep)
        hp2_h = _entity_hp(_entity_by_id(st2_post['Host'], eid2))
        hp2_c = _entity_hp(_entity_by_id(st2_post['Client'], eid2))
        dead2_h = (_entity_by_id(st2_post['Host'], eid2) is None) or bool(_entity_by_id(st2_post['Host'], eid2)['damage'][0]['dead'])
        dead2_c = (_entity_by_id(st2_post['Client'], eid2) is None) or bool(_entity_by_id(st2_post['Client'], eid2)['damage'][0]['dead'])
        craters_h2 = int((cluster.cmd('Host', 'craters') or {}).get('active') or 0)
        craters_c2 = int((cluster.cmd('Client', 'craters') or {}).get('active') or 0)

        checks.add('client_a2g_ordnance_and_bomblets_wan.client_drop_accepted_and_synced',
                   1 if (drop2['seen_h'] and drop2['seen_c']) else 0, '==', 1, 'flag',
                   phase='client_a2g_ordnance_and_bomblets_wan',
                   hint=f'Client {c_wep} WAN drop failed to materialize on both peers (H={drop2["seen_h"]}, C={drop2["seen_c"]}).')
        checks.add('client_a2g_ordnance_and_bomblets_wan.client_store_parity',
                   1 if (c_store_a2_h == c_store_before - 1 and c_store_a2_c == c_store_a2_h) else 0, '==', 1, 'flag',
                   phase='client_a2g_ordnance_and_bomblets_wan',
                   hint=f'Client store count diverged ({c_store_before}->H:{c_store_a2_h}/C:{c_store_a2_c}).')
        checks.add('client_a2g_ordnance_and_bomblets_wan.wan_ground_damage_and_crater_parity',
                   1 if ((dead2_h == dead2_c and hp2_h == hp2_c) and abs(craters_h2 - craters_c2) <= 1
                         and (dead2_h or (hp2_h is not None and hp2_h < hp2_before) or craters_h2 > craters_before_2)) else 0,
                   '==', 1, 'flag', phase='client_a2g_ordnance_and_bomblets_wan',
                   hint=f'Client WAN A2G impact diverged (HP {hp2_before}->H:{hp2_h}/C:{hp2_c}, craters {craters_before_2}->H:{craters_h2}/C:{craters_c2}).')
        if is_cluster_2:
            checks.add('client_a2g_ordnance_and_bomblets_wan.wan_cluster_bomblets_synced',
                       1 if (drop2['max_bomblets_h'] >= 1 and drop2['max_bomblets_c'] >= 1) else 0, '==', 1, 'flag',
                       phase='client_a2g_ordnance_and_bomblets_wan',
                       hint=f'Client WAN {c_wep} bomblets did not replicate (H={drop2["max_bomblets_h"]}, C={drop2["max_bomblets_c"]}).')
        phase_summaries['client_a2g_ordnance_and_bomblets_wan'] = (
            f'Client 120ms WAN {c_wep} on {tgt2.get("archetype")}#{eid2}: seen H/C={drop2["seen_h"]}/{drop2["seen_c"]}, '
            f'bomblets H/C={drop2["max_bomblets_h"]}/{drop2["max_bomblets_c"]}, '
            f'HP {hp2_before}->H:{hp2_h}/C:{hp2_c}, craters H:{craters_h2}/C:{craters_c2}'
        )

        # ── Phase 3: Client 25mm AP Diving Strafing Run on Enemy Armor ─────
        cluster.telemetry_mark('client_25mm_ap_ground_strafing')
        st3_pre = cluster.all_cmd('status')
        tgt3 = _pick_live_enemy_vehicle(st3_pre['Host'], st3_pre['Client'], exclude_ids=used_entities, prefer_soft=True)
        if not tgt3:
            tgt3 = _pick_live_enemy_vehicle(st3_pre['Host'], st3_pre['Client'], exclude_ids=(), prefer_soft=True)
        if not tgt3:
            raise RuntimeError('No live Red ground vehicle remaining for Phase 3 25mm strafing run.')
        eid3 = int(tgt3['id'])
        hp3_before = _entity_hp(tgt3)
        c_ammo_b3 = int(_player(st3_pre['Client'], 2)['aircraft']['gunAmmo'])

        # Aim Client's 25mm AP gun bore squarely at the Red ground vehicle from ~390m slant range,
        # wait for Host replica convergence, refresh aim for moving target, fire, and pull out cleanly!
        cluster.cmd('Client', 'aim_at_entity', entity=eid3, backDistance=260.0, altitudeOffset=290.0,
                    aimGun=True, ballisticDrop=True)
        try:
            cluster.cmd('Host', 'aim_at_entity', entity=eid3, backDistance=2500.0, altitudeOffset=3200.0,
                        pitchDownDeg=42.0)
        except Exception:
            pass
        _wait_peer_converged(cluster, 2, max_dist=15.0, timeout=3.5)
        # Re-lock aim onto current target position right before squeezing the trigger.
        cluster.cmd('Client', 'aim_at_entity', entity=eid3, backDistance=260.0, altitudeOffset=290.0,
                    aimGun=True, ballisticDrop=True)
        time.sleep(0.10)

        cluster.cmd('Client', 'gun', seconds=0.55)
        time.sleep(0.75)
        try:
            cluster.cmd('Client', 'aim_at_entity', entity=eid3, backDistance=2500.0, altitudeOffset=3200.0,
                        pitchDownDeg=42.0)
        except Exception:
            pass
        time.sleep(0.6)

        st3_post = _wait_all(
            cluster,
            lambda st: (
                int(_player(st['Host'], 2)['aircraft']['gunAmmo']) == int(_player(st['Client'], 2)['aircraft']['gunAmmo'])
                and _entity_hp(_entity_by_id(st['Host'], eid3)) == _entity_hp(_entity_by_id(st['Client'], eid3))
            ),
            timeout=8.0, interval=0.3,
        )
        hp3_h = _entity_hp(_entity_by_id(st3_post['Host'], eid3))
        hp3_c = _entity_hp(_entity_by_id(st3_post['Client'], eid3))
        dead3_h = (_entity_by_id(st3_post['Host'], eid3) is None) or bool(_entity_by_id(st3_post['Host'], eid3)['damage'][0]['dead'])
        dead3_c = (_entity_by_id(st3_post['Client'], eid3) is None) or bool(_entity_by_id(st3_post['Client'], eid3)['damage'][0]['dead'])
        c_ammo_a3_h = int(_player(st3_post['Host'], 2)['aircraft']['gunAmmo'])
        c_ammo_a3_c = int(_player(st3_post['Client'], 2)['aircraft']['gunAmmo'])
        rt_end = cluster.all_cmd('campaign_runtime')
        rt_ok, rt_mismatch = _runtime_matches(rt_end['Host'], rt_end['Client'])

        checks.add('client_25mm_ap_ground_strafing.ground_vehicle_damaged_with_parity',
                   1 if (dead3_h == dead3_c and hp3_h == hp3_c and (dead3_h or (hp3_h is not None and hp3_h < hp3_before))) else 0,
                   '==', 1, 'flag', phase='client_25mm_ap_ground_strafing',
                   hint=f'Client 25mm AP strafing failed to damage/converge on {tgt3.get("archetype")}#{eid3} (HP {hp3_before}->H:{hp3_h}/C:{hp3_c}, dead H:{dead3_h}/C:{dead3_c}).')
        checks.add('client_25mm_ap_ground_strafing.strafing_ammo_parity',
                   1 if (c_ammo_a3_h < c_ammo_b3 and c_ammo_a3_h == c_ammo_a3_c) else 0, '==', 1, 'flag',
                   phase='client_25mm_ap_ground_strafing',
                   hint=f'Client 25mm ammo diverged after strafing ({c_ammo_b3}->H:{c_ammo_a3_h}/C:{c_ammo_a3_c}).')
        checks.add('client_25mm_ap_ground_strafing.campaign_runtime_ticket_parity',
                   1 if rt_ok else 0, '==', 1, 'flag', phase='client_25mm_ap_ground_strafing',
                   hint=f'Campaign runtime diverged on "{rt_mismatch}" after A2G combat.')
        phase_summaries['client_25mm_ap_ground_strafing'] = (
            f'Client 25mm AP on {tgt3.get("archetype")}#{eid3}: HP {hp3_before}->H:{hp3_h}/C:{hp3_c} (dead={dead3_h}), '
            f'ammo {c_ammo_b3}->{c_ammo_a3_h}/{c_ammo_a3_c}, tickets R={rt_end["Host"]["TicketsRed"]}/{rt_end["Client"]["TicketsRed"]}'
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

    gh = _health_stats(traces['Host']['samples'])
    gc = _health_stats(traces['Client']['samples'])
    checks.add('global.host_dt_p95', gh['dt_ms']['p95'] or 0, '<=', 60.0, 'ms', phase='global', peer='Host',
               hint='Host P95 frame time degraded during air_to_ground_ordnance.')
    checks.add('global.client_dt_p95', gc['dt_ms']['p95'] or 0, '<=', 60.0, 'ms', phase='global', peer='Client',
               hint='Client P95 frame time degraded during air_to_ground_ordnance.')
    checks.add('global.dropped_reliable',
               int(gh.get('dropped_reliable_delta') or 0) + int(gc.get('dropped_reliable_delta') or 0),
               '==', 0, 'packets', phase='global',
               hint='Reliable packets were dropped during air_to_ground_ordnance.')

    return dict(
        checks=checks,
        metrics=dict(
            phase_summaries=phase_summaries,
            global_health=dict(host=gh, client=gc),
            phases={},
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
