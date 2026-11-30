"""Scenario #7: missile_guidance_and_flares — IR/Radar missile locking, live tracking, proximity hits, flare spoofing & RWR sync.

Exercises five full missile & countermeasure combat phases across 2 real headless game instances:
  1. ir_signature_and_seeker_lock          : Remote Target.Signature (engine/throttle/radar) sync + bidirectional AIM-9L seeker lock
  2. aim9l_live_tracking_and_hit_h2c       : Host launches AIM-9L at turning moving Client -> live tracking, RWR alert, proximity hit parity
  3. aim9l_flare_decoy_and_rwr_clear       : Client beams & flares incoming AIM-9L -> Host seeker spoofed, Client RWR clears in-flight, 0 damage parity
  4. client_aim9l_wan_160ms_tracking_hit   : Under 160ms RTT / 4% loss, Client launches AIM-9L at moving Host -> Host tracks & hits cleanly
  5. aim7e_sarh_radar_guidance_and_break   : Client launches radar-guided AIM-7E -> tracks while locked -> breaks lock mid-flight -> 0 damage
"""
import math
import time
from agent_suite.framework import CheckRegistry
from agent_suite.scenarios.formation_sync import (
    _health_stats,
    _start_formation_leg,
    _wait_until_host_time,
)


def _player(status, peer_id):
    return next((p for p in (status.get('players') or []) if p['peer'] == peer_id), None)


def _store_count(ac, weapon_name):
    if not ac:
        return 0
    return sum(int(s.get('count') or 0) for s in (ac.get('stores') or []) if s.get('type') == weapon_name)


def _wait_both(cluster, predicate, timeout=15.0, interval=0.25):
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        last = cluster.all_cmd('status')
        if predicate(last):
            return last
        time.sleep(interval)
    return last


def _poll_missile_flight(cluster, weapon_name, timeout=10.0, interval=0.14, on_tick=None):
    """Poll missile_status on both Host and Client until the active missile finishes or times out."""
    ms0 = cluster.all_cmd('missile_status')
    spoof_base_h = int(ms0['Host'].get('spoofEvents') or 0)

    deadline = time.monotonic() + timeout
    seen_h = False
    seen_c = False
    ever_tracking_h = False
    ever_tracking_c = False
    ever_spoofed_h = False
    tracking_dropped_in_flight = False
    max_flare_sat_h = 0.0
    max_flares_h = 0
    max_flares_c = 0
    rwr_incoming_target_on = False
    rwr_cleared_while_airborne = False
    min_dist_h = 99999.0
    max_traj_diff = 0.0
    samples = 0
    airborne_seen_once = False

    while time.monotonic() < deadline:
        ms = cluster.all_cmd('missile_status')
        mh_list = [m for m in (ms['Host'].get('launched') or []) if m.get('name') == weapon_name and not m.get('hasExploded')]
        mc_list = [m for m in (ms['Client'].get('launched') or []) if m.get('name') == weapon_name and not m.get('hasExploded')]
        max_flares_h = max(max_flares_h, int(ms['Host'].get('activeFlares') or 0))
        max_flares_c = max(max_flares_c, int(ms['Client'].get('activeFlares') or 0))
        if int(ms['Host'].get('spoofEvents') or 0) > spoof_base_h:
            ever_spoofed_h = True

        mh = mh_list[-1] if mh_list else None
        mc = mc_list[-1] if mc_list else None

        if mh:
            seen_h = True
            airborne_seen_once = True
            if mh.get('isTracking'):
                ever_tracking_h = True
            elif ever_tracking_h:
                tracking_dropped_in_flight = True
            if mh.get('isSpoofed') or float(mh.get('flareSaturation') or 0.0) >= 1.0:
                ever_spoofed_h = True
            max_flare_sat_h = max(max_flare_sat_h, float(mh.get('flareSaturation') or 0.0))
            d = float(mh.get('distToTarget') or -1.0)
            if d >= 0:
                min_dist_h = min(min_dist_h, d)
        if mc:
            seen_c = True
            if mc.get('isTracking'):
                ever_tracking_c = True
        if mh and mc:
            p1, p2 = mh.get('worldPos'), mc.get('worldPos')
            if p1 and p2:
                diff = math.sqrt((p1[0] - p2[0]) ** 2 + (p1[1] - p2[1]) ** 2 + (p1[2] - p2[2]) ** 2)
                max_traj_diff = max(max_traj_diff, diff)

        target_has_rwr = bool(ms['Client'].get('hasIncomingMissiles')) or bool(ms['Host'].get('hasIncomingMissiles'))
        if target_has_rwr:
            rwr_incoming_target_on = True

        if on_tick is not None:
            on_tick(ms, mh, mc)

        # Detect RWR clearing while the spoofed missile is STILL flying in the air!
        if ever_spoofed_h and mh and not bool(ms['Client'].get('hasIncomingMissiles')):
            rwr_cleared_while_airborne = True

        samples += 1
        if airborne_seen_once and not mh and not mc:
            break
        time.sleep(interval)

    return dict(
        seen_h=seen_h,
        seen_c=seen_c,
        ever_tracking_h=ever_tracking_h,
        ever_tracking_c=ever_tracking_c,
        ever_spoofed_h=ever_spoofed_h,
        tracking_dropped_in_flight=tracking_dropped_in_flight,
        max_flare_sat_h=round(max_flare_sat_h, 3),
        max_flares_h=max_flares_h,
        max_flares_c=max_flares_c,
        rwr_incoming_target_on=rwr_incoming_target_on,
        rwr_cleared_while_airborne=rwr_cleared_while_airborne,
        min_dist_h=round(min_dist_h, 1) if min_dist_h < 99990 else -1.0,
        max_traj_diff=round(max_traj_diff, 1),
        samples=samples,
    )


