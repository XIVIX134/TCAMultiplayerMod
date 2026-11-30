"""Scenario #1: formation_sync — Two real aircraft flying side-by-side in tight 30m formation.

Exercises six progressive positioning & nose-to-nose sync stress phases across 2+ real headless game instances:
  1. straight_cruise_clean       : 150 m/s level 30.0m wingtip formation, 0% loss, 0ms delay (checks nose-to-nose lock!)
  2. coordinated_turn_clean      : +4 deg/s sweeping right turn preserving exact 30.0m wingtip separation
  2b. sharp_break_reversal_clean : Abrupt +4 -> -12 deg/s (~3.2G) left break-turn reversal (anti-overshoot / curvature stress)
  3. origin_shift_crossing       : 160 m/s formation crossing the native FloatingOrigin threshold organically
  4. wan_jitter_loss             : 160 m/s formation under 180ms RTT (90ms/way), +-25ms jitter, 5% loss, 2% dup
  5. blackout_recovery           : 3s complete UDP blackout mid-flight followed by 5s link recovery & convergence
"""
import math
import time
from agent_suite.framework import (
    CheckRegistry,
    abs_summary_stats,
    decompose_offset,
    quat_angle_deg,
    summary_stats,
    vec_dist,
    vec_sub,
)

FORMATION_GAP_M = 30.0
ALTITUDE_M = 1500.0


def _aircraft_by_peer(sample):
    return {a['peer']: a for a in (sample.get('aircraft') or [])}


def _nearest_by_host_time(samples, target_ht, max_dt=0.06):
    best = None
    best_dt = max_dt
    for s in samples:
        dt = abs(s['hostTime'] - target_ht)
        if dt <= best_dt:
            best_dt = dt
            best = s
    return best, best_dt


def _analyze_same_frame_formation(samples, local_peer, remote_peer, expected_lateral_sign):
    """Measure formation separation as rendered in ONE game instance on the exact same Unity frame."""
    totals, lat_errs, lats, alongs, verts = [], [], [], [], []
    worst = None
    for s in samples:
        ac = _aircraft_by_peer(s)
        me = ac.get(local_peer)
        other = ac.get(remote_peer)
        if not me or not other:
            continue
        delta = vec_sub(other['worldPos'], me['worldPos'])
        along, cross, vert = decompose_offset(delta, me['vel'], me['rot'])
        total = math.sqrt(along * along + cross * cross + vert * vert)
        lat_err = cross - (expected_lateral_sign * FORMATION_GAP_M)
        totals.append(total)
        lats.append(cross)
        lat_errs.append(lat_err)
        alongs.append(along)
        verts.append(vert)
        if worst is None or abs(lat_err) > worst['abs_lat_err']:
            worst = dict(
                abs_lat_err=round(abs(lat_err), 3),
                t=s['t'],
                hostTime=s['hostTime'],
                sep_total_m=round(total, 3),
                sep_lateral_m=round(cross, 3),
                sep_along_m=round(along, 3),
                sep_vertical_m=round(vert, 3),
                local_worldPos=[round(x, 2) for x in me['worldPos']],
                remote_worldPos=[round(x, 2) for x in other['worldPos']],
                interp=other.get('interp'),
            )
    return dict(
        sample_count=len(totals),
        total_sep_m=summary_stats(totals),
        lateral_sep_m=summary_stats(lats),
        lateral_err_m=abs_summary_stats(lat_errs),
        along_track_sep_m=summary_stats(alongs),
        along_track_abs_m=abs_summary_stats(alongs),
        vertical_sep_m=abs_summary_stats(verts),
        worst_lateral_sample=worst,
    )


