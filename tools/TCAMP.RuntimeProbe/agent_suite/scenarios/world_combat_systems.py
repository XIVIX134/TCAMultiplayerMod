"""Scenario #6: world_combat_systems — Radar/RWR lock sync, map building destruction & craters, online fairness, and 280ms intercontinental WAN ARQ stress.

Exercises four AAA multiplayer world-systems & WAN phases across 2 real headless game instances:
  1. radar_lock_rwr_and_stale_life       : Native radar lock -> victim RWR threat parity -> unlock clear -> forged stale-life radar rejection
  2. map_building_destruction_and_craters: Host destroys canonical map building + spawns 12 craters -> exact Client building & crater convergence
  3. online_fairness_preferences_guard   : Client toggles SP Unlimited ammo/damage locally -> canonical Host ammo/damage rules remain enforced
  4. intercontinental_wan_280ms_arq_sync : 280ms RTT + 25ms jitter + 4% loss + 5% dup formation flight + combat sync proving RFC 6298 RTO stability
"""
import math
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


def _wait_both(cluster, predicate, timeout=15.0, interval=0.3):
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

    cluster.telemetry_start(interval_ms=50, phase='world_systems_setup', capacity=9000)
    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        cluster.cmd('Host', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=FORMATION_GAP_M * 0.5, backDist=70.0, upDist=22.0, lookAhead=6.0, fov=52.0)
        cluster.cmd('Client', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=-FORMATION_GAP_M * 0.5, backDist=70.0, upDist=22.0, lookAhead=6.0, fov=52.0)
    host_ac0 = _player(flight['Host'], 1)['aircraft']
    sx, sy, sz = [float(v) for v in host_ac0['absolutePosition']]
    cruise_y = sy + 280.0
    phase_summaries = {}
    wan_window = None

    try:
        # Lift both aircraft cleanly above airfield terrain.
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

        # ── Phase 1: Radar Lock, RWR Threat Sync & Stale-Life Rejection ────
        cluster.telemetry_mark('radar_lock_rwr_and_stale_life')
        # Aim Host squarely at Client from 900m behind so Client is well inside radar gimbal cone.
        cluster.cmd('Host', 'aim_at', target=2, distance=900.0)
        time.sleep(0.5)
        cluster.cmd('Host', 'radar', active=True, target=2)

        locked = _wait_both(
            cluster,
            lambda st: (
                int((_player(st['Host'], 1)['aircraft'] or {}).get('radarTargetPeer') or 0) == 2
                and int((_player(st['Client'], 2)['aircraft'] or {}).get('lockedThreats') or 0) >= 1
            ),
            timeout=10.0, interval=0.3,
        )
        host_radar_target = int((_player(locked['Host'], 1)['aircraft'] or {}).get('radarTargetPeer') or 0)
        client_rwr_locked = int((_player(locked['Client'], 2)['aircraft'] or {}).get('lockedThreats') or 0)
        client_life = int(_player(locked['Host'], 2)['life'])

        checks.add('radar_lock_rwr_and_stale_life.host_locked_client', host_radar_target, '==', 2, 'peer',
                   phase='radar_lock_rwr_and_stale_life', peer='Host',
                   hint='Host native radar failed to acquire Client target.')
        checks.add('radar_lock_rwr_and_stale_life.client_rwr_warning_synced', client_rwr_locked, '>=', 1, 'threats',
                   phase='radar_lock_rwr_and_stale_life', peer='Client',
                   hint='Host radar lock did not trigger Client RWR locked threat warning.')

        # Unlock radar and confirm Client RWR clears cleanly!
        cluster.cmd('Host', 'radar', active=True)
        unlocked = _wait_both(
            cluster,
            lambda st: (
                int((_player(st['Host'], 1)['aircraft'] or {}).get('radarTargetPeer') or 0) == 0
                and int((_player(st['Client'], 2)['aircraft'] or {}).get('lockedThreats') or 0) == 0
            ),
            timeout=10.0, interval=0.3,
        )
        rwr_after_unlock = int((_player(unlocked['Client'], 2)['aircraft'] or {}).get('lockedThreats') or 0)
        checks.add('radar_lock_rwr_and_stale_life.rwr_cleared_on_unlock', rwr_after_unlock, '==', 0, 'threats',
                   phase='radar_lock_rwr_and_stale_life', peer='Client',
                   hint='Client RWR threat warning stayed stuck after Host unlocked radar.')

        # Inject a forged stale-life radar lock packet (wrong targetLife) -> MUST be rejected!
        cluster.cmd('Host', 'send_radar', target=2, locked=True, targetLife=client_life + 99)
        time.sleep(0.8)
        after_stale_radar = cluster.cmd('Client', 'status')
        rwr_after_stale = int((_player(after_stale_radar, 2)['aircraft'] or {}).get('lockedThreats') or 0)
        checks.add('radar_lock_rwr_and_stale_life.stale_life_lock_rejected', rwr_after_stale, '==', 0, 'threats',
                   phase='radar_lock_rwr_and_stale_life', peer='Client',
                   hint='Client accepted a radar lock carrying a mismatched target LifeId!')
        phase_summaries['radar_lock_rwr_and_stale_life'] = (
            f'host_target={host_radar_target}, client_rwr_lock={client_rwr_locked}, '
            f'after_unlock={rwr_after_unlock}, after_stale_life={rwr_after_stale}'
        )

        # ── Phase 2: Map Building Destruction & Crater Replication ─────────
        cluster.telemetry_mark('map_building_destruction_and_craters')
        h_map = cluster.cmd('Host', 'map_objects')
        c_map = cluster.cmd('Client', 'map_objects')
        c_keys = {m['key']: m for m in (c_map or []) if not m.get('destroyed') and (m.get('hp') or 0) > 0}
        common_building = next(
            (m for m in (h_map or []) if m['key'] in c_keys and not m.get('destroyed') and (m.get('hp') or 0) > 0),
            None,
        )
        checks.add('map_building_destruction_and_craters.shared_map_registry_present',
                   1 if (common_building is not None and len(h_map) >= 100) else 0, '==', 1, 'flag',
                   phase='map_building_destruction_and_craters',
                   hint='Shared canonical map building registry missing or mismatched between Host and Client.')

        bldg_destroyed_c = False
        bldg_name = None
        if common_building is not None:
            bldg_key = common_building['key']
            bldg_name = common_building.get('name') or bldg_key[:12]
            cluster.cmd('Host', 'map_damage', key=bldg_key, amount=100000)
            deadline = time.monotonic() + 10.0
            while time.monotonic() < deadline:
                cm_now = cluster.cmd('Client', 'map_objects')
                hit_b = next((m for m in (cm_now or []) if m['key'] == bldg_key), None)
                if hit_b and hit_b.get('destroyed'):
                    bldg_destroyed_c = True
                    break
                time.sleep(0.35)
        checks.add('map_building_destruction_and_craters.building_destruction_replicated',
                   1 if bldg_destroyed_c else 0, '==', 1, 'flag',
                   phase='map_building_destruction_and_craters', peer='Client',
                   hint=f'Host destruction of map building {bldg_name} did not replicate to Client.')

        # Host spawns 12 canonical ground craters -> Client must converge exact count and positions!
        cluster.cmd('Host', 'spawn_craters', count=12)
        craters_h = cluster.cmd('Host', 'craters')
        craters_c = None
        deadline = time.monotonic() + 10.0
        while time.monotonic() < deadline:
            craters_c = cluster.cmd('Client', 'craters')
            if int((craters_c or {}).get('active') or 0) >= 12:
                break
            time.sleep(0.35)

        active_h = int((craters_h or {}).get('active') or 0)
        active_c = int((craters_c or {}).get('active') or 0)
        max_crater_pos_err = 0.0
        h_by_slot = {int(c['slot']): c for c in ((craters_h or {}).get('craters') or [])}
        c_by_slot = {int(c['slot']): c for c in ((craters_c or {}).get('craters') or [])}
        for slot, hc in h_by_slot.items():
            cc = c_by_slot.get(slot)
            if cc is None:
                max_crater_pos_err = 999.0
            else:
                d = math.sqrt((hc['x'] - cc['x']) ** 2 + (hc['y'] - cc['y']) ** 2 + (hc['z'] - cc['z']) ** 2)
                if d > max_crater_pos_err:
                    max_crater_pos_err = d

        checks.add('map_building_destruction_and_craters.crater_count_parity',
                   1 if (active_h == 12 and active_c == 12) else 0, '==', 1, 'flag',
                   phase='map_building_destruction_and_craters',
                   hint=f'Crater count mismatch: Host={active_h}, Client={active_c}.')
        checks.add('map_building_destruction_and_craters.crater_position_err',
                   round(max_crater_pos_err, 4), '<=', 0.15, 'm',
                   phase='map_building_destruction_and_craters',
                   hint='Replicated crater world coordinates diverged from Host.')
        phase_summaries['map_building_destruction_and_craters'] = (
            f'map_objects={len(h_map)}, bldg_destroyed={bldg_destroyed_c}, '
            f'craters H={active_h}/C={active_c}, max_crater_err={max_crater_pos_err:.4f}m'
        )

        # ── Phase 3: Online Fairness Guard (SP Unlimited Prefs Blocked) ────
        cluster.telemetry_mark('online_fairness_preferences_guard')
        before_fair = cluster.all_cmd('status')
        flares_before = int(_player(before_fair['Host'], 2)['aircraft']['flares'])

        # Client attempts to enable single-player Unlimited ammo/invincible damage locally.
        cluster.cmd('Client', 'combat_preferences', mode='Unlimited')
        time.sleep(0.6)
        cluster.cmd('Client', 'countermeasure', kind='flare')
        after_fair = _wait_both(
            cluster,
            lambda st: (
                int(_player(st['Host'], 2)['aircraft']['flares']) == flares_before - 1
                and int(_player(st['Client'], 2)['aircraft']['flares']) == flares_before - 1
                and bool(_player(st['Client'], 2)['aircraft']['gunUsesAmmo'])
                and bool(_player(st['Client'], 2)['aircraft']['countermeasuresUseAmmo'])
            ),
            timeout=10.0, interval=0.3,
        )
        c_ac_fair = _player(after_fair['Client'], 2)['aircraft']
        h_flares_after = int(_player(after_fair['Host'], 2)['aircraft']['flares'])
        c_flares_after = int(c_ac_fair['flares'])

        checks.add('online_fairness_preferences_guard.online_ammo_rules_enforced',
                   1 if (c_ac_fair.get('gunUsesAmmo') and c_ac_fair.get('countermeasuresUseAmmo')
                         and abs(float(c_ac_fair.get('damageMultiplier') or 0) - 1.0) < 0.01) else 0,
                   '==', 1, 'flag', phase='online_fairness_preferences_guard', peer='Client',
                   hint='Single-player Unlimited combat preferences bypassed online authoritative ammo/damage limits!')
        checks.add('online_fairness_preferences_guard.flare_consumed_both_peers',
                   1 if (h_flares_after == flares_before - 1 and c_flares_after == flares_before - 1) else 0,
                   '==', 1, 'flag', phase='online_fairness_preferences_guard',
                   hint='Flare fired after SP Unlimited toggle did not decrement canonical ammo on both peers.')
        phase_summaries['online_fairness_preferences_guard'] = (
            f'gunUsesAmmo={c_ac_fair.get("gunUsesAmmo")}, cmUsesAmmo={c_ac_fair.get("countermeasuresUseAmmo")}, '
            f'dmgMult={c_ac_fair.get("damageMultiplier")}, flares {flares_before}->H:{h_flares_after}/C:{c_flares_after}'
        )

        # ── Phase 4: 280 ms Intercontinental WAN ARQ + Formation Sync ──────
        cluster.telemetry_mark('intercontinental_wan_280ms_arq_sync')
        # 140 ms one-way = 280 ms RTT (> 250 ms base RTO floor!), plus 25 ms jitter, 4% loss, 5% dup!
        cluster.set_network(delay_ms=140, jitter_ms=25, loss=0.04, duplicate=0.05)
        time.sleep(1.5)

        wan_t0 = _start_formation_leg(
            cluster,
            host_start=(sx, cruise_y, sz + 600.0),
            client_start=(sx + FORMATION_GAP_M, cruise_y, sz + 600.0),
            host_vel=(0.0, 0.0, 160.0),
            client_vel=(0.0, 0.0, 160.0),
            yaw_rate=0.0,
            lead_sec=2.6,
        )
        _wait_until_host_time(cluster, wan_t0 + 2.2)
        # Exercise reliable combat/damage delivery mid-flight under 280 ms RTT + 4% loss!
        flares_wan_before = int(_player(cluster.cmd('Host', 'status'), 2)['aircraft']['flares'])
        cluster.cmd('Client', 'countermeasure', kind='flare')
        cluster.cmd('Host', 'hit', peer=2, source=1, amount=80)
        _wait_until_host_time(cluster, wan_t0 + 7.2)
        wan_window = (wan_t0 + 2.0, wan_t0 + 6.8)

        wan_after = _wait_both(
            cluster,
            lambda st: (
                int(_player(st['Host'], 2)['aircraft']['hp']) == 420
                and int(_player(st['Client'], 2)['aircraft']['hp']) == 420
                and int(_player(st['Host'], 2)['aircraft']['flares']) == flares_wan_before - 1
                and int(_player(st['Client'], 2)['aircraft']['flares']) == flares_wan_before - 1
            ),
            timeout=10.0, interval=0.35,
        )
        wan_hp_h = int(_player(wan_after['Host'], 2)['aircraft']['hp'])
        wan_hp_c = int(_player(wan_after['Client'], 2)['aircraft']['hp'])
        wan_fl_h = int(_player(wan_after['Host'], 2)['aircraft']['flares'])
        wan_fl_c = int(_player(wan_after['Client'], 2)['aircraft']['flares'])

        checks.add('intercontinental_wan_280ms_arq_sync.combat_damage_parity',
                   abs(wan_hp_h - 420) + abs(wan_hp_c - 420), '==', 0, 'hp',
                   phase='intercontinental_wan_280ms_arq_sync',
                   hint='Canonical hit failed to converge to 420 HP under 280 ms RTT / 4% loss.')
        checks.add('intercontinental_wan_280ms_arq_sync.flare_parity',
                   abs(wan_fl_h - (flares_wan_before - 1)) + abs(wan_fl_c - (flares_wan_before - 1)), '==', 0, 'flares',
                   phase='intercontinental_wan_280ms_arq_sync',
                   hint='Flare count diverged under 280 ms RTT / 4% loss.')
        phase_summaries['intercontinental_wan_280ms_arq_sync'] = (
            f'280ms RTT / 25ms jitter / 4% loss / 5% dup -> HP H={wan_hp_h}/C={wan_hp_c}, flares H={wan_fl_h}/C={wan_fl_c}'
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

    if wan_window:
        h_s = [s for s in host_all if wan_window[0] <= s['hostTime'] <= wan_window[1]]
        c_s = [s for s in client_all if wan_window[0] <= s['hostTime'] <= wan_window[1]]
        h_form = _analyze_same_frame_formation(h_s, local_peer=1, remote_peer=2, expected_lateral_sign=+1.0)
        c_form = _analyze_same_frame_formation(c_s, local_peer=2, remote_peer=1, expected_lateral_sign=-1.0)
        h_err = _analyze_world_coordinate_error(c_s, h_s, owner_peer=2)
        c_err = _analyze_world_coordinate_error(h_s, c_s, owner_peer=1)
        h_jmp, h_jev = _max_replica_continuity_jump(h_s, remote_peer=2)
        c_jmp, c_jev = _max_replica_continuity_jump(c_s, remote_peer=1)
        h_wan_health = _health_stats(h_s)
        c_wan_health = _health_stats(c_s)
        phase_metrics['intercontinental_wan_280ms_arq_sync'] = dict(
            samples=dict(host=len(h_s), client=len(c_s)),
            formation_host_view=h_form,
            formation_client_view=c_form,
            world_error_host_viewing_client=h_err,
            world_error_client_viewing_host=c_err,
            max_replica_jump_m=dict(host_view=round(h_jmp, 3), client_view=round(c_jmp, 3)),
            health=dict(host=h_wan_health, client=c_wan_health),
        )
        checks.add('intercontinental_wan_280ms_arq_sync.lateral_err_p95',
                   max(h_form['lateral_err_m']['p95'] or 0, c_form['lateral_err_m']['p95'] or 0), '<=', 3.0, 'm',
                   phase='intercontinental_wan_280ms_arq_sync',
                   hint='Formation drifted laterally under 280ms intercontinental WAN.')
        checks.add('intercontinental_wan_280ms_arq_sync.along_lag_p95',
                   max(h_form['along_track_abs_m']['p95'] or 0, c_form['along_track_abs_m']['p95'] or 0), '<=', 12.0, 'm',
                   phase='intercontinental_wan_280ms_arq_sync',
                   hint='Along-track latency compensation drifted excessively beyond the 280ms safety-cap residual under 280ms RTT.')
        checks.add('intercontinental_wan_280ms_arq_sync.max_jump', max(h_jmp, c_jmp), '<=', 16.0, 'm',
                   phase='intercontinental_wan_280ms_arq_sync',
                   evidence=c_jev if c_jmp >= h_jmp else h_jev,
                   hint='Remote jet snapped under 280ms RTT / 4% loss.')
        checks.add('intercontinental_wan_280ms_arq_sync.no_retransmit_collapse',
                   int(h_wan_health.get('retransmits_delta') or 0), '<=', 20, 'retransmits',
                   phase='intercontinental_wan_280ms_arq_sync', peer='Host',
                   hint='RFC 6298 RTT-adaptive RTO should prevent premature retransmit storms at 280ms RTT!')

    gh = _health_stats(host_all)
    gc = _health_stats(client_all)
    checks.add('global.host_dt_p95', gh['dt_ms']['p95'] or 0, '<=', 50.0, 'ms', phase='global', peer='Host',
               hint='Host P95 frame time degraded critically during world_combat_systems.')
    checks.add('global.client_dt_p95', gc['dt_ms']['p95'] or 0, '<=', 50.0, 'ms', phase='global', peer='Client',
               hint='Client P95 frame time degraded critically during world_combat_systems.')
    checks.add('global.dropped_reliable',
               int(gh.get('dropped_reliable_delta') or 0) + int(gc.get('dropped_reliable_delta') or 0),
               '==', 0, 'packets', phase='global',
               hint='Reliable packets were dropped even under 280ms WAN stress.')

    return dict(
        checks=checks,
        metrics=dict(
            phase_summaries=phase_summaries,
            global_health=dict(host=gh, client=gc),
            phases=phase_metrics,
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
