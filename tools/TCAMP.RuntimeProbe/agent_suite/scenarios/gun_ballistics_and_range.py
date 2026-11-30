"""Scenario #8: gun_ballistics_and_range — 25 mm GAU-12/U ballistics, range brackets, velocity inheritance, high-G WAN & pool cleanup.

Exercises five 25 mm cannon ballistics & range phases across 2 real headless game instances:
  1. gau12_25mm_catalog_and_close_200m     : Verify GAU-12 25 mm stats (1300 m/s) + bidirectional 200 m hits & ammo parity
  2. medium_range_650m_ballistic_drop      : 650 m Client -> Host burst with gravity drop compensation -> hits & HP parity
  3. long_range_1200m_and_extended_range   : 1,200 m hit -> 1,850 m HE/AP cutoff (vanilla) or 2,200 m extreme range (modded) -> expiry cleanup
  4. moving_target_180ms_vel_inheritance   : Both jets flying 180 m/s in trail (300 m) -> Client burst inherits velocity & hits moving Host
  5. high_g_sustained_burst_160ms_wan      : 160 ms RTT / 4% loss while pulling 12 deg/s turn -> sustained burst accepted & 0 leaked bullets
"""
import time
from agent_suite.framework import CheckRegistry
from agent_suite.scenarios.formation_sync import (
    _health_stats,
    _start_formation_leg,
    _wait_until_host_time,
)
from agent_suite.scenarios.missile_guidance_and_flares import _respawn_if_needed


def _player(status, peer_id):
    return next((p for p in (status.get('players') or []) if p['peer'] == peer_id), None)


def _wait_both(cluster, predicate, timeout=12.0, interval=0.25):
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        last = cluster.all_cmd('status')
        if predicate(last):
            return last
        time.sleep(interval)
    return last


def _fire_burst_rounds(cluster, shooter_role, count, interval=0.14):
    for i in range(count):
        cluster.cmd(shooter_role, 'gun_once')
        if i + 1 < count:
            time.sleep(interval)