def _analyze_world_coordinate_error(owner_samples, viewer_samples, owner_peer):
    """Compare Owner's TRUE world coordinates against Viewer's rendered replica at matching hostTime."""
    total_errs, xtrack_errs, alt_errs, along_vals, rot_errs, body_errs, owner_track_errs = [], [], [], [], [], [], []
    interp_modes = {}
    clock_rates, leads_ms, extraps_ms = [], [], []
    dropped_max = 0
    worst = None

    # Sort viewer samples by hostTime for quick scanning.
    viewer_sorted = sorted(viewer_samples, key=lambda s: s['hostTime'])
    v_idx = 0
    v_len = len(viewer_sorted)

    for osamp in owner_samples:
        o_ac = _aircraft_by_peer(osamp).get(owner_peer)
        if not o_ac:
            continue
        if o_ac.get('expectedWorldPos'):
            owner_track_errs.append(vec_dist(o_ac['worldPos'], o_ac['expectedWorldPos']))

        ht = osamp['hostTime']
        while v_idx + 1 < v_len and abs(viewer_sorted[v_idx + 1]['hostTime'] - ht) <= abs(viewer_sorted[v_idx]['hostTime'] - ht):
            v_idx += 1
        if v_idx >= v_len:
            continue
        vsamp = viewer_sorted[v_idx]
        ht_dt = abs(vsamp['hostTime'] - ht)
        if ht_dt > 0.045:
            continue

        v_ac = _aircraft_by_peer(vsamp).get(owner_peer)
        if not v_ac:
            continue

        # Compensate tiny residual hostTime match offset (<45ms) linearly on owner's velocity
        dt_signed = vsamp['hostTime'] - ht
        o_vel = o_ac['vel']
        o_pos_at_v = (
            o_ac['worldPos'][0] + o_vel[0] * dt_signed,
            o_ac['worldPos'][1] + o_vel[1] * dt_signed,
            o_ac['worldPos'][2] + o_vel[2] * dt_signed,
        )
        delta = vec_sub(v_ac['worldPos'], o_pos_at_v)
        along, cross, vert = decompose_offset(delta, o_vel, o_ac['rot'])
        err_3d = math.sqrt(along * along + cross * cross + vert * vert)
        rot_err = quat_angle_deg(v_ac['rot'], o_ac['rot'])
        body_err = vec_dist(v_ac['worldPos'], v_ac['bodyWorldPos'])

        total_errs.append(err_3d)
        xtrack_errs.append(abs(cross))
        alt_errs.append(abs(vert))
        along_vals.append(along)
        rot_errs.append(rot_err)
        body_errs.append(body_err)

        interp = v_ac.get('interp') or {}
        if interp:
            mode = interp.get('mode', 'Unknown')
            interp_modes[mode] = interp_modes.get(mode, 0) + 1
            if interp.get('rate') is not None:
                clock_rates.append(float(interp['rate']))
            if interp.get('lead') is not None:
                leads_ms.append(float(interp['lead']) * 1000.0)
            if interp.get('extrap') is not None:
                extraps_ms.append(float(interp['extrap']) * 1000.0)
            dropped_max = max(dropped_max, int(interp.get('dropped') or 0))

        off_axis = math.hypot(cross, vert)
        if worst is None or off_axis > worst['off_axis_err_m']:
            worst = dict(
                off_axis_err_m=round(off_axis, 3),
                t_viewer=vsamp['t'],
                hostTime=round(vsamp['hostTime'], 4),
                cross_track_m=round(cross, 3),
                altitude_err_m=round(vert, 3),
                along_track_m=round(along, 3),
                total_3d_err_m=round(err_3d, 3),
                rot_err_deg=round(rot_err, 2),
                owner_worldPos=[round(x, 2) for x in o_pos_at_v],
                viewer_worldPos=[round(x, 2) for x in v_ac['worldPos']],
                owner_origin=[round(x, 1) for x in osamp['originService']],
                viewer_origin=[round(x, 1) for x in vsamp['originService']],
                interp=interp,
            )

    mode_total = sum(interp_modes.values()) or 1
    mode_pct = {k: round(100.0 * v / mode_total, 1) for k, v in sorted(interp_modes.items())}
    return dict(
        matched_samples=len(total_errs),
        cross_track_err_m=summary_stats(xtrack_errs),
        altitude_err_m=summary_stats(alt_errs),
        along_track_m=summary_stats(along_vals),
        total_3d_err_m=summary_stats(total_errs),
        rotation_err_deg=summary_stats(rot_errs),
        transform_vs_body_err_m=summary_stats(body_errs),
        owner_analytic_track_err_m=summary_stats(owner_track_errs),
        interpolation=dict(
            mode_pct=mode_pct,
            clock_rate=summary_stats(clock_rates, 4),
            lead_ms=summary_stats(leads_ms, 1),
            extrap_ms=summary_stats(extraps_ms, 1),
            dropped_out_of_order_max=dropped_max,
        ),
        worst_off_axis_sample=worst,
    )


def _max_replica_continuity_jump(viewer_samples, remote_peer):
    """Detect sudden 1-step teleport jumps beyond expected velocity * dt."""
    prev = None
    max_jump = 0.0
    worst = None
    for s in viewer_samples:
        ac = _aircraft_by_peer(s).get(remote_peer)
        if not ac:
            prev = None
            continue
        if prev is not None:
            dt = s['fixedTime'] - prev['fixedTime']
            if 0.005 < dt < 0.25:
                p0 = prev['ac']['worldPos']
                v0 = prev['ac']['vel']
                predicted = (p0[0] + v0[0] * dt, p0[1] + v0[1] * dt, p0[2] + v0[2] * dt)
                jump = vec_dist(ac['worldPos'], predicted)
                if jump > max_jump:
                    max_jump = jump
                    worst = dict(
                        jump_m=round(jump, 3),
                        dt=round(dt, 4),
                        t=s['t'],
                        hostTime=s['hostTime'],
                        prev_origin=[round(x, 1) for x in prev['originService']],
                        cur_origin=[round(x, 1) for x in s['originService']],
                        prev_pos=[round(x, 2) for x in p0],
                        cur_pos=[round(x, 2) for x in ac['worldPos']],
                        interp=ac.get('interp'),
                    )
        prev = dict(fixedTime=s['fixedTime'], originService=s['originService'], ac=ac)
    return round(max_jump, 3), worst