def _respawn_if_needed(cluster, peer_role, peer_id, hp_threshold=350, min_weapon=None):
    """Ensure peer_id is alive at full 500 HP (and optionally has min_weapon loaded).

    Properly finishes any held burning husk (critical damage leaves alive=False while
    Damage.IsDestroyed is still False if hold freezes UniAircraft.FixedUpdate) and waits
    out the 5s respawn cooldown before confirming the new life on both Host and Client.
    """
    st = cluster.all_cmd('status')
    p = _player(st['Host'], peer_id)
    ac = (p or {}).get('aircraft')
    weapon_ok = (min_weapon is None) or (_store_count(ac, min_weapon) >= 1)
    if (p and p.get('alive') and ac and not ac.get('destroyed')
            and int(ac.get('hp') or 0) >= hp_threshold and weapon_ok):
        return st

    old_life = int((p or {}).get('life') or 0)
    # Release physics hold so destruction and respawn proceed cleanly.
    try:
        cluster.cmd(peer_role, 'test_motion', enabled=False)
    except Exception:
        pass
    try:
        cluster.cmd(peer_role, 'hold', enabled=False)
    except Exception:
        pass

    # If the aircraft object still exists and is not yet exploded (even if already critically
    # damaged with alive=False), finish destroying the hull so Host confirms loss cleanly.
    if ac and not ac.get('destroyed'):
        try:
            cluster.cmd('Host', 'hit', peer=peer_id, source=1 if peer_id == 2 else 2, amount=10000)
        except Exception:
            pass

    _wait_both(
        cluster,
        lambda s: (
            not _player(s['Host'], peer_id).get('alive')
            and not _player(s['Client'], peer_id).get('alive')
            and (
                _player(s['Host'], peer_id).get('aircraft') is None
                or _player(s['Host'], peer_id)['aircraft'].get('destroyed')
            )
        ),
        timeout=12.0,
        interval=0.25,
    )

    # Wait out the 5s respawn cooldown and retry respawn cleanly until Host approves new life.
    deadline = time.monotonic() + 18.0
    last_req = 0.0
    last_st = st
    while time.monotonic() < deadline:
        last_st = cluster.all_cmd('status')
        if all(
            _player(v, peer_id) is not None
            and _player(v, peer_id).get('alive')
            and int(_player(v, peer_id).get('life') or 0) > old_life
            and _player(v, peer_id).get('aircraft') is not None
            and not _player(v, peer_id)['aircraft'].get('destroyed')
            and int(_player(v, peer_id)['aircraft'].get('hp') or 0) == 500
            for v in last_st.values()
        ):
            cluster.cmd(peer_role, 'hold', enabled=True)
            return last_st
        now = time.monotonic()
        if now - last_req >= 1.2:
            try:
                cluster.cmd(peer_role, 'respawn')
            except Exception:
                pass
            last_req = now
        time.sleep(0.3)
    return last_st


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    flight = cluster.start_dogfight_flight(
        aircraft='AV8B', loadout='Air Superiority', spawn=0, airfield='ToramaruAirfield',
    )

    cluster.telemetry_start(interval_ms=50, phase='missile_setup', capacity=12000)
    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        cluster.cmd('Host', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=0.0, backDist=38.0, upDist=11.0, lookAhead=32.0, fov=58.0)
        cluster.cmd('Client', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=0.0, backDist=38.0, upDist=11.0, lookAhead=32.0, fov=58.0)

    host_ac0 = _player(flight['Host'], 1)['aircraft']
    sx, sy, sz = [float(v) for v in host_ac0['absolutePosition']]
    alt_y = sy + 520.0
    phase_summaries = {}

    try:
        # Lift both aircraft high above the island so missiles never clip terrain.
        t_stage = _start_formation_leg(
            cluster,
            host_start=(sx, alt_y, sz),
            client_start=(sx, alt_y, sz + 1150.0),
            host_vel=(0.0, 0.0, 1.0),
            client_vel=(0.0, 0.0, 1.0),
            yaw_rate=0.0,
            lead_sec=2.4,
        )
        _wait_until_host_time(cluster, t_stage + 0.4)
        for role in cluster.roles:
            cluster.cmd(role, 'hold', enabled=True)
        time.sleep(0.4)

        # ── Phase 1: Remote IR Signature Sync & Bidirectional AIM-9L Lock ──
        cluster.telemetry_mark('ir_signature_and_seeker_lock')
        cluster.cmd('Host', 'aim_at', target=2, distance=1150.0)
        cluster.cmd('Host', 'radar', active=True, target=2)
        cluster.cmd('Client', 'radar', active=True)
        time.sleep(0.5)

        h_sel = cluster.cmd('Host', 'select_weapon', weapon='AIM9L')
        ms_sig = cluster.all_cmd('missile_status')
        h_sees_c_sig = next((s for s in (ms_sig['Host'].get('signatures') or []) if s['peer'] == 2), {})
        c_sees_h_sig = next((s for s in (ms_sig['Client'].get('signatures') or []) if s['peer'] == 1), {})

        # Also verify Client -> Host AIM-9L seeker lock in reverse!
        cluster.cmd('Client', 'aim_at', target=1, distance=1150.0)
        cluster.cmd('Client', 'radar', active=True, target=1)
        time.sleep(0.4)
        c_sel = cluster.cmd('Client', 'select_weapon', weapon='AIM9L')

        checks.add('ir_signature_and_seeker_lock.remote_engine_signature_live',
                   1 if (h_sees_c_sig.get('engineRunning') and float(h_sees_c_sig.get('irRear') or 0) > 0
                         and c_sees_h_sig.get('engineRunning') and float(c_sees_h_sig.get('irRear') or 0) > 0) else 0,
                   '==', 1, 'flag', phase='ir_signature_and_seeker_lock',
                   hint='Remote aircraft Target.Signature did not maintain live IR engine heat signature.')
        checks.add('ir_signature_and_seeker_lock.remote_radar_emission_synced',
                   1 if (h_sees_c_sig.get('radarEmitting') and c_sees_h_sig.get('radarEmitting')) else 0,
                   '==', 1, 'flag', phase='ir_signature_and_seeker_lock',
                   hint='Remote aircraft Target.Signature.IsRadarEmitting was not synced when radar was active.')
        checks.add('ir_signature_and_seeker_lock.bidirectional_aim9l_lock_trackable',
                   1 if (h_sel.get('targetPeer') == 2 and h_sel.get('isTrackable') and float(h_sel.get('maxLockDist') or 0) >= 3000.0
                         and c_sel.get('targetPeer') == 1 and c_sel.get('isTrackable') and float(c_sel.get('maxLockDist') or 0) >= 3000.0) else 0,
                   '==', 1, 'flag', phase='ir_signature_and_seeker_lock',
                   hint=f'AIM-9L seeker failed bidirectional lock at 1,150 m (H={h_sel}, C={c_sel}).')
        phase_summaries['ir_signature_and_seeker_lock'] = (
            f'H->C AIM9L trackable={h_sel.get("isTrackable")} ({h_sel.get("maxLockDist")}m) | '
            f'C->H trackable={c_sel.get("isTrackable")} ({c_sel.get("maxLockDist")}m) | '
            f'irRear H/C={h_sees_c_sig.get("irRear")}/{c_sees_h_sig.get("irRear")}'
        )

        # ── Phase 2: Host AIM-9L Live Tracking & Proximity Hit on Turning Client ─
        cluster.telemetry_mark('aim9l_live_tracking_and_hit_h2c')
        t_p2 = _start_formation_leg(
            cluster,
            host_start=(sx, alt_y, sz),
            client_start=(sx, alt_y, sz + 1150.0),
            host_vel=(0.0, 0.0, 110.0),
            client_vel=(0.0, 0.0, 110.0),
            yaw_rate=0.0,
            lead_sec=2.0,
        )
        _wait_until_host_time(cluster, t_p2 + 0.5)
        pre_p2 = cluster.all_cmd('status')
        c_hp_before_p2 = int(_player(pre_p2['Host'], 2)['aircraft']['hp'])
        h_aim9_before_p2 = _store_count(_player(pre_p2['Host'], 1)['aircraft'], 'AIM9L')

        # Client begins a gentle turn while Host locks and fires AIM-9L!
        cluster.cmd('Client', 'test_motion', enabled=True, velocity=[0.0, 0.0, 110.0],
                    yawDegreesPerSecond=3.5, alignForward=True, useHostClock=True)
        cluster.cmd('Host', 'radar', active=True, target=2)
        time.sleep(0.3)
        rel_p2 = cluster.cmd('Host', 'release', weapon='AIM9L')

        p2_flight = _poll_missile_flight(cluster, 'AIM9L', timeout=10.0, interval=0.14)
        post_p2 = _wait_both(
            cluster,
            lambda st: (
                int((_player(st['Host'], 2).get('aircraft') or {}).get('hp') or -1)
                == int((_player(st['Client'], 2).get('aircraft') or {}).get('hp') or -2)
                and _store_count(_player(st['Host'], 1)['aircraft'], 'AIM9L')
                == _store_count(_player(st['Client'], 1)['aircraft'], 'AIM9L')
            ),
            timeout=6.0, interval=0.25,
        )
        c_hp_h_p2 = int((_player(post_p2['Host'], 2).get('aircraft') or {}).get('hp') or 0)
        c_hp_c_p2 = int((_player(post_p2['Client'], 2).get('aircraft') or {}).get('hp') or 0)
        h_aim9_after_h = _store_count(_player(post_p2['Host'], 1)['aircraft'], 'AIM9L')
        h_aim9_after_c = _store_count(_player(post_p2['Client'], 1)['aircraft'], 'AIM9L')

        checks.add('aim9l_live_tracking_and_hit_h2c.missile_replicated_both_peers',
                   1 if (p2_flight['seen_h'] and p2_flight['seen_c']) else 0, '==', 1, 'flag',
                   phase='aim9l_live_tracking_and_hit_h2c',
                   hint='Host AIM-9L was not materialized on both Host and Client.')
        checks.add('aim9l_live_tracking_and_hit_h2c.seeker_tracked_turning_target',
                   1 if (p2_flight['ever_tracking_h'] and p2_flight['ever_tracking_c']) else 0, '==', 1, 'flag',
                   phase='aim9l_live_tracking_and_hit_h2c',
                   hint='AIM-9L seeker did not actively track the turning Client target on both peers.')
        checks.add('aim9l_live_tracking_and_hit_h2c.proximity_hit_and_damage_parity',
                   1 if (c_hp_h_p2 < c_hp_before_p2 and c_hp_h_p2 == c_hp_c_p2) else 0, '==', 1, 'flag',
                   phase='aim9l_live_tracking_and_hit_h2c',
                   hint=f'Unflared AIM-9L failed to hit/converge damage (before={c_hp_before_p2}, H={c_hp_h_p2}, C={c_hp_c_p2}, minDist={p2_flight["min_dist_h"]}m).')
        checks.add('aim9l_live_tracking_and_hit_h2c.store_count_parity',
                   1 if (h_aim9_after_h == h_aim9_before_p2 - 1 and h_aim9_after_c == h_aim9_after_h) else 0, '==', 1, 'flag',
                   phase='aim9l_live_tracking_and_hit_h2c',
                   hint='AIM-9L store count diverged between Host and Client after launch.')
        phase_summaries['aim9l_live_tracking_and_hit_h2c'] = (
            f'launched={rel_p2.get("launched")}, track H/C={p2_flight["ever_tracking_h"]}/{p2_flight["ever_tracking_c"]}, '
            f'minDist={p2_flight["min_dist_h"]}m, HP {c_hp_before_p2}->H:{c_hp_h_p2}/C:{c_hp_c_p2}, AIM9L {h_aim9_before_p2}->{h_aim9_after_h}/{h_aim9_after_c}'
        )

        # ── Phase 3: Flare Decoy Spoofing & Client RWR Clear In-Flight ──────
        cluster.telemetry_mark('aim9l_flare_decoy_and_rwr_clear')
        for role in cluster.roles:
            cluster.cmd(role, 'test_motion', enabled=False)
        _respawn_if_needed(cluster, 'Client', 2, hp_threshold=350)
        _respawn_if_needed(cluster, 'Host', 1, hp_threshold=350, min_weapon='AIM9L')

        # Place Client 1,750 m ahead flying BEAM aspect (90 deg cross-track, lower IR signature
        # just like real air-combat missile defense) so a realistic flare salvo saturates the seeker!
        t_p3 = _start_formation_leg(
            cluster,
            host_start=(sx, alt_y, sz),
            client_start=(sx - 180.0, alt_y, sz + 1750.0),
            host_vel=(0.0, 0.0, 120.0),
            client_vel=(130.0, 0.0, 20.0),
            yaw_rate=0.0,
            lead_sec=2.0,
        )
        _wait_until_host_time(cluster, t_p3 + 0.5)
        pre_p3 = cluster.all_cmd('status')
        c_hp_before_p3 = int(_player(pre_p3['Host'], 2)['aircraft']['hp'])
        c_flares_before_p3 = int(_player(pre_p3['Client'], 2)['aircraft']['flares'])

        # Host locks and fires AIM-9L at beaming Client from ~1,750 m!
        cluster.cmd('Host', 'radar', active=True, target=2)
        time.sleep(0.3)
        cluster.cmd('Host', 'release', weapon='AIM9L')

        flares_popped = [0]
        turn_started = [False]
        last_flare_t = [0.0]

        def _defend_with_flares(ms, mh, mc):
            now = time.monotonic()
            # Once the missile seeker is active (age >= 0.55s, past both vanilla 0.25s and modded 0.45s delay),
            # pull a defensive break turn and dispense flares at FireDelay cadence (~0.16s).
            if mh and float(mh.get('age') or 0) >= 0.55:
                if not turn_started[0]:
                    turn_started[0] = True
                    cluster.cmd('Client', 'test_motion', enabled=True, velocity=[130.0, 0.0, 20.0],
                                yawDegreesPerSecond=14.0, alignForward=True, useHostClock=True)
                if flares_popped[0] < 14 and (now - last_flare_t[0]) >= 0.16:
                    cluster.cmd('Client', 'countermeasure', kind='flare')
                    flares_popped[0] += 1
                    last_flare_t[0] = now

        p3_flight = _poll_missile_flight(cluster, 'AIM9L', timeout=10.0, interval=0.13, on_tick=_defend_with_flares)
        time.sleep(0.5)
        post_p3 = cluster.all_cmd('status')
        c_hp_h_p3 = int((_player(post_p3['Host'], 2).get('aircraft') or {}).get('hp') or 0)
        c_hp_c_p3 = int((_player(post_p3['Client'], 2).get('aircraft') or {}).get('hp') or 0)
        c_flares_h_p3 = int((_player(post_p3['Host'], 2).get('aircraft') or {}).get('flares') or 0)
        c_flares_c_p3 = int((_player(post_p3['Client'], 2).get('aircraft') or {}).get('flares') or 0)

        checks.add('aim9l_flare_decoy_and_rwr_clear.flares_materialized_both_peers',
                   1 if (p3_flight['max_flares_h'] >= 1 and p3_flight['max_flares_c'] >= 1
                         and c_flares_h_p3 == c_flares_c_p3 and c_flares_c_p3 <= c_flares_before_p3 - 4) else 0,
                   '==', 1, 'flag', phase='aim9l_flare_decoy_and_rwr_clear',
                   hint=f'Client defensive flares did not materialize/sync cleanly (maxFlares H={p3_flight["max_flares_h"]}/C={p3_flight["max_flares_c"]}, ammo H={c_flares_h_p3}/C={c_flares_c_p3}).')
        checks.add('aim9l_flare_decoy_and_rwr_clear.seeker_spoofed_by_flares',
                   1 if (p3_flight['ever_spoofed_h'] and p3_flight['max_flare_sat_h'] >= 1.0) else 0, '==', 1, 'flag',
                   phase='aim9l_flare_decoy_and_rwr_clear', peer='Host',
                   hint=f'Host AIM-9L seeker was not spoofed by Client flare salvo (spoofed={p3_flight["ever_spoofed_h"]}, maxSat={p3_flight["max_flare_sat_h"]}).')
        checks.add('aim9l_flare_decoy_and_rwr_clear.client_rwr_cleared_in_flight',
                   1 if p3_flight['rwr_cleared_while_airborne'] else 0, '==', 1, 'flag',
                   phase='aim9l_flare_decoy_and_rwr_clear', peer='Client',
                   hint='Client RWR incoming-missile alert stayed stuck ON after flares spoofed the AIM-9L!')
        checks.add('aim9l_flare_decoy_and_rwr_clear.target_survived_zero_damage',
                   1 if (c_hp_h_p3 == c_hp_before_p3 and c_hp_c_p3 == c_hp_before_p3) else 0, '==', 1, 'flag',
                   phase='aim9l_flare_decoy_and_rwr_clear',
                   hint=f'Flared AIM-9L still damaged target or split-brained (before={c_hp_before_p3}, H={c_hp_h_p3}, C={c_hp_c_p3}).')
        phase_summaries['aim9l_flare_decoy_and_rwr_clear'] = (
            f'flares popped={flares_popped[0]} (H={c_flares_h_p3}/C={c_flares_c_p3}), spoofed={p3_flight["ever_spoofed_h"]} '
            f'(sat={p3_flight["max_flare_sat_h"]}), rwrClearedInFlight={p3_flight["rwr_cleared_while_airborne"]}, '
            f'HP {c_hp_before_p3}->H:{c_hp_h_p3}/C:{c_hp_c_p3}'
        )

        # ── Phase 4: Client -> Host AIM-9L Under 160ms WAN + 4% Loss ───────
        cluster.telemetry_mark('client_aim9l_wan_160ms_tracking_hit')
        for role in cluster.roles:
            cluster.cmd(role, 'test_motion', enabled=False)
        _respawn_if_needed(cluster, 'Client', 2, hp_threshold=350, min_weapon='AIM9L')
        _respawn_if_needed(cluster, 'Host', 1, hp_threshold=350)

        cluster.set_network(delay_ms=80, jitter_ms=20, loss=0.04, duplicate=0.02)
        time.sleep(0.6)

        t_p4 = _start_formation_leg(
            cluster,
            host_start=(sx, alt_y, sz + 1200.0),
            client_start=(sx, alt_y, sz),
            host_vel=(0.0, 0.0, 100.0),
            client_vel=(0.0, 0.0, 100.0),
            yaw_rate=0.0,
            lead_sec=2.4,
        )
        _wait_until_host_time(cluster, t_p4 + 0.6)
        pre_p4 = cluster.all_cmd('status')
        h_hp_before_p4 = int(_player(pre_p4['Host'], 1)['aircraft']['hp'])
        c_aim9_before_p4 = _store_count(_player(pre_p4['Client'], 2)['aircraft'], 'AIM9L')

        cluster.cmd('Client', 'radar', active=True, target=1)
        time.sleep(0.5)
        cluster.cmd('Client', 'release', weapon='AIM9L')

        p4_flight = _poll_missile_flight(cluster, 'AIM9L', timeout=11.0, interval=0.15)
        post_p4 = _wait_both(
            cluster,
            lambda st: (
                int((_player(st['Host'], 1).get('aircraft') or {}).get('hp') or -1)
                == int((_player(st['Client'], 1).get('aircraft') or {}).get('hp') or -2)
                and _store_count(_player(st['Host'], 2)['aircraft'], 'AIM9L')
                == _store_count(_player(st['Client'], 2)['aircraft'], 'AIM9L')
            ),
            timeout=6.0, interval=0.3,
        )
        h_hp_h_p4 = int((_player(post_p4['Host'], 1).get('aircraft') or {}).get('hp') or 0)
        h_hp_c_p4 = int((_player(post_p4['Client'], 1).get('aircraft') or {}).get('hp') or 0)
        c_aim9_after_h = _store_count(_player(post_p4['Host'], 2)['aircraft'], 'AIM9L')
        c_aim9_after_c = _store_count(_player(post_p4['Client'], 2)['aircraft'], 'AIM9L')

        checks.add('client_aim9l_wan_160ms_tracking_hit.wan_missile_tracked_both_peers',
                   1 if (p4_flight['seen_h'] and p4_flight['seen_c'] and p4_flight['ever_tracking_h']) else 0,
                   '==', 1, 'flag', phase='client_aim9l_wan_160ms_tracking_hit',
                   hint='Client AIM-9L under 160ms WAN/4% loss was not accepted and tracked by Host.')
        checks.add('client_aim9l_wan_160ms_tracking_hit.wan_hit_damage_and_store_parity',
                   1 if (h_hp_h_p4 < h_hp_before_p4 and h_hp_h_p4 == h_hp_c_p4
                         and c_aim9_after_h == c_aim9_before_p4 - 1 and c_aim9_after_c == c_aim9_after_h) else 0,
                   '==', 1, 'flag', phase='client_aim9l_wan_160ms_tracking_hit',
                   hint=f'Client AIM-9L under WAN failed to hit/converge (HP {h_hp_before_p4}->H:{h_hp_h_p4}/C:{h_hp_c_p4}, AIM9L {c_aim9_before_p4}->{c_aim9_after_h}/{c_aim9_after_c}).')
        phase_summaries['client_aim9l_wan_160ms_tracking_hit'] = (
            f'160ms/4% loss: track={p4_flight["ever_tracking_h"]}, minDist={p4_flight["min_dist_h"]}m, '
            f'Host HP {h_hp_before_p4}->H:{h_hp_h_p4}/C:{h_hp_c_p4}, Client AIM9L {c_aim9_before_p4}->{c_aim9_after_h}/{c_aim9_after_c}'
        )

        # ── Phase 5: AIM-7F / AIM-7E SARH Radar Guidance & Mid-Flight Lock Break ─
        cluster.telemetry_mark('aim7e_sarh_radar_guidance_and_break')
        cluster.set_network()
        for role in cluster.roles:
            try:
                cluster.cmd(role, 'test_motion', enabled=False)
            except Exception:
                pass
        _respawn_if_needed(cluster, 'Host', 1, hp_threshold=350)
        st_sarh_chk = cluster.all_cmd('status')
        c_ac_sarh = (_player(st_sarh_chk['Client'], 2) or {}).get('aircraft')
        sarh_weapon = next(
            (w for w in ('AIM7F', 'AIM7E', 'AIM7E6') if _store_count(c_ac_sarh, w) >= 1),
            'AIM7E',
        )
        _respawn_if_needed(cluster, 'Client', 2, hp_threshold=350, min_weapon=sarh_weapon)
        st_p5_ready = cluster.all_cmd('status')
        h_p5_ready = bool((_player(st_p5_ready['Host'], 1) or {}).get('alive') and (_player(st_p5_ready['Host'], 1) or {}).get('aircraft'))
        c_p5_ready = bool((_player(st_p5_ready['Client'], 2) or {}).get('alive') and (_player(st_p5_ready['Client'], 2) or {}).get('aircraft'))

        if not (h_p5_ready and c_p5_ready):
            time.sleep(3.0)
            checks.add('aim7e_sarh_radar_guidance_and_break.sarh_tracked_while_locked', 0, '==', 1, 'flag',
                       phase='aim7e_sarh_radar_guidance_and_break',
                       hint=f'Respawn soft-locked before SARH phase (hostReady={h_p5_ready}, clientReady={c_p5_ready}).')
            checks.add('aim7e_sarh_radar_guidance_and_break.sarh_dropped_on_radar_unlock', 0, '==', 1, 'flag',
                       phase='aim7e_sarh_radar_guidance_and_break',
                       hint=f'Respawn soft-locked before SARH phase (hostReady={h_p5_ready}, clientReady={c_p5_ready}).')
            checks.add('aim7e_sarh_radar_guidance_and_break.target_survived_lock_break', 0, '==', 1, 'flag',
                       phase='aim7e_sarh_radar_guidance_and_break',
                       hint=f'Respawn soft-locked before SARH phase (hostReady={h_p5_ready}, clientReady={c_p5_ready}).')
            phase_summaries['aim7e_sarh_radar_guidance_and_break'] = (
                f'BLOCKED by respawn soft-lock (hostReady={h_p5_ready}, clientReady={c_p5_ready})'
            )
        else:
            # 3,800 m range at 180 m/s: plenty of flight time past SeekerDelay to confirm
            # live SARH tracking, then break lock and watch Host drop guidance cleanly!
            t_p5 = _start_formation_leg(
                cluster,
                host_start=(sx, alt_y, sz + 3800.0),
                client_start=(sx, alt_y, sz),
                host_vel=(0.0, 0.0, 180.0),
                client_vel=(0.0, 0.0, 180.0),
                yaw_rate=0.0,
                lead_sec=2.0,
            )
            _wait_until_host_time(cluster, t_p5 + 0.5)
            pre_p5 = cluster.all_cmd('status')
            h_hp_before_p5 = int(_player(pre_p5['Host'], 1)['aircraft']['hp'])

            cluster.cmd('Client', 'radar', active=True, target=1)
            time.sleep(0.4)
            cluster.cmd('Client', 'release', weapon=sarh_weapon)

            lock_broken = [False]
            tracked_before_break = [False]
            dropped_after_break = [False]

            def _sarh_tick(ms, mh, mc):
                if not mh:
                    return
                age = float(mh.get('age') or 0.0)
                if not lock_broken[0]:
                    if mh.get('isTracking') and int(mh.get('targetPeer') or 0) == 1:
                        tracked_before_break[0] = True
                    # Break radar lock once tracking has been confirmed AND age >= 1.6s.
                    if (tracked_before_break[0] and age >= 1.6) or age >= 3.0:
                        lock_broken[0] = True
                        cluster.cmd('Client', 'radar', active=True)
                        cluster.cmd('Host', 'test_motion', enabled=True, velocity=[0.0, 0.0, 180.0],
                                    yawDegreesPerSecond=20.0, alignForward=True, useHostClock=True)
                else:
                    if int(mh.get('targetPeer') or 0) == 0:
                        dropped_after_break[0] = True

            p5_flight = _poll_missile_flight(cluster, sarh_weapon, timeout=12.0, interval=0.14, on_tick=_sarh_tick)
            post_p5 = cluster.all_cmd('status')
            h_hp_h_p5 = int((_player(post_p5['Host'], 1).get('aircraft') or {}).get('hp') or 0)
            h_hp_c_p5 = int((_player(post_p5['Client'], 1).get('aircraft') or {}).get('hp') or 0)

            checks.add('aim7e_sarh_radar_guidance_and_break.sarh_tracked_while_locked',
                       1 if (p5_flight['seen_h'] and p5_flight['seen_c'] and tracked_before_break[0]) else 0,
                       '==', 1, 'flag', phase='aim7e_sarh_radar_guidance_and_break',
                       hint=f'Client {sarh_weapon} SARH missile did not track Host while Client held radar lock.')
            checks.add('aim7e_sarh_radar_guidance_and_break.sarh_dropped_on_radar_unlock',
                       1 if dropped_after_break[0] else 0, '==', 1, 'flag',
                       phase='aim7e_sarh_radar_guidance_and_break',
                       hint=f'Host UpdateSupportedGuidance did not drop {sarh_weapon} target when Client unlocked radar.')
            checks.add('aim7e_sarh_radar_guidance_and_break.target_survived_lock_break',
                       1 if (h_hp_h_p5 == h_hp_before_p5 and h_hp_c_p5 == h_hp_before_p5) else 0, '==', 1, 'flag',
                       phase='aim7e_sarh_radar_guidance_and_break',
                       hint=f'{sarh_weapon} still hit after radar lock break (before={h_hp_before_p5}, H={h_hp_h_p5}, C={h_hp_c_p5}).')
            phase_summaries['aim7e_sarh_radar_guidance_and_break'] = (
                f'{sarh_weapon} trackedBeforeBreak={tracked_before_break[0]}, droppedAfterBreak={dropped_after_break[0]}, '
                f'Host HP {h_hp_before_p5}->H:{h_hp_h_p5}/C:{h_hp_c_p5}'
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
    gh = _health_stats(host_all)
    gc = _health_stats(client_all)
    checks.add('global.host_dt_p95', gh['dt_ms']['p95'] or 0, '<=', 55.0, 'ms', phase='global', peer='Host',
               hint='Host P95 frame time degraded critically during missile_guidance_and_flares.')
    checks.add('global.client_dt_p95', gc['dt_ms']['p95'] or 0, '<=', 55.0, 'ms', phase='global', peer='Client',
               hint='Client P95 frame time degraded critically during missile_guidance_and_flares.')
    checks.add('global.dropped_reliable',
               int(gh.get('dropped_reliable_delta') or 0) + int(gc.get('dropped_reliable_delta') or 0),
               '==', 0, 'packets', phase='global',
               hint='Reliable packets were dropped during missile/flare combat test.')

    return dict(
        checks=checks,
        metrics=dict(
            phase_summaries=phase_summaries,
            global_health=dict(host=gh, client=gc),
            phases={},
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