def _wait_bullets_cleared(cluster, timeout=12.0, interval=0.35):
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        last = cluster.all_cmd('bullet_status')
        active = int(last['Host'].get('activeCount') or 0) + int(last['Client'].get('activeCount') or 0)
        if active == 0:
            return 0, last
        time.sleep(interval)
    active = int(last['Host'].get('activeCount') or 0) + int(last['Client'].get('activeCount') or 0)
    return active, last


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    flight = cluster.start_dogfight_flight(
        aircraft='AV8B', loadout='Air Superiority', spawn=0, airfield='ToramaruAirfield',
    )

    cluster.telemetry_start(interval_ms=50, phase='gun_setup', capacity=12000)
    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        cluster.cmd('Host', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=0.0, backDist=36.0, upDist=10.0, lookAhead=32.0, fov=56.0)
        cluster.cmd('Client', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=0.0, backDist=36.0, upDist=10.0, lookAhead=32.0, fov=56.0)

    host_ac0 = _player(flight['Host'], 1)['aircraft']
    sx, sy, sz = [float(v) for v in host_ac0['absolutePosition']]
    alt_y = sy + 520.0
    phase_summaries = {}

    try:
        # Lift both jets well above island hills.
        t0 = _start_formation_leg(
            cluster,
            host_start=(sx, alt_y, sz),
            client_start=(sx, alt_y, sz - 200.0),
            host_vel=(0.0, 0.0, 1.0),
            client_vel=(0.0, 0.0, 1.0),
            yaw_rate=0.0,
            lead_sec=2.4,
        )
        _wait_until_host_time(cluster, t0 + 0.4)
        for role in cluster.roles:
            cluster.cmd(role, 'hold', enabled=True)
        time.sleep(0.4)

        # ── Phase 1: GAU-12 25mm Catalog & Close Range (200 m) Both Ways ───
        cluster.telemetry_mark('gau12_25mm_catalog_and_close_200m')
        bs_c = cluster.cmd('Client', 'bullet_status')
        gun_c = bs_c.get('gun') or {}
        muzzle_vel = float(gun_c.get('muzzleVelocity') or 1300.0)
        max_ttl = float(gun_c.get('maxTtl') or gun_c.get('nextTtl') or 2.0)
        min_ttl = float(gun_c.get('minTtl') or gun_c.get('nextTtl') or 1.3)
        has_split_he_ap_ttl = (min_ttl < 1.5 and max_ttl > 1.65)

        checks.add('gau12_25mm_catalog_and_close_200m.gau12_stats_verified',
                   1 if (abs(muzzle_vel - 1300.0) < 5.0
                         and int(gun_c.get('ammo') or 0) == 300
                         and '25mm' in str(gun_c.get('nextBullet') or '')) else 0,
                   '==', 1, 'flag', phase='gau12_25mm_catalog_and_close_200m',
                   hint=f'Unexpected GAU-12 gun stats: {gun_c}')

        # 1a: Client -> Host at 200 m
        cluster.cmd('Client', 'aim_at', target=1, distance=200.0, ballisticDrop=True)
        time.sleep(0.4)
        st_b1 = cluster.all_cmd('status')
        h_hp_b1 = int(_player(st_b1['Host'], 1)['aircraft']['hp'])
        c_ammo_b1 = int(_player(st_b1['Client'], 2)['aircraft']['gunAmmo'])
        _fire_burst_rounds(cluster, 'Client', 2, interval=0.18)
        time.sleep(0.7)
        st_a1 = _wait_both(
            cluster,
            lambda st: (
                int(_player(st['Host'], 2)['aircraft']['gunAmmo']) == int(_player(st['Client'], 2)['aircraft']['gunAmmo'])
                and int(_player(st['Host'], 1)['aircraft']['hp']) == int(_player(st['Client'], 1)['aircraft']['hp'])
            ),
            timeout=6.0,
        )
        h_hp_h1 = int(_player(st_a1['Host'], 1)['aircraft']['hp'])
        h_hp_c1 = int(_player(st_a1['Client'], 1)['aircraft']['hp'])
        c_ammo_a1_h = int(_player(st_a1['Host'], 2)['aircraft']['gunAmmo'])
        c_ammo_a1_c = int(_player(st_a1['Client'], 2)['aircraft']['gunAmmo'])

        checks.add('gau12_25mm_catalog_and_close_200m.client_to_host_200m_hit',
                   1 if (h_hp_h1 < h_hp_b1 and h_hp_h1 == h_hp_c1) else 0, '==', 1, 'flag',
                   phase='gau12_25mm_catalog_and_close_200m',
                   hint=f'Client 25mm 200m burst failed to hit/converge (HP {h_hp_b1}->H:{h_hp_h1}/C:{h_hp_c1}).')
        checks.add('gau12_25mm_catalog_and_close_200m.ammo_parity_200m',
                   1 if (c_ammo_a1_h == c_ammo_b1 - 2 and c_ammo_a1_c == c_ammo_a1_h) else 0, '==', 1, 'flag',
                   phase='gau12_25mm_catalog_and_close_200m',
                   hint='25mm gun ammo count diverged at 200 m.')

        # 1b: Host -> Client at 200 m
        cluster.cmd('Host', 'aim_at', target=2, distance=200.0, ballisticDrop=True)
        time.sleep(0.4)
        st_b1h = cluster.all_cmd('status')
        c_hp_b1 = int(_player(st_b1h['Host'], 2)['aircraft']['hp'])
        _fire_burst_rounds(cluster, 'Host', 2, interval=0.18)
        time.sleep(0.7)
        st_a1h = _wait_both(
            cluster,
            lambda st: int(_player(st['Host'], 2)['aircraft']['hp']) == int(_player(st['Client'], 2)['aircraft']['hp']),
            timeout=6.0,
        )
        c_hp_h1 = int(_player(st_a1h['Host'], 2)['aircraft']['hp'])
        c_hp_c1 = int(_player(st_a1h['Client'], 2)['aircraft']['hp'])
        checks.add('gau12_25mm_catalog_and_close_200m.host_to_client_200m_hit',
                   1 if (c_hp_h1 < c_hp_b1 and c_hp_h1 == c_hp_c1) else 0, '==', 1, 'flag',
                   phase='gau12_25mm_catalog_and_close_200m',
                   hint=f'Host 25mm 200m burst failed to hit/converge (HP {c_hp_b1}->H:{c_hp_h1}/C:{c_hp_c1}).')
        phase_summaries['gau12_25mm_catalog_and_close_200m'] = (
            f'GAU12 {muzzle_vel:.0f}m/s TTL={min_ttl:.1f}..{max_ttl:.1f}s | C->H 200m HP {h_hp_b1}->{h_hp_h1}/{h_hp_c1} | '
            f'H->C 200m HP {c_hp_b1}->{c_hp_h1}/{c_hp_c1}'
        )

        # ── Phase 2: Medium Range (650 m) with Gravity Drop Compensation ───
        cluster.telemetry_mark('medium_range_650m_ballistic_drop')
        _respawn_if_needed(cluster, 'Host', 1, hp_threshold=380)
        t_p2 = _start_formation_leg(
            cluster,
            host_start=(sx, alt_y, sz + 650.0),
            client_start=(sx, alt_y, sz),
            host_vel=(0.0, 0.0, 1.0),
            client_vel=(0.0, 0.0, 1.0),
            yaw_rate=0.0,
            lead_sec=2.0,
        )
        _wait_until_host_time(cluster, t_p2 + 0.4)
        for role in cluster.roles:
            cluster.cmd(role, 'hold', enabled=True)
        time.sleep(0.3)

        aim_650 = cluster.cmd('Client', 'aim_at', target=1, distance=650.0, ballisticDrop=True)
        time.sleep(0.4)
        st_b2 = cluster.all_cmd('status')
        h_hp_b2 = int(_player(st_b2['Host'], 1)['aircraft']['hp'])
        _fire_burst_rounds(cluster, 'Client', 3, interval=0.15)
        time.sleep(1.1)
        st_a2 = _wait_both(
            cluster,
            lambda st: (
                int((_player(st['Host'], 1).get('aircraft') or {}).get('hp') or -1)
                == int((_player(st['Client'], 1).get('aircraft') or {}).get('hp') or -2)
                and int(_player(st['Host'], 2)['aircraft']['gunAmmo']) == int(_player(st['Client'], 2)['aircraft']['gunAmmo'])
            ),
            timeout=6.0,
        )
        h_hp_h2 = int((_player(st_a2['Host'], 1).get('aircraft') or {}).get('hp') or 0)
        h_hp_c2 = int((_player(st_a2['Client'], 1).get('aircraft') or {}).get('hp') or 0)
        checks.add('medium_range_650m_ballistic_drop.client_650m_hit_parity',
                   1 if (h_hp_h2 < h_hp_b2 and h_hp_h2 == h_hp_c2) else 0, '==', 1, 'flag',
                   phase='medium_range_650m_ballistic_drop',
                   hint=f'25mm 650m burst (elev={aim_650.get("aimElevationDeg")}deg) failed to hit/converge (HP {h_hp_b2}->H:{h_hp_h2}/C:{h_hp_c2}).')
        phase_summaries['medium_range_650m_ballistic_drop'] = (
            f'650m elev={aim_650.get("aimElevationDeg")}deg -> Host HP {h_hp_b2}->H:{h_hp_h2}/C:{h_hp_c2}'
        )

        # ── Phase 3: Long Range 1,200 m + Extended Range (1,850 m HE/AP or 2,200 m) + Expiry Cleanup ─
        cluster.telemetry_mark('long_range_1200m_and_he_ap_cutoffs')
        _respawn_if_needed(cluster, 'Host', 1, hp_threshold=380)
        _respawn_if_needed(cluster, 'Client', 2, hp_threshold=380)
        t_p3 = _start_formation_leg(
            cluster,
            host_start=(sx, alt_y, sz),
            client_start=(sx, alt_y, sz + 1200.0),
            host_vel=(0.0, 0.0, 1.0),
            client_vel=(0.0, 0.0, 1.0),
            yaw_rate=0.0,
            lead_sec=2.0,
        )
        _wait_until_host_time(cluster, t_p3 + 0.4)
        for role in cluster.roles:
            cluster.cmd(role, 'hold', enabled=True)
        time.sleep(0.3)

        # 3a: 1,200 m long-range hit with ballistic drop compensation
        aim_1200 = cluster.cmd('Host', 'aim_at', target=2, distance=1200.0, ballisticDrop=True)
        time.sleep(0.35)
        st_b3a = cluster.all_cmd('status')
        c_hp_b3a = int(_player(st_b3a['Host'], 2)['aircraft']['hp'])
        _fire_burst_rounds(cluster, 'Host', 6, interval=0.12)
        time.sleep(1.5)
        st_a3a = _wait_both(
            cluster,
            lambda st: (
                int((_player(st['Host'], 2).get('aircraft') or {}).get('hp') or -1)
                == int((_player(st['Client'], 2).get('aircraft') or {}).get('hp') or -2)
            ),
            timeout=6.0,
        )
        c_hp_h3a = int((_player(st_a3a['Host'], 2).get('aircraft') or {}).get('hp') or 0)
        c_hp_c3a = int((_player(st_a3a['Client'], 2).get('aircraft') or {}).get('hp') or 0)
        checks.add('long_range_1200m_and_he_ap_cutoffs.long_range_1200m_hit',
                   1 if (c_hp_h3a < c_hp_b3a and c_hp_h3a == c_hp_c3a) else 0, '==', 1, 'flag',
                   phase='long_range_1200m_and_he_ap_cutoffs',
                   hint=f'25mm 1,200m burst (elev={aim_1200.get("aimElevationDeg")}deg) failed to hit/converge (HP {c_hp_b3a}->H:{c_hp_h3a}/C:{c_hp_c3a}).')

        # 3b: Extended range — 1,850 m HE-cutoff vs AP-hit on vanilla belts, OR 1,750 m extreme-range hit on long-TTL belts!
        _respawn_if_needed(cluster, 'Client', 2, hp_threshold=380)
        ext_dist = 1850.0 if has_split_he_ap_ttl else 1750.0
        t_p3b = _start_formation_leg(
            cluster,
            host_start=(sx, alt_y, sz),
            client_start=(sx, alt_y, sz + ext_dist),
            host_vel=(0.0, 0.0, 1.0),
            client_vel=(0.0, 0.0, 1.0),
            yaw_rate=0.0,
            lead_sec=2.0,
        )
        _wait_until_host_time(cluster, t_p3b + 0.4)
        for role in cluster.roles:
            cluster.cmd(role, 'hold', enabled=True)
        time.sleep(0.3)

        ext_summary = ''
        if has_split_he_ap_ttl:
            # Vanilla Mixed belt: HE TTL=1.3s (~1,690m), AP TTL=1.9s (~2,470m).
            bs_h3 = cluster.cmd('Host', 'bullet_status')
            if 'HE' not in str((bs_h3.get('gun') or {}).get('nextBullet') or ''):
                cluster.cmd('Host', 'aim_at', target=2, distance=2900.0, ballisticDrop=False)
                time.sleep(0.25)
                cluster.cmd('Host', 'gun_once')
                time.sleep(0.25)
            cluster.cmd('Host', 'aim_at', target=2, distance=1850.0, ballisticDrop=True)
            time.sleep(0.3)
            st_b3_he = cluster.all_cmd('status')
            c_hp_b3_he = int(_player(st_b3_he['Host'], 2)['aircraft']['hp'])
            cluster.cmd('Host', 'gun_once')  # 1 HE round -> expires short!
            time.sleep(1.8)
            st_a3_he = cluster.all_cmd('status')
            c_hp_h3_he = int(_player(st_a3_he['Host'], 2)['aircraft']['hp'])
            c_hp_c3_he = int(_player(st_a3_he['Client'], 2)['aircraft']['hp'])
            checks.add('long_range_1200m_and_he_ap_cutoffs.he_expires_short_at_1850m',
                       1 if (c_hp_h3_he == c_hp_b3_he and c_hp_c3_he == c_hp_b3_he) else 0, '==', 1, 'flag',
                       phase='long_range_1200m_and_he_ap_cutoffs',
                       hint=f'25mm HE unexpectedly damaged Client at 1,850m (HP {c_hp_b3_he}->H:{c_hp_h3_he}/C:{c_hp_c3_he})!')

            aim_ext = cluster.cmd('Host', 'aim_at', target=2, distance=1850.0, ballisticDrop=True)
            time.sleep(0.3)
            _fire_burst_rounds(cluster, 'Host', 8, interval=0.10)
            time.sleep(2.1)
            st_a3_ap = _wait_both(
                cluster,
                lambda st: int((_player(st['Host'], 2).get('aircraft') or {}).get('hp') or -1) == int((_player(st['Client'], 2).get('aircraft') or {}).get('hp') or -2),
                timeout=6.0,
            )
            c_hp_h3_ext = int((_player(st_a3_ap['Host'], 2).get('aircraft') or {}).get('hp') or 0)
            c_hp_c3_ext = int((_player(st_a3_ap['Client'], 2).get('aircraft') or {}).get('hp') or 0)
            checks.add('long_range_1200m_and_he_ap_cutoffs.extended_range_hit_parity',
                       1 if (c_hp_h3_ext < c_hp_b3_he and c_hp_h3_ext == c_hp_c3_ext) else 0, '==', 1, 'flag',
                       phase='long_range_1200m_and_he_ap_cutoffs',
                       hint=f'25mm AP (elev={aim_ext.get("aimElevationDeg")}deg) failed to hit at 1,850m (HP {c_hp_b3_he}->H:{c_hp_h3_ext}/C:{c_hp_c3_ext}).')
            ext_summary = f'1850m HE={c_hp_b3_he}->{c_hp_h3_he} (short) AP->{c_hp_h3_ext}/{c_hp_c3_ext}'
        else:
            # Modded long-TTL belt (e.g. Tiny Aircraft Hangar 8.3s): test extreme 1,750 m ballistic drop hit!
            aim_ext = cluster.cmd('Host', 'aim_at', target=2, distance=1750.0, ballisticDrop=True)
            time.sleep(0.35)
            st_b3_ext = cluster.all_cmd('status')
            c_hp_b3_ext = int(_player(st_b3_ext['Host'], 2)['aircraft']['hp'])
            _fire_burst_rounds(cluster, 'Host', 14, interval=0.08)
            time.sleep(2.1)
            st_a3_ext = _wait_both(
                cluster,
                lambda st: int((_player(st['Host'], 2).get('aircraft') or {}).get('hp') or -1) == int((_player(st['Client'], 2).get('aircraft') or {}).get('hp') or -2),
                timeout=6.0,
            )
            c_hp_h3_ext = int((_player(st_a3_ext['Host'], 2).get('aircraft') or {}).get('hp') or 0)
            c_hp_c3_ext = int((_player(st_a3_ext['Client'], 2).get('aircraft') or {}).get('hp') or 0)
            checks.add('long_range_1200m_and_he_ap_cutoffs.extended_range_hit_parity',
                       1 if (c_hp_h3_ext < c_hp_b3_ext and c_hp_h3_ext == c_hp_c3_ext) else 0, '==', 1, 'flag',
                       phase='long_range_1200m_and_he_ap_cutoffs',
                       hint=f'25mm extreme-range 1,750m burst (elev={aim_ext.get("aimElevationDeg")}deg) failed to hit/converge (HP {c_hp_b3_ext}->H:{c_hp_h3_ext}/C:{c_hp_c3_ext}).')
            ext_summary = f'1750m elev={aim_ext.get("aimElevationDeg")}deg HP {c_hp_b3_ext}->{c_hp_h3_ext}/{c_hp_c3_ext}'

        # 3c: Beyond-range / unhit bullet expiry & pool cleanup
        _respawn_if_needed(cluster, 'Client', 2, hp_threshold=380)
        # Fire 3 uncompensated rounds at 5,500 m (drops >100m below target / expires cleanly -> 0 ghost hits, 0 leaked slots)
        t_p3c = _start_formation_leg(
            cluster,
            host_start=(sx, alt_y, sz),
            client_start=(sx, alt_y, sz + 5500.0),
            host_vel=(0.0, 0.0, 1.0),
            client_vel=(0.0, 0.0, 1.0),
            yaw_rate=0.0,
            lead_sec=1.8,
        )
        _wait_until_host_time(cluster, t_p3c + 0.35)
        for role in cluster.roles:
            cluster.cmd(role, 'hold', enabled=True)
        cluster.cmd('Host', 'aim_at', target=2, distance=5500.0, ballisticDrop=False)
        time.sleep(0.3)
        st_b3c = cluster.all_cmd('status')
        c_hp_b3c = int(_player(st_b3c['Host'], 2)['aircraft']['hp'])
        _fire_burst_rounds(cluster, 'Host', 3, interval=0.12)
        leaked_bullets, _ = _wait_bullets_cleared(cluster, timeout=max_ttl + 2.5)
        st_a3c = cluster.all_cmd('status')
        c_hp_h3c = int(_player(st_a3c['Host'], 2)['aircraft']['hp'])
        c_hp_c3c = int(_player(st_a3c['Client'], 2)['aircraft']['hp'])

        checks.add('long_range_1200m_and_he_ap_cutoffs.beyond_range_zero_ghost_hits',
                   1 if (c_hp_h3c == c_hp_b3c and c_hp_c3c == c_hp_b3c) else 0, '==', 1, 'flag',
                   phase='long_range_1200m_and_he_ap_cutoffs',
                   hint='25mm rounds caused ghost hits at 5,500 m uncompensated range!')
        checks.add('long_range_1200m_and_he_ap_cutoffs.expired_bullets_cleaned_up',
                   leaked_bullets, '==', 0, 'bullets',
                   phase='long_range_1200m_and_he_ap_cutoffs',
                   hint=f'Expired 25mm bullets remained active after {max_ttl:.1f}s lifespan timeout.')
        phase_summaries['long_range_1200m_and_he_ap_cutoffs'] = (
            f'1200m HP {c_hp_b3a}->{c_hp_h3a}/{c_hp_c3a} | {ext_summary} | 5500m 0 hits, {leaked_bullets} leaked'
        )

        # ── Phase 4: High-Speed 180 m/s Moving Target Velocity Inheritance ─
        cluster.telemetry_mark('moving_target_180ms_vel_inheritance')
        _respawn_if_needed(cluster, 'Host', 1, hp_threshold=380)
        _respawn_if_needed(cluster, 'Client', 2, hp_threshold=380)
        st_p4_ready = cluster.all_cmd('status')
        h_p4_ready = bool((_player(st_p4_ready['Host'], 1) or {}).get('alive') and (_player(st_p4_ready['Host'], 1) or {}).get('aircraft'))
        c_p4_ready = bool((_player(st_p4_ready['Client'], 2) or {}).get('alive') and (_player(st_p4_ready['Client'], 2) or {}).get('aircraft'))

        if not (h_p4_ready and c_p4_ready):
            time.sleep(3.0)
            checks.add('moving_target_180ms_vel_inheritance.moving_hit_and_parity', 0, '==', 1, 'flag',
                       phase='moving_target_180ms_vel_inheritance',
                       hint=f'Respawn soft-locked before 180 m/s phase (hostReady={h_p4_ready}, clientReady={c_p4_ready}).')
            checks.add('moving_target_180ms_vel_inheritance.moving_burst_ammo_parity', 0, '==', 1, 'flag',
                       phase='moving_target_180ms_vel_inheritance',
                       hint=f'Respawn soft-locked before 180 m/s phase (hostReady={h_p4_ready}, clientReady={c_p4_ready}).')
            phase_summaries['moving_target_180ms_vel_inheritance'] = (
                f'BLOCKED by respawn soft-lock (hostReady={h_p4_ready}, clientReady={c_p4_ready})'
            )
        else:
            # First align Client's belly-mounted GAU-12 gun bore dead-on at Host 300 m ahead,
            # then accelerate BOTH jets simultaneously to 180 m/s keeping Client's bore aim!
            t_p4_align = _start_formation_leg(
                cluster,
                host_start=(sx, alt_y, sz + 300.0),
                client_start=(sx, alt_y, sz),
                host_vel=(0.0, 0.0, 1.0),
                client_vel=(0.0, 0.0, 1.0),
                yaw_rate=0.0,
                lead_sec=1.8,
            )
            _wait_until_host_time(cluster, t_p4_align + 0.35)
            for role in cluster.roles:
                cluster.cmd(role, 'hold', enabled=True)
            cluster.cmd('Client', 'aim_at', target=1, distance=300.0, ballisticDrop=True)
            time.sleep(0.3)
            st_aligned = cluster.all_cmd('status')
            h_pos4 = [float(v) for v in _player(st_aligned['Host'], 1)['aircraft']['absolutePosition']]
            c_pos4 = [float(v) for v in _player(st_aligned['Client'], 2)['aircraft']['absolutePosition']]
            launch_ht4 = float(st_aligned['Host'].get('hostTime') or 0.0) + 1.6
            cluster.cmd('Host', 'test_motion', enabled=True, absoluteStart=h_pos4,
                        velocity=[0.0, 0.0, 180.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=launch_ht4)
            cluster.cmd('Client', 'test_motion', enabled=True, absoluteStart=c_pos4,
                        velocity=[0.0, 0.0, 180.0], yawDegreesPerSecond=0.0, alignForward=False, startHostTime=launch_ht4)
            _wait_until_host_time(cluster, launch_ht4 + 0.7)
            st_b4 = cluster.all_cmd('status')
            h_hp_b4 = int(_player(st_b4['Host'], 1)['aircraft']['hp'])
            c_ammo_b4 = int(_player(st_b4['Client'], 2)['aircraft']['gunAmmo'])

            # Client fires a 25mm burst at 180 m/s forward airspeed toward moving Host 300 m ahead!
            cluster.cmd('Client', 'gun', seconds=0.26)
            _wait_until_host_time(cluster, launch_ht4 + 2.0)
            for role in cluster.roles:
                try:
                    cluster.cmd(role, 'test_motion', enabled=False)
                except Exception:
                    pass
            st_a4 = _wait_both(
                cluster,
                lambda st: (
                    bool(_player(st['Host'], 1).get('alive')) == bool(_player(st['Client'], 1).get('alive'))
                    and (
                        (not _player(st['Host'], 1).get('alive'))
                        or int((_player(st['Host'], 1).get('aircraft') or {}).get('hp') or -1)
                           == int((_player(st['Client'], 1).get('aircraft') or {}).get('hp') or -2)
                    )
                    and int(_player(st['Host'], 2)['aircraft']['gunAmmo']) == int(_player(st['Client'], 2)['aircraft']['gunAmmo'])
                ),
                timeout=6.0,
            )
            h_alive_h4 = bool(_player(st_a4['Host'], 1).get('alive'))
            h_alive_c4 = bool(_player(st_a4['Client'], 1).get('alive'))
            h_hp_h4 = int((_player(st_a4['Host'], 1).get('aircraft') or {}).get('hp') or 0) if h_alive_h4 else 0
            h_hp_c4 = int((_player(st_a4['Client'], 1).get('aircraft') or {}).get('hp') or 0) if h_alive_c4 else 0
            c_ammo_a4_h = int(_player(st_a4['Host'], 2)['aircraft']['gunAmmo'])
            c_ammo_a4_c = int(_player(st_a4['Client'], 2)['aircraft']['gunAmmo'])

            checks.add('moving_target_180ms_vel_inheritance.moving_hit_and_parity',
                       1 if (h_alive_h4 == h_alive_c4 and h_hp_h4 < h_hp_b4 and h_hp_h4 == h_hp_c4) else 0, '==', 1, 'flag',
                       phase='moving_target_180ms_vel_inheritance',
                       hint=f'25mm burst while flying 180 m/s failed to hit moving target (alive H:{h_alive_h4}/C:{h_alive_c4}, HP {h_hp_b4}->H:{h_hp_h4}/C:{h_hp_c4}, ammo {c_ammo_b4}->{c_ammo_a4_h}/{c_ammo_a4_c}).')
            checks.add('moving_target_180ms_vel_inheritance.moving_burst_ammo_parity',
                       1 if (c_ammo_a4_h < c_ammo_b4 and c_ammo_a4_h == c_ammo_a4_c) else 0, '==', 1, 'flag',
                       phase='moving_target_180ms_vel_inheritance',
                       hint='Ammo count diverged after 180 m/s moving burst.')
            phase_summaries['moving_target_180ms_vel_inheritance'] = (
                f'180m/s trail 300m: Host HP {h_hp_b4}->H:{h_hp_h4}/C:{h_hp_c4}, Client ammo {c_ammo_b4}->{c_ammo_a4_h}/{c_ammo_a4_c}'
            )

        # ── Phase 5: High-G Turning Sustained Burst Under 160 ms WAN / 4% Loss ─
        cluster.telemetry_mark('high_g_sustained_burst_160ms_wan')
        _respawn_if_needed(cluster, 'Host', 1, hp_threshold=380)
        st_p5_ready = cluster.all_cmd('status')
        h_p5_ready = bool((_player(st_p5_ready['Host'], 1) or {}).get('alive') and (_player(st_p5_ready['Host'], 1) or {}).get('aircraft'))
        cluster.set_network(delay_ms=80, jitter_ms=20, loss=0.04, duplicate=0.02)
        time.sleep(0.5)
        if h_p5_ready:
            t_p5 = _start_formation_leg(
                cluster,
                host_start=(sx, alt_y, sz),
                client_start=(sx + 60.0, alt_y, sz),
                host_vel=(0.0, 0.0, 150.0),
                client_vel=(0.0, 0.0, 150.0),
                yaw_rate=12.0,
                lead_sec=2.4,
            )
        else:
            st_now5 = cluster.cmd('Host', 'status')
            t_p5 = float(st_now5.get('hostTime') or 0.0) + 1.8
            cluster.cmd('Client', 'test_motion', enabled=True, absoluteStart=[sx + 60.0, alt_y, sz],
                        velocity=[0.0, 0.0, 150.0], yawDegreesPerSecond=12.0, alignForward=True, startHostTime=t_p5)
        _wait_until_host_time(cluster, t_p5 + 0.8)
        st_b5 = cluster.all_cmd('status')
        c_ammo_b5 = int(_player(st_b5['Client'], 2)['aircraft']['gunAmmo'])
        cluster.cmd('Client', 'gun', seconds=0.55)
        _wait_until_host_time(cluster, t_p5 + 2.4)
        cluster.set_network()
        for role in cluster.roles:
            try:
                cluster.cmd(role, 'test_motion', enabled=False)
            except Exception:
                pass

        st_a5 = _wait_both(
            cluster,
            lambda st: int(_player(st['Host'], 2)['aircraft']['gunAmmo']) == int(_player(st['Client'], 2)['aircraft']['gunAmmo']),
            timeout=8.0,
        )
        leaked_end, _ = _wait_bullets_cleared(cluster, timeout=max_ttl + 2.5)
        c_ammo_a5_h = int(_player(st_a5['Host'], 2)['aircraft']['gunAmmo'])
        c_ammo_a5_c = int(_player(st_a5['Client'], 2)['aircraft']['gunAmmo'])
        rounds_fired = c_ammo_b5 - c_ammo_a5_h

        checks.add('high_g_sustained_burst_160ms_wan.wan_turn_burst_accepted',
                   rounds_fired, '>=', 8, 'rounds',
                   phase='high_g_sustained_burst_160ms_wan',
                   hint='High-G 12 deg/s sustained 25mm burst under 160ms WAN had too many rounds rejected by Host!')
        checks.add('high_g_sustained_burst_160ms_wan.wan_burst_ammo_parity',
                   abs(c_ammo_a5_h - c_ammo_a5_c), '==', 0, 'rounds',
                   phase='high_g_sustained_burst_160ms_wan',
                   hint='Host and Client disagreed on remaining 25mm ammo after WAN sustained burst.')
        checks.add('high_g_sustained_burst_160ms_wan.zero_leaked_bullets',
                   leaked_end, '==', 0, 'bullets',
                   phase='high_g_sustained_burst_160ms_wan',
                   hint=f'Pooled Bullet2 slots remained active after {max_ttl:.1f}s WAN sustained burst expired.')
        phase_summaries['high_g_sustained_burst_160ms_wan'] = (
            f'160ms/4% loss + 12deg/s turn: {rounds_fired} rounds accepted (ammo H={c_ammo_a5_h}/C={c_ammo_a5_c}), leaked={leaked_end}'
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
               hint='Host P95 frame time degraded critically during gun_ballistics_and_range.')
    checks.add('global.client_dt_p95', gc['dt_ms']['p95'] or 0, '<=', 55.0, 'ms', phase='global', peer='Client',
               hint='Client P95 frame time degraded critically during gun_ballistics_and_range.')
    checks.add('global.dropped_reliable',
               int(gh.get('dropped_reliable_delta') or 0) + int(gc.get('dropped_reliable_delta') or 0),
               '==', 0, 'packets', phase='global',
               hint='Reliable packets were dropped during 25mm gun ballistics test.')

    return dict(
        checks=checks,
        metrics=dict(
            phase_summaries=phase_summaries,
            global_health=dict(host=gh, client=gc),
            phases={},
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
