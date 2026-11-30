"""Scenario #3: dogfight_combat — Authoritative weapons, damage, tamper repair, kill/eject/respawn life epochs under WAN loss.

Exercises five hard combat & lifecycle edge-case phases across 2 real headless game instances:
  1. gun_burst_authority_clean        : Real native Gun2 bursts, bullet replication, ammo & HP parity
  2. weapons_countermeasures_wan_loss : Flares, chaff, missile release, gun burst + forged old-epoch flare under 160ms RTT / 8% loss
  3. tamper_and_replica_self_heal     : Client tampers Host HP, deletes wing part, destroys replica -> automatic canonical rebuild
  4. lethal_kill_eject_respawn_epoch  : Canonical kill & score parity, fresh respawn LifeId, pilot ejection without death, zero zombie aircraft
  5. post_respawn_flight_sync         : Nose-to-nose 30m formation flight immediately on the new aircraft LifeId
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


def _total_stores(ac):
    return sum(int(s.get('count') or 0) for s in (ac.get('stores') or []))


def _wait_for_condition(cluster, predicate, timeout=15.0, interval=0.3, label='condition'):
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

    cluster.telemetry_start(interval_ms=50, phase='combat_setup', capacity=8000)
    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        cluster.cmd('Host', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=0.0, backDist=42.0, upDist=14.0, lookAhead=24.0, fov=56.0)
        cluster.cmd('Client', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=0.0, backDist=42.0, upDist=14.0, lookAhead=24.0, fov=56.0)
    host_ac0 = _player(flight['Host'], 1)['aircraft']
    sx, sy, sz = [float(v) for v in host_ac0['absolutePosition']]
    cruise_y = sy + 250.0
    phase_summaries = {}
    post_respawn_window = None

    try:
        # Lift both aircraft briefly to clear airfield terrain before holding for combat checks.
        launch_stage = _start_formation_leg(
            cluster,
            host_start=(sx, cruise_y, sz),
            client_start=(sx + FORMATION_GAP_M, cruise_y, sz),
            host_vel=(0.0, 0.0, 1.0),
            client_vel=(0.0, 0.0, 1.0),
            yaw_rate=0.0,
            lead_sec=2.6,
        )
        _wait_until_host_time(cluster, launch_stage + 0.4)
        for role in cluster.roles:
            cluster.cmd(role, 'hold', enabled=True)
        time.sleep(0.4)

        # ── Phase 1: Gun Burst Authority & Bullet Replication (Clean LAN) ───
        cluster.telemetry_mark('gun_burst_authority_clean')
        cluster.all_cmd('probe_observations', clear=True)
        cluster.cmd('Client', 'aim_at', target=1, distance=110.0)
        time.sleep(0.5)
        before_gun = cluster.all_cmd('status')
        c_ammo_before = int(_player(before_gun['Client'], 2)['aircraft']['gunAmmo'])
        h_hp_before = int(_player(before_gun['Host'], 1)['aircraft']['hp'])

        # Fire 2 single 25mm cannon rounds (2 x 70 = 140 dmg -> 500 -> 360 HP, safely above 300 HP critical-burn threshold!).
        for _ in range(2):
            cluster.cmd('Client', 'gun_once')
            time.sleep(0.25)
        time.sleep(0.9)

        after_gun = _wait_for_condition(
            cluster,
            lambda st: _player(st['Host'], 2)['aircraft']['gunAmmo'] == _player(st['Client'], 2)['aircraft']['gunAmmo'],
            timeout=5.0, interval=0.25, label='gun ammo parity',
        )
        obs_clean = cluster.all_cmd('probe_observations', clear=True)
        c_ammo_after = int(_player(after_gun['Client'], 2)['aircraft']['gunAmmo'])
        h_sees_c_ammo = int(_player(after_gun['Host'], 2)['aircraft']['gunAmmo'])
        h_hp_after = int(_player(after_gun['Host'], 1)['aircraft']['hp'])
        c_sees_h_hp = int(_player(after_gun['Client'], 1)['aircraft']['hp'])
        h_bullets = sum(1 for e in (obs_clean['Host'].get('events') or []) if e.get('kind') == 'Bullet')
        c_bullets = sum(1 for e in (obs_clean['Client'].get('events') or []) if e.get('kind') == 'Bullet')

        checks.add('gun_burst_authority_clean.ammo_decremented', c_ammo_before - c_ammo_after, '>=', 2, 'rounds',
                   phase='gun_burst_authority_clean', peer='Client',
                   hint='Client native Gun2 did not fire or consume ammunition.')
        checks.add('gun_burst_authority_clean.ammo_parity', abs(h_sees_c_ammo - c_ammo_after), '==', 0, 'rounds',
                   phase='gun_burst_authority_clean',
                   hint='Host and Client disagree on Client remaining gun ammo after clean burst.')
        checks.add('gun_burst_authority_clean.bullets_replicated_host', h_bullets, '>=', 1, 'bullets',
                   phase='gun_burst_authority_clean', peer='Host',
                   hint='Host did not materialize native Bullet2 projectiles from Client gun fire.')
        checks.add('gun_burst_authority_clean.bullets_replicated_client', c_bullets, '>=', 1, 'bullets',
                   phase='gun_burst_authority_clean', peer='Client',
                   hint='Client did not observe native Bullet2 projectiles.')
        checks.add('gun_burst_authority_clean.host_hp_parity', abs(h_hp_after - c_sees_h_hp), '==', 0, 'hp',
                   phase='gun_burst_authority_clean',
                   hint='Client view of Host HP diverges from Host authoritative HP after gun hits.')
        phase_summaries['gun_burst_authority_clean'] = (
            f'ammo {c_ammo_before}->{c_ammo_after} (host={h_sees_c_ammo}), '
            f'bullets H={h_bullets}/C={c_bullets}, Host HP {h_hp_before}->{h_hp_after} (client={c_sees_h_hp})'
        )

        # ── Phase 2: Weapons, Countermeasures & Stale-Epoch Rejection Under WAN Loss ─
        # Shift Client 80m laterally so Phase 2's missile launch & WAN gun burst fly cleanly past Host
        # (keeping Host alive for Phase 3's tamper & replica self-heal test!).
        cluster.cmd(
            'Client', 'test_motion', enabled=True,
            absoluteStart=[sx + 80.0, cruise_y, sz], velocity=[0.0, 0.0, 1.0],
            yawDegreesPerSecond=0.0, alignForward=True,
        )
        time.sleep(0.4)
        cluster.cmd('Client', 'hold', enabled=True)
        cluster.telemetry_mark('weapons_countermeasures_wan_loss')
        cluster.set_network(delay_ms=80, jitter_ms=25, loss=0.08, duplicate=0.02)
        time.sleep(0.5)
        before_wan = cluster.all_cmd('status')
        c_ac_wan0 = _player(before_wan['Client'], 2)['aircraft']
        flares0 = int(c_ac_wan0['flares'])
        chaff0 = int(c_ac_wan0['chaff'])
        stores0 = _total_stores(c_ac_wan0)
        ammo0 = int(c_ac_wan0['gunAmmo'])
        cur_epoch = int(_player(before_wan['Client'], 2)['epoch'])

        # Fire 2 flares, 2 chaff, 1 missile, 1 gun burst, plus inject a forged stale-epoch flare!
        cluster.cmd('Client', 'countermeasure', kind='flare')
        time.sleep(0.25)
        cluster.cmd('Client', 'countermeasure', kind='flare')
        time.sleep(0.25)
        cluster.cmd('Client', 'countermeasure', kind='chaff')
        time.sleep(0.25)
        cluster.cmd('Client', 'countermeasure', kind='chaff')
        time.sleep(0.25)
        # Forged flare from an expired loadout epoch must be rejected by Host!
        cluster.cmd('Client', 'old_epoch_flare', epoch=max(0, cur_epoch - 1) if cur_epoch > 0 else 9999)
        rel_res = cluster.cmd('Client', 'release')
        # Also verify Host stayed alive (non-lethal burst) so Phase 3 tamper-repair runs on a living replica!
        cluster.cmd('Client', 'gun', seconds=0.15)
        time.sleep(1.8)

        after_wan = _wait_for_condition(
            cluster,
            lambda st: (
                _player(st['Host'], 2)['aircraft']['flares'] == _player(st['Client'], 2)['aircraft']['flares']
                and _player(st['Host'], 2)['aircraft']['chaff'] == _player(st['Client'], 2)['aircraft']['chaff']
                and _total_stores(_player(st['Host'], 2)['aircraft']) == _total_stores(_player(st['Client'], 2)['aircraft'])
                and _player(st['Host'], 2)['aircraft']['gunAmmo'] == _player(st['Client'], 2)['aircraft']['gunAmmo']
            ),
            timeout=8.0, interval=0.3, label='WAN weapons/CM parity',
        )
        obs_wan = cluster.all_cmd('probe_observations', clear=True)
        h_c_ac = _player(after_wan['Host'], 2)['aircraft']
        c_c_ac = _player(after_wan['Client'], 2)['aircraft']
        flares_spent_h = flares0 - int(h_c_ac['flares'])
        flares_spent_c = flares0 - int(c_c_ac['flares'])
        chaff_spent_h = chaff0 - int(h_c_ac['chaff'])
        chaff_spent_c = chaff0 - int(c_c_ac['chaff'])
        stores_h = _total_stores(h_c_ac)
        stores_c = _total_stores(c_c_ac)
        ammo_h = int(h_c_ac['gunAmmo'])
        ammo_c = int(c_c_ac['gunAmmo'])
        h_munitions = sum(1 for e in (obs_wan['Host'].get('events') or []) if e.get('kind') == 'Munition')
        c_munitions = sum(1 for e in (obs_wan['Client'].get('events') or []) if e.get('kind') == 'Munition')

        # Wait 1.0s more to verify gun is NOT stuck firing under 8% packet loss!
        time.sleep(1.0)
        post_wan = cluster.all_cmd('status')
        ammo_after_dwell = int(_player(post_wan['Host'], 2)['aircraft']['gunAmmo'])

        checks.add('weapons_countermeasures_wan_loss.flare_count_exact', flares_spent_h, '==', 2, 'flares',
                   phase='weapons_countermeasures_wan_loss', peer='Host',
                   hint='Expected exactly 2 flares consumed (forged old-epoch flare must be rejected).')
        checks.add('weapons_countermeasures_wan_loss.flare_parity', abs(flares_spent_h - flares_spent_c), '==', 0, 'flares',
                   phase='weapons_countermeasures_wan_loss',
                   hint='Host and Client flare counts diverged under 160ms/8% WAN loss.')
        checks.add('weapons_countermeasures_wan_loss.chaff_parity', abs(chaff_spent_h - chaff_spent_c), '==', 0, 'chaff',
                   phase='weapons_countermeasures_wan_loss',
                   hint='Host and Client chaff counts diverged under 160ms/8% WAN loss.')
        checks.add('weapons_countermeasures_wan_loss.missile_launched', 1 if rel_res.get('launched') else 0, '==', 1, 'flag',
                   phase='weapons_countermeasures_wan_loss', peer='Client',
                   hint='Client native missile ReleaseWeapon() failed.')
        checks.add('weapons_countermeasures_wan_loss.stores_decremented_and_parity', abs(stores_h - stores_c) + (0 if stores_h < stores0 else 100), '==', 0, 'stores',
                   phase='weapons_countermeasures_wan_loss',
                   hint='Missile store counts failed to decrement identically on Host and Client under WAN loss.')
        checks.add('weapons_countermeasures_wan_loss.munition_replicated', min(h_munitions, c_munitions), '>=', 1, 'munitions',
                   phase='weapons_countermeasures_wan_loss',
                   hint='Launched munition did not materialize natively on both Host and Client.')
        checks.add('weapons_countermeasures_wan_loss.ammo_parity', abs(ammo_h - ammo_c), '==', 0, 'rounds',
                   phase='weapons_countermeasures_wan_loss',
                   hint='Gun ammo diverged between Host and Client under 8% UDP loss.')
        checks.add('weapons_countermeasures_wan_loss.no_stuck_gun_fire', abs(ammo_after_dwell - ammo_h), '==', 0, 'rounds',
                   phase='weapons_countermeasures_wan_loss',
                   hint='Gun kept firing/consuming ammo after burst ended under packet loss!')
        phase_summaries['weapons_countermeasures_wan_loss'] = (
            f'flares -{flares_spent_h}/-{flares_spent_c}, chaff -{chaff_spent_h}/-{chaff_spent_c}, '
            f'stores {stores0}->{stores_h}/{stores_c} (munitions H={h_munitions}/C={c_munitions}), '
            f'ammo {ammo0}->{ammo_h}/{ammo_c} (stuck_delta={ammo_after_dwell - ammo_h})'
        )

        # ── Phase 3: Client Tampering & Forced Replica Deletion Self-Healing ─
        cluster.set_network()
        cluster.telemetry_mark('tamper_and_replica_self_heal')
        pre_tamper = cluster.all_cmd('status')
        host_hp_canonical = int(_player(pre_tamper['Host'], 1)['aircraft']['hp'])
        old_client_inst = int(_player(pre_tamper['Client'], 1)['aircraft']['instance'])

        cluster.cmd('Client', 'tamper_hp', peer=1, hp=1)
        cluster.cmd('Client', 'delete_part', peer=1, index=0)
        cluster.cmd('Client', 'delete_replica', peer=1)

        repaired = _wait_for_condition(
            cluster,
            lambda st: (
                _player(st['Client'], 1) is not None
                and _player(st['Client'], 1).get('aircraft') is not None
                and int(_player(st['Client'], 1)['aircraft']['instance']) != old_client_inst
                and int(_player(st['Client'], 1)['aircraft']['hp']) == int(_player(st['Host'], 1)['aircraft']['hp'])
            ),
            timeout=10.0, interval=0.35, label='Host replica self-heal on Client',
        )
        h_hp_after_tamper = int(_player(repaired['Host'], 1)['aircraft']['hp'])
        c_rep_ac = _player(repaired['Client'], 1).get('aircraft')
        c_rebuilt_inst = int(c_rep_ac['instance']) if c_rep_ac else 0
        c_rebuilt_hp = int(c_rep_ac['hp']) if c_rep_ac else -1

        checks.add('tamper_and_replica_self_heal.host_unaffected', abs(h_hp_after_tamper - host_hp_canonical), '==', 0, 'hp',
                   phase='tamper_and_replica_self_heal', peer='Host',
                   hint='Client local tampering affected Host authoritative aircraft HP!')
        checks.add('tamper_and_replica_self_heal.replica_rebuilt', 1 if (c_rebuilt_inst != 0 and c_rebuilt_inst != old_client_inst) else 0, '==', 1, 'flag',
                   phase='tamper_and_replica_self_heal', peer='Client',
                   hint='Client failed to recreate destroyed Host aircraft replica from canonical world state.')
        checks.add('tamper_and_replica_self_heal.rebuilt_hp_matches_host', abs(c_rebuilt_hp - h_hp_after_tamper), '==', 0, 'hp',
                   phase='tamper_and_replica_self_heal', peer='Client',
                   hint='Rebuilt Host replica on Client did not restore canonical HP.')
        phase_summaries['tamper_and_replica_self_heal'] = (
            f'Host HP={h_hp_after_tamper} (unchanged), Client replica inst {old_client_inst}->{c_rebuilt_inst} hp={c_rebuilt_hp}'
        )

        # ── Phase 4: Lethal Combat Kill, Score Parity, Ejection & Fresh Respawn Life ─
        cluster.telemetry_mark('lethal_kill_eject_respawn_epoch')
        pre_kill = cluster.all_cmd('status')
        life_before = int(_player(pre_kill['Host'], 2)['life'])

        # Host delivers authoritative lethal damage to Client -> kill + death + canonical score!
        cluster.cmd('Host', 'hit', peer=2, source=1, amount=10000)
        killed = _wait_for_condition(
            cluster,
            lambda st: all(
                _player(s, 1)['kills'] == 1 and _player(s, 2)['deaths'] == 1 and not _player(s, 2)['alive']
                for s in st.values()
            ),
            timeout=14.0, interval=0.35, label='canonical kill and score sync',
        )
        h_kills_h = int(_player(killed['Host'], 1)['kills'])
        h_kills_c = int(_player(killed['Client'], 1)['kills'])
        c_deaths_h = int(_player(killed['Host'], 2)['deaths'])
        c_deaths_c = int(_player(killed['Client'], 2)['deaths'])

        checks.add('lethal_kill_eject_respawn_epoch.host_kill_credited_once', h_kills_h, '==', 1, 'kills',
                   phase='lethal_kill_eject_respawn_epoch', peer='Host',
                   hint='Lethal canonical hit did not credit exactly 1 kill on Host.')
        checks.add('lethal_kill_eject_respawn_epoch.score_parity', abs(h_kills_h - h_kills_c) + abs(c_deaths_h - c_deaths_c), '==', 0, 'diff',
                   phase='lethal_kill_eject_respawn_epoch',
                   hint='Host and Client disagree on canonical kills/deaths totals (possible double-count).')

        # Respawn #1 (after lethal death) -> must grant life_before + 1 with full HP 500!
        cluster.cmd('Client', 'respawn')
        resp1 = _wait_for_condition(
            cluster,
            lambda st: all(
                _player(s, 2)['alive']
                and _player(s, 2)['life'] == life_before + 1
                and _player(s, 2).get('aircraft') is not None
                and int(_player(s, 2)['aircraft']['hp']) == 500
                for s in st.values()
            ),
            timeout=12.0, interval=0.35, label='respawn after kill',
        )
        life_resp1_h = int(_player(resp1['Host'], 2)['life'])
        life_resp1_c = int(_player(resp1['Client'], 2)['life'])
        hp_resp1_h = int((_player(resp1['Host'], 2).get('aircraft') or {}).get('hp') or -1)
        hp_resp1_c = int((_player(resp1['Client'], 2).get('aircraft') or {}).get('hp') or -1)

        checks.add('lethal_kill_eject_respawn_epoch.respawn_life_incremented', 1 if (life_resp1_h == life_before + 1 and life_resp1_c == life_before + 1) else 0, '==', 1, 'flag',
                   phase='lethal_kill_eject_respawn_epoch',
                   hint='Respawn after kill did not advance Client LifeId identically on Host and Client.')
        checks.add('lethal_kill_eject_respawn_epoch.respawn_full_hp', 1 if (hp_resp1_h == 500 and hp_resp1_c == 500) else 0, '==', 1, 'flag',
                   phase='lethal_kill_eject_respawn_epoch',
                   hint='Fresh respawned aircraft did not start at canonical full HP 500 on both peers.')

        # Ejection (must NOT increment pilot death count!) -> Respawn #2 (life_before + 2)
        cluster.cmd('Client', 'eject')
        ejected = _wait_for_condition(
            cluster,
            lambda st: all(not _player(s, 2)['alive'] for s in st.values()),
            timeout=8.0, interval=0.3, label='ejection sync',
        )
        eject_deaths_h = int(_player(ejected['Host'], 2)['deaths'])
        eject_deaths_c = int(_player(ejected['Client'], 2)['deaths'])
        checks.add('lethal_kill_eject_respawn_epoch.eject_no_extra_death', max(eject_deaths_h, eject_deaths_c), '==', 1, 'deaths',
                   phase='lethal_kill_eject_respawn_epoch',
                   hint='Safe pilot ejection incorrectly incremented deaths count.')

        cluster.cmd('Client', 'respawn')
        resp2 = _wait_for_condition(
            cluster,
            lambda st: all(
                _player(s, 2)['alive']
                and _player(s, 2)['life'] == life_before + 2
                and _player(s, 2).get('aircraft') is not None
                and int(_player(s, 2)['aircraft']['hp']) == 500
                for s in st.values()
            ),
            timeout=12.0, interval=0.35, label='respawn after ejection',
        )
        life_resp2_h = int(_player(resp2['Host'], 2)['life'])
        life_resp2_c = int(_player(resp2['Client'], 2)['life'])
        tm_h = cluster.cmd('Host', 'test_metrics')
        tm_c = cluster.cmd('Client', 'test_metrics')

        checks.add('lethal_kill_eject_respawn_epoch.post_eject_life_incremented', 1 if (life_resp2_h == life_before + 2 and life_resp2_c == life_before + 2) else 0, '==', 1, 'flag',
                   phase='lethal_kill_eject_respawn_epoch',
                   hint='Respawn after ejection did not grant fresh LifeId on both peers.')
        checks.add('lethal_kill_eject_respawn_epoch.zero_zombie_aircraft', max(int(tm_h['aircraft']), int(tm_c['aircraft'])), '<=', 2, 'aircraft',
                   phase='lethal_kill_eject_respawn_epoch',
                   hint='Leaked/zombie UniAircraft instances remained after kill + ejection + 2 respawns!')
        phase_summaries['lethal_kill_eject_respawn_epoch'] = (
            f'kills H={h_kills_h}/C={h_kills_c}, deaths H={eject_deaths_h}/C={eject_deaths_c}, '
            f'life {life_before}->{life_resp1_h}->{life_resp2_h}, live_aircraft H={tm_h["aircraft"]}/C={tm_c["aircraft"]}'
        )

        # ── Phase 5: Post-Respawn Formation Sync on Fresh LifeId ───────────
        # Proves the brand-new aircraft life smoothly syncs nose-to-nose without stale-life interference!
        if capture_video:
            cluster.cmd('Host', 'video_capture', op='camera',
                        slotOffsetRight=FORMATION_GAP_M * 0.5, backDist=68.0, upDist=21.0, lookAhead=6.0, fov=50.0)
            cluster.cmd('Client', 'video_capture', op='camera',
                        slotOffsetRight=-FORMATION_GAP_M * 0.5, backDist=68.0, upDist=21.0, lookAhead=6.0, fov=50.0)
        st_post = cluster.all_cmd('status')
        c_new_ac = _player(st_post['Client'], 2)['aircraft']
        csx, csy, csz = [float(v) for v in c_new_ac['absolutePosition']]
        fy = csy + 250.0
        launch_post = _start_formation_leg(
            cluster,
            host_start=(csx - FORMATION_GAP_M, fy, csz),
            client_start=(csx, fy, csz),
            host_vel=(0.0, 0.0, 150.0),
            client_vel=(0.0, 0.0, 150.0),
            yaw_rate=0.0,
            lead_sec=3.0,
        )
        _wait_until_host_time(cluster, launch_post + 1.5)
        cluster.telemetry_mark('post_respawn_flight_sync')
        t_lo = launch_post + 1.6
        _wait_until_host_time(cluster, launch_post + 5.5)
        t_hi = launch_post + 5.4
        post_respawn_window = (t_lo, t_hi)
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
    if post_respawn_window:
        h_s = [s for s in host_all if post_respawn_window[0] <= s['hostTime'] <= post_respawn_window[1]]
        c_s = [s for s in client_all if post_respawn_window[0] <= s['hostTime'] <= post_respawn_window[1]]
        h_form = _analyze_same_frame_formation(h_s, local_peer=1, remote_peer=2, expected_lateral_sign=+1.0)
        c_form = _analyze_same_frame_formation(c_s, local_peer=2, remote_peer=1, expected_lateral_sign=-1.0)
        c_err = _analyze_world_coordinate_error(h_s, c_s, owner_peer=1)
        h_err = _analyze_world_coordinate_error(c_s, h_s, owner_peer=2)
        h_jmp, h_jev = _max_replica_continuity_jump(h_s, remote_peer=2)
        c_jmp, c_jev = _max_replica_continuity_jump(c_s, remote_peer=1)
        phase_metrics['post_respawn_flight_sync'] = dict(
            samples=dict(host=len(h_s), client=len(c_s)),
            formation_host_view=h_form,
            formation_client_view=c_form,
            world_error_client_viewing_host=c_err,
            world_error_host_viewing_client=h_err,
            continuity=dict(host_replica_max_jump_m=h_jmp, client_replica_max_jump_m=c_jmp),
            origin=dict(host_shifts=_origin_stats(h_s)['shifts'], client_shifts=_origin_stats(c_s)['shifts']),
        )
        checks.add('post_respawn_flight_sync.lateral_err_p95',
                   max(h_form['lateral_err_m']['p95'] or 0, c_form['lateral_err_m']['p95'] or 0), '<=', 2.5, 'm',
                   phase='post_respawn_flight_sync',
                   hint='Fresh post-respawn aircraft life drifted laterally in formation.')
        checks.add('post_respawn_flight_sync.along_lag_p95',
                   max(h_form['along_track_abs_m']['p95'] or 0, c_form['along_track_abs_m']['p95'] or 0), '<=', 4.5, 'm',
                   phase='post_respawn_flight_sync',
                   hint='Fresh post-respawn aircraft life failed nose-to-nose latency compensation.')
        checks.add('post_respawn_flight_sync.max_jump', max(h_jmp, c_jmp), '<=', 12.0, 'm',
                   phase='post_respawn_flight_sync',
                   evidence=c_jev if c_jmp >= h_jmp else h_jev,
                   hint='Fresh post-respawn aircraft jumped/snapped.')

    gh = _health_stats(host_all)
    gc = _health_stats(client_all)
    checks.add('global.host.runtime_faults', gh.get('fault_count_end', 0), '==', 0, 'faults', peer='Host')
    checks.add('global.client.runtime_faults', gc.get('fault_count_end', 0), '==', 0, 'faults', peer='Client')
    checks.add('global.radar_list_bounded',
               max(gh.get('active_radars_max', 0), gc.get('active_radars_max', 0)), '<=', 16, 'radars',
               hint='Radar.ActiveRadars leaked across aircraft kill/eject/respawn cycles!')

    return dict(
        checks=checks,
        metrics=dict(
            phase_summaries=phase_summaries,
            global_health=dict(host=gh, client=gc),
            phases=phase_metrics,
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