def _origin_stats(samples):
    if not samples:
        return dict(shifts=0, max_service_vs_native_m=0.0)
    shifts = samples[-1]['originShiftCount'] - samples[0]['originShiftCount']
    drifts = [vec_dist(s['originService'], s['nativeOrigin']) for s in samples]
    return dict(
        shifts=shifts,
        max_service_vs_native_m=round(max(drifts), 4) if drifts else 0.0,
        start_origin=[round(x, 1) for x in samples[0]['originService']],
        end_origin=[round(x, 1) for x in samples[-1]['originService']],
    )


def _health_stats(samples):
    if not samples:
        return {}
    dts = [s['dtMs'] for s in samples]
    radars = [s['health']['activeRadars'] for s in samples]
    craters = [s['health']['activeCraters'] for s in samples]
    rtts = [s['health']['rttMs'] for s in samples if s['health']['rttMs'] > 0]
    in_k = [s['health']['inKbps'] for s in samples]
    out_k = [s['health']['outKbps'] for s in samples]
    return dict(
        dt_ms=summary_stats(dts, 2),
        active_radars_min=min(radars),
        active_radars_max=max(radars),
        active_craters_max=max(craters),
        rtt_ms=summary_stats(rtts, 2),
        in_kbps_p95=round(summary_stats(in_k, 2)['p95'] or 0, 2),
        out_kbps_p95=round(summary_stats(out_k, 2)['p95'] or 0, 2),
        retransmits_delta=samples[-1]['health']['retransmits'] - samples[0]['health']['retransmits'],
        dropped_reliable_delta=samples[-1]['health']['droppedReliable'] - samples[0]['health']['droppedReliable'],
        managed_mb_start=samples[0]['health']['managedMb'],
        managed_mb_end=samples[-1]['health']['managedMb'],
        fault_count_end=samples[-1]['health']['faultCount'],
    )


def _analytic_pos(start, vel, yaw_deg_s, elapsed):
    """Exact analytic mirror of RuntimeProbe.ControlledMotionAt."""
    omega = math.radians(yaw_deg_s)
    if abs(omega) < 1e-9:
        return (
            start[0] + vel[0] * elapsed,
            start[1] + vel[1] * elapsed,
            start[2] + vel[2] * elapsed,
        )
    ang = omega * elapsed
    sin_a, cos_a = math.sin(ang), math.cos(ang)
    return (
        start[0] + (vel[0] * sin_a + vel[2] * (1.0 - cos_a)) / omega,
        start[1] + vel[1] * elapsed,
        start[2] + (vel[2] * sin_a - vel[0] * (1.0 - cos_a)) / omega,
    )


def _start_formation_leg(cluster, host_start, client_start, host_vel, client_vel, yaw_rate=0.0, lead_sec=0.55, observer_start=None):
    host_status = cluster.cmd('Host', 'agent_telemetry', op='status')
    launch_ht = float(host_status['hostTime']) + lead_sec
    cluster.cmd(
        'Host', 'test_motion', enabled=True,
        absoluteStart=list(host_start), velocity=list(host_vel),
        yawDegreesPerSecond=yaw_rate, alignForward=True, startHostTime=launch_ht,
    )
    cluster.cmd(
        'Client', 'test_motion', enabled=True,
        absoluteStart=list(client_start), velocity=list(client_vel),
        yawDegreesPerSecond=yaw_rate, alignForward=True, startHostTime=launch_ht,
    )
    if 'Observer' in cluster.roles and observer_start is not None:
        cluster.cmd(
            'Observer', 'test_motion', enabled=True,
            absoluteStart=list(observer_start), velocity=list(host_vel),
            yawDegreesPerSecond=yaw_rate, alignForward=True, startHostTime=launch_ht,
        )
    return launch_ht


def _wait_until_host_time(cluster, target_ht, timeout=30):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        st = cluster.cmd('Host', 'agent_telemetry', op='status')
        if float(st['hostTime']) >= target_ht:
            return float(st['hostTime'])
        time.sleep(0.1)
    raise TimeoutError(f'Host clock did not reach {target_ht}')


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    # Spawn both aircraft from the same airfield so initial placement is ~20m apart
    # (never triggering host anti-teleport PoseTravelAllowed rejections).
    flight = cluster.start_dogfight_flight(
        aircraft='AV8B', loadout='Air Superiority', spawn=0, airfield='ToramaruAirfield',
    )

    # Start 20 Hz continuous synchronized telemetry across all peers.
    init_status = cluster.telemetry_start(interval_ms=50, phase='warmup', capacity=8000)
    origin_threshold = float(init_status['Host'].get('originThreshold') or 1000.0)
    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        # Symmetrical chase camera centered between Host (left, slot 0) and Client (right, slot 1).
        cluster.cmd(
            'Host', 'video_capture', op='start', width=640, height=360, fps=20,
            slotOffsetRight=FORMATION_GAP_M * 0.5, backDist=68.0, upDist=21.0, lookAhead=6.0, fov=50.0,
        )
        cluster.cmd(
            'Client', 'video_capture', op='start', width=640, height=360, fps=20,
            slotOffsetRight=-FORMATION_GAP_M * 0.5, backDist=68.0, upDist=21.0, lookAhead=6.0, fov=50.0,
        )
    host_ac = next(p['aircraft'] for p in flight['Host']['players'] if p['peer'] == 1)
    spawn_x, spawn_y, spawn_z = [float(v) for v in host_ac['absolutePosition']]
    # Stay only ~250m above the spawn altitude so formation entry never violates PoseTravelAllowed.
    cruise_y = spawn_y + 250.0

    phase_windows = {}

    try:
        # ── Phase 0: Stage Both Aircraft Into Exact 30m Formation Before Launching ─
        # Hold briefly at the formation start point so initial runway-slot offsets
        # settle cleanly through Host's PoseTravelAllowed & InterpolationBuffer before Phase 1.
        cluster.set_network()
        v_cruise = 150.0
        p1_dur = 6.5
        launch_1 = _start_formation_leg(
            cluster,
            host_start=(spawn_x, cruise_y, spawn_z),
            client_start=(spawn_x + FORMATION_GAP_M, cruise_y, spawn_z),
            host_vel=(0.0, 0.0, v_cruise),
            client_vel=(0.0, 0.0, v_cruise),
            yaw_rate=0.0,
            lead_sec=3.0,
            observer_start=(spawn_x - FORMATION_GAP_M, cruise_y, spawn_z),
        )
        # ── Phase 1: Straight Level 30m Wingtip Formation (Clean LAN) ───────
        _wait_until_host_time(cluster, launch_1 + 1.5)
        cluster.telemetry_mark('straight_cruise_clean')
        t1_start = launch_1 + 1.6
        _wait_until_host_time(cluster, launch_1 + p1_dur)
        t1_end = launch_1 + p1_dur - 0.1
        phase_windows['straight_cruise_clean'] = (t1_start, t1_end)

        # ── Phase 2: Coordinated Sweeping Turn (True 30.0m Arc Preservation) ─
        # Chain directly from Phase 1's exact analytic endpoint (zero large teleport).
        p1_end_z = spawn_z + v_cruise * p1_dur
        yaw_deg_s = 4.0
        omega = math.radians(yaw_deg_s)
        v_outer = 150.0
        r_outer = v_outer / omega
        v_inner = omega * (r_outer - FORMATION_GAP_M)
        p2_dur = 7.5
        cluster.telemetry_mark('turn_setup')
        launch_2 = _start_formation_leg(
            cluster,
            host_start=(spawn_x, cruise_y, p1_end_z),
            client_start=(spawn_x + FORMATION_GAP_M, cruise_y, p1_end_z),
            host_vel=(0.0, 0.0, v_outer),
            client_vel=(0.0, 0.0, v_inner),
            yaw_rate=yaw_deg_s,
            observer_start=(spawn_x - FORMATION_GAP_M, cruise_y, p1_end_z),
        )
        _wait_until_host_time(cluster, launch_2 + 1.5)
        cluster.telemetry_mark('coordinated_turn_clean')
        t2_start = launch_2 + 1.6
        _wait_until_host_time(cluster, launch_2 + p2_dur)
        t2_end = launch_2 + p2_dur - 0.1
        phase_windows['coordinated_turn_clean'] = (t2_start, t2_end)

        # ── Phase 2b: Sharp Break-Turn Reversal (+4 -> -12 deg/s, ~3.2G Left) ─
        # Immediately reverses curvature sign while maintaining exact 30.0m wingtip gap
        # (Host becomes inner wingman, Client becomes outer wingman) to stress anti-overshoot & curvature sync.
        p2_host_end = _analytic_pos((spawn_x, cruise_y, p1_end_z), (0.0, 0.0, v_outer), yaw_deg_s, p2_dur)
        p2_client_end = _analytic_pos((spawn_x + FORMATION_GAP_M, cruise_y, p1_end_z), (0.0, 0.0, v_inner), yaw_deg_s, p2_dur)
        p2_obs_end = _analytic_pos((spawn_x - FORMATION_GAP_M, cruise_y, p1_end_z), (0.0, 0.0, omega * (r_outer + FORMATION_GAP_M)), yaw_deg_s, p2_dur)
        angle_p2 = omega * p2_dur
        sin_p2, cos_p2 = math.sin(angle_p2), math.cos(angle_p2)

        rev_yaw_deg_s = -12.0
        omega_rev = abs(math.radians(rev_yaw_deg_s))
        v_mid_rev = 150.0
        r_mid_rev = v_mid_rev / omega_rev
        v_host_rev = omega_rev * (r_mid_rev - FORMATION_GAP_M * 0.5)
        v_client_rev = omega_rev * (r_mid_rev + FORMATION_GAP_M * 0.5)
        v_obs_rev = omega_rev * (r_mid_rev - FORMATION_GAP_M * 1.5)
        host_vel_rev = (v_host_rev * sin_p2, 0.0, v_host_rev * cos_p2)
        client_vel_rev = (v_client_rev * sin_p2, 0.0, v_client_rev * cos_p2)
        obs_vel_rev = (v_obs_rev * sin_p2, 0.0, v_obs_rev * cos_p2)
        p2b_dur = 5.5

        cluster.telemetry_mark('break_reversal_setup')
        launch_2b = _start_formation_leg(
            cluster,
            host_start=p2_host_end,
            client_start=p2_client_end,
            host_vel=host_vel_rev,
            client_vel=client_vel_rev,
            yaw_rate=rev_yaw_deg_s,
            observer_start=p2_obs_end,
        )
        _wait_until_host_time(cluster, launch_2b + 1.0)
        cluster.telemetry_mark('sharp_break_reversal_clean')
        t2b_start = launch_2b + 1.1
        _wait_until_host_time(cluster, launch_2b + p2b_dur)
        t2b_end = launch_2b + p2b_dur - 0.1
        phase_windows['sharp_break_reversal_clean'] = (t2b_start, t2b_end)

        # ── Phases 3, 4 & 5: One Seamless Straight Leg Through Origin Shifts, WAN Chaos & Blackout ─
        p2b_host_end = _analytic_pos(p2_host_end, host_vel_rev, rev_yaw_deg_s, p2b_dur)
        p2b_client_end = _analytic_pos(p2_client_end, client_vel_rev, rev_yaw_deg_s, p2b_dur)
        p2b_obs_end = _analytic_pos(p2_obs_end, obs_vel_rev, rev_yaw_deg_s, p2b_dur)
        angle_after = angle_p2 + math.radians(rev_yaw_deg_s) * p2b_dur
        sin_a, cos_a = math.sin(angle_after), math.cos(angle_after)
        leg3_speed = 160.0
        leg3_vel = (leg3_speed * sin_a, 0.0, leg3_speed * cos_a)

        cluster.telemetry_mark('origin_setup')
        launch_3 = _start_formation_leg(
            cluster,
            host_start=p2b_host_end,
            client_start=p2b_client_end,
            host_vel=leg3_vel,
            client_vel=leg3_vel,
            yaw_rate=0.0,
            observer_start=p2b_obs_end,
        )
        # Phase 3: Clean straight cruise long enough (>1,280m) to organically cross FloatingOrigin threshold (>=1 shift).
        _wait_until_host_time(cluster, launch_3 + 1.2)
        cluster.telemetry_mark('origin_shift_crossing')
        t3_start = launch_3 + 1.3
        origin_flight_sec = max(8.0, (origin_threshold / leg3_speed) + 2.0)
        _wait_until_host_time(cluster, launch_3 + 1.3 + origin_flight_sec)
        t3_end = launch_3 + 1.2 + origin_flight_sec
        phase_windows['origin_shift_crossing'] = (t3_start, t3_end)

        # Phase 4: WAN Latency + Jitter + 5% Packet Loss + 2% Duplication on the SAME seamless flight leg.
        cluster.set_network(delay_ms=90, jitter_ms=25, loss=0.05, duplicate=0.02)
        wan_settle_ht = float(cluster.cmd('Host', 'agent_telemetry', op='status')['hostTime'])
        _wait_until_host_time(cluster, wan_settle_ht + 1.5)
        cluster.telemetry_mark('wan_jitter_loss')
        t4_start = wan_settle_ht + 1.6
        _wait_until_host_time(cluster, wan_settle_ht + 9.0)
        t4_end = wan_settle_ht + 8.9
        phase_windows['wan_jitter_loss'] = (t4_start, t4_end)

        # Phase 5: 3-Second Total UDP Blackout & Convergence Recovery on the SAME seamless flight leg.
        cluster.telemetry_mark('blackout_outage')
        blackout_ht = float(cluster.cmd('Host', 'agent_telemetry', op='status')['hostTime'])
        cluster.set_network(loss=1.0)
        time.sleep(3.0)
        cluster.set_network()
        heal_ht = float(cluster.cmd('Host', 'agent_telemetry', op='status')['hostTime'])
        cluster.telemetry_mark('blackout_recovery')
        _wait_until_host_time(cluster, heal_ht + 5.0)
        phase_windows['blackout_recovery'] = (heal_ht + 2.0, heal_ht + 4.8)
        blackout_window = (blackout_ht, heal_ht)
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

    # ── Compute Detailed Per-Phase Metrics & Agentic Checks ─────────────────
    phase_metrics = {}
    for pname, (t_lo, t_hi) in phase_windows.items():
        h_s = [s for s in host_all if t_lo <= s['hostTime'] <= t_hi]
        c_s = [s for s in client_all if t_lo <= s['hostTime'] <= t_hi]

        host_form = _analyze_same_frame_formation(h_s, local_peer=1, remote_peer=2, expected_lateral_sign=+1.0)
        client_form = _analyze_same_frame_formation(c_s, local_peer=2, remote_peer=1, expected_lateral_sign=-1.0)
        client_viewing_host = _analyze_world_coordinate_error(h_s, c_s, owner_peer=1)
        host_viewing_client = _analyze_world_coordinate_error(c_s, h_s, owner_peer=2)
        h_jump, h_jump_ev = _max_replica_continuity_jump(h_s, remote_peer=2)
        c_jump, c_jump_ev = _max_replica_continuity_jump(c_s, remote_peer=1)

        # Formation separation asymmetry between Host's screen and Client's screen.
        asym_vals = []
        for hs in h_s:
            cs, _ = _nearest_by_host_time(c_s, hs['hostTime'], max_dt=0.05)
            if not cs:
                continue
            hac = _aircraft_by_peer(hs)
            cac = _aircraft_by_peer(cs)
            if 1 in hac and 2 in hac and 1 in cac and 2 in cac:
                h_sep = vec_dist(hac[1]['worldPos'], hac[2]['worldPos'])
                c_sep = vec_dist(cac[1]['worldPos'], cac[2]['worldPos'])
                asym_vals.append(abs(h_sep - c_sep))

        h_orig = _origin_stats(h_s)
        c_orig = _origin_stats(c_s)

        phase_metrics[pname] = dict(
            host_time_window=[round(t_lo, 3), round(t_hi, 3)],
            samples=dict(host=len(h_s), client=len(c_s)),
            formation_host_view=host_form,
            formation_client_view=client_form,
            formation_asymmetry_m=summary_stats(asym_vals),
            world_error_client_viewing_host=client_viewing_host,
            world_error_host_viewing_client=host_viewing_client,
            continuity=dict(
                host_replica_max_jump_m=h_jump,
                client_replica_max_jump_m=c_jump,
                host_worst_jump=h_jump_ev,
                client_worst_jump=c_jump_ev,
            ),
            origin=dict(
                host_shifts=h_orig['shifts'],
                client_shifts=c_orig['shifts'],
                host_service_vs_native_m=h_orig['max_service_vs_native_m'],
                client_service_vs_native_m=c_orig['max_service_vs_native_m'],
            ),
            health=dict(host=_health_stats(h_s), client=_health_stats(c_s)),
        )

        # ── Phase-Specific Invariant Checks ─────────────────────────────────
        is_clean = pname in ('straight_cruise_clean', 'coordinated_turn_clean', 'origin_shift_crossing')
        is_break = pname == 'sharp_break_reversal_clean'
        is_wan = pname == 'wan_jitter_loss'
        xtrack_limit = 2.0 if pname == 'straight_cruise_clean' else (5.0 if is_clean else (6.5 if is_break else (8.0 if is_wan else 4.0)))
        alt_limit = 1.5 if (is_clean or is_break) else (3.5 if is_wan else 2.5)
        lat_limit = 2.5 if pname == 'straight_cruise_clean' else (6.0 if is_clean else (7.5 if is_break else (9.0 if is_wan else 4.5)))
        rot_limit = 3.0 if pname == 'straight_cruise_clean' else (6.0 if is_clean else (10.0 if is_break else (12.0 if is_wan else 6.0)))
        jump_limit = 12.0 if is_clean else (16.0 if is_break else (25.0 if is_wan else 20.0))
        # Nose-to-nose along-track formation alignment bounds (catches the "each side sees itself 30m ahead" bug!).
        along_limit = (
            4.0 if pname == 'straight_cruise_clean'
            else (5.5 if is_clean else (9.0 if is_break else (11.0 if is_wan else 7.0)))
        )
        asym_limit = 4.0 if pname == 'straight_cruise_clean' else (6.0 if is_clean else (9.0 if is_break else (11.0 if is_wan else 7.0)))

        checks.add(
            f'{pname}.samples_present', min(len(h_s), len(c_s)), '>=', 20, 'samples',
            phase=pname, hint='Telemetry window had too few samples; check hostTime sync or process stall.',
        )
        checks.add(
            f'{pname}.client_viewing_host.cross_track_p95',
            client_viewing_host['cross_track_err_m']['p95'], '<=', xtrack_limit, 'm',
            phase=pname, peer='Client',
            hint='Client rendered Host off the flight track. Inspect InterpolationBuffer.cs / RemoteAircraftController.cs / FloatingOriginService.cs.',
            evidence=client_viewing_host['worst_off_axis_sample'],
        )
        checks.add(
            f'{pname}.host_viewing_client.cross_track_p95',
            host_viewing_client['cross_track_err_m']['p95'], '<=', xtrack_limit, 'm',
            phase=pname, peer='Host',
            hint='Host rendered Client off the flight track. Inspect NativeWorldReplication.cs / WorldInputChannel.cs / InterpolationBuffer.cs.',
            evidence=host_viewing_client['worst_off_axis_sample'],
        )
        checks.add(
            f'{pname}.client_viewing_host.altitude_max',
            client_viewing_host['altitude_err_m']['max'], '<=', alt_limit, 'm',
            phase=pname, peer='Client',
            hint='Vertical altitude drift on Client replica (check gravity bleed, Rigidbody constraints, or Y-axis origin shift).',
            evidence=client_viewing_host['worst_off_axis_sample'],
        )
        checks.add(
            f'{pname}.host_viewing_client.altitude_max',
            host_viewing_client['altitude_err_m']['max'], '<=', alt_limit, 'm',
            phase=pname, peer='Host',
            hint='Vertical altitude drift on Host replica of Client.',
            evidence=host_viewing_client['worst_off_axis_sample'],
        )
        checks.add(
            f'{pname}.formation_host_lateral_err_p95',
            host_form['lateral_err_m']['p95'], '<=', lat_limit, 'm',
            phase=pname, peer='Host',
            hint='Same-frame 30m wingtip lateral separation drifted on Host screen.',
            evidence=host_form['worst_lateral_sample'],
        )
        checks.add(
            f'{pname}.formation_client_lateral_err_p95',
            client_form['lateral_err_m']['p95'], '<=', lat_limit, 'm',
            phase=pname, peer='Client',
            hint='Same-frame 30m wingtip lateral separation drifted on Client screen.',
            evidence=client_form['worst_lateral_sample'],
        )
        checks.add(
            f'{pname}.formation_host_along_lag_p95',
            host_form['along_track_abs_m']['p95'], '<=', along_limit, 'm',
            phase=pname, peer='Host',
            hint='Host sees Client trailing/leading excessively along-track (nose-to-nose formation sync regression; inspect InterpolationBuffer adaptive delay & latency compensation).',
            evidence=host_form['worst_lateral_sample'],
        )
        checks.add(
            f'{pname}.formation_client_along_lag_p95',
            client_form['along_track_abs_m']['p95'], '<=', along_limit, 'm',
            phase=pname, peer='Client',
            hint='Client sees Host trailing/leading excessively along-track (nose-to-nose formation sync regression; inspect InterpolationBuffer adaptive delay & latency compensation).',
            evidence=client_form['worst_lateral_sample'],
        )
        checks.add(
            f'{pname}.formation_view_asymmetry_p95',
            phase_metrics[pname]['formation_asymmetry_m']['p95'], '<=', asym_limit, 'm',
            phase=pname,
            hint='Host and Client disagree on their relative 3D formation separation distance.',
        )
        checks.add(
            f'{pname}.client_viewing_host.rot_err_p95',
            client_viewing_host['rotation_err_deg']['p95'], '<=', rot_limit, 'deg',
            phase=pname, peer='Client',
            hint='Orientation divergence on Client replica (check quaternion slerp/extrapolation in InterpolationBuffer.cs).',
            evidence=client_viewing_host['worst_off_axis_sample'],
        )
        checks.add(
            f'{pname}.host_viewing_client.rot_err_p95',
            host_viewing_client['rotation_err_deg']['p95'], '<=', rot_limit, 'deg',
            phase=pname, peer='Host',
            hint='Orientation divergence on Host replica of Client.',
            evidence=host_viewing_client['worst_off_axis_sample'],
        )
        checks.add(
            f'{pname}.continuity.client_max_jump',
            c_jump, '<=', jump_limit, 'm',
            phase=pname, peer='Client',
            hint='Client replica experienced a sudden single-step position teleport/snap.',
            evidence=c_jump_ev,
        )
        checks.add(
            f'{pname}.continuity.host_max_jump',
            h_jump, '<=', jump_limit, 'm',
            phase=pname, peer='Host',
            hint='Host replica experienced a sudden single-step position teleport/snap.',
            evidence=h_jump_ev,
        )
        checks.add(
            f'{pname}.origin_service_vs_native_max',
            max(h_orig['max_service_vs_native_m'], c_orig['max_service_vs_native_m']), '<=', 0.5, 'm',
            phase=pname,
            hint='FloatingOriginService.TotalOffset diverged from native FloatingOrigin.TotalOffset!',
        )
        if pname == 'origin_shift_crossing':
            checks.add(
                'origin_shift_crossing.host_shift_triggered', h_orig['shifts'], '>=', 1, 'shifts',
                phase=pname, peer='Host',
                hint='Host did not organically cross FloatingOrigin.Threshold during Phase 3.',
            )
            checks.add(
                'origin_shift_crossing.client_shift_triggered', c_orig['shifts'], '>=', 1, 'shifts',
                phase=pname, peer='Client',
                hint='Client did not organically cross FloatingOrigin.Threshold during Phase 3.',
            )

    # ── Blackout Convergence Time Calculation ──────────────────────────────
    heal_ht = blackout_window[1]
    post_heal_h = [s for s in host_all if s['hostTime'] >= heal_ht]
    post_heal_c = [s for s in client_all if s['hostTime'] >= heal_ht]
    client_recovery_sec = None
    for cs in post_heal_c:
        hs, _ = _nearest_by_host_time(post_heal_h, cs['hostTime'], max_dt=0.05)
        if not hs:
            continue
        hac = _aircraft_by_peer(hs).get(1)
        cac = _aircraft_by_peer(cs).get(1)
        if not hac or not cac:
            continue
        delta = vec_sub(cac['worldPos'], hac['worldPos'])
        along, cross, vert = decompose_offset(delta, hac['vel'], hac['rot'])
        if abs(along) <= 8.0 and abs(cross) <= 3.0 and abs(vert) <= 2.0:
            client_recovery_sec = round(cs['hostTime'] - heal_ht, 3)
            break

    checks.add(
        'blackout_recovery.client_converge_time',
        client_recovery_sec if client_recovery_sec is not None else 99.0, '<=', 2.5, 's',
        phase='blackout_recovery', peer='Client',
        hint='Client replica took too long (or failed) to re-converge after a 3-second UDP blackout.',
    )

    # ── Global Health & Engine Invariants ───────────────────────────────────
    global_host_health = _health_stats(host_all)
    global_client_health = _health_stats(client_all)
    checks.add(
        'global.host.runtime_faults', global_host_health.get('fault_count_end', 0), '==', 0, 'faults',
        peer='Host', hint='Runtime exceptions/errors captured by Application.logMessageReceived on Host.',
    )
    checks.add(
        'global.client.runtime_faults', global_client_health.get('fault_count_end', 0), '==', 0, 'faults',
        peer='Client', hint='Runtime exceptions/errors captured by Application.logMessageReceived on Client.',
    )
    checks.add(
        'global.radar_list_bounded',
        max(global_host_health.get('active_radars_max', 0), global_client_health.get('active_radars_max', 0)),
        '<=', 16, 'radars',
        hint='Radar.ActiveRadars grew abnormally large during 2-aircraft formation flight (leak check).',
    )

    # Strict median nose-to-nose alignment checks on clean straight cruise (regression gate for symmetric "I'm in front" lag).
    clean_lag_client = phase_metrics['straight_cruise_clean']['world_error_client_viewing_host']['along_track_m']['p50']
    clean_lag_host = phase_metrics['straight_cruise_clean']['world_error_host_viewing_client']['along_track_m']['p50']
    checks.add(
        'straight_cruise_clean.along_track_lag_client_p50',
        abs(clean_lag_client) if clean_lag_client is not None else 999.0, '<=', 2.5, 'm',
        phase='straight_cruise_clean', peer='Client',
        hint='Client replica trails/leads Host along-track on clean LAN (SOTA latency compensation regression).',
    )
    checks.add(
        'straight_cruise_clean.along_track_lag_host_p50',
        abs(clean_lag_host) if clean_lag_host is not None else 999.0, '<=', 2.5, 'm',
        phase='straight_cruise_clean', peer='Host',
        hint='Host replica of Client trails/leads along-track on clean LAN (SOTA latency compensation regression).',
    )

    return dict(
        checks=checks,
        metrics=dict(
            formation_gap_target_m=FORMATION_GAP_M,
            origin_threshold_m=origin_threshold,
            client_blackout_recovery_sec=client_recovery_sec,
            global_health=dict(host=global_host_health, client=global_client_health),
            phases=phase_metrics,
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
