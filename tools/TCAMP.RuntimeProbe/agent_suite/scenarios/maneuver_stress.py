"""Scenario #2: maneuver_stress — Extreme 3D kinematics, Mach 1.2 head-on crossing, extreme WAN & asymmetric FPS.

Exercises five high-stress flight edge cases that flat horizontal cruise does not cover:
  1. climb_dive_vertical_sync : Steep 3D climb (+55 m/s vy) and dive (-55 m/s vy) in 30m formation
  2. speed_surge_and_brake    : Hard +28 m/s^2 afterburner surge (90->230 m/s) and -28 m/s^2 airbrake decel
  3. extreme_wan_wifi_chaos   : 260 ms RTT (130ms/way), +-45ms jitter, 10% packet loss, 4% duplicates
  4. asymmetric_fps_throttle  : Host at 60 fps while Client drops to 15 fps, then recovers to 60 fps
  5. mach1_head_on_crossing   : 400 m/s (Mach 1.2) closing-speed head-on pass at 25.0m lateral offset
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
from agent_suite.scenarios.formation_sync import (
    FORMATION_GAP_M,
    _aircraft_by_peer,
    _analyze_same_frame_formation,
    _analyze_world_coordinate_error,
    _health_stats,
    _max_replica_continuity_jump,
    _nearest_by_host_time,
    _origin_stats,
    _wait_until_host_time,
)


def _analytic_3d(start, vel, accel, elapsed):
    h = 0.5 * elapsed * elapsed
    return (
        start[0] + vel[0] * elapsed + accel[0] * h,
        start[1] + vel[1] * elapsed + accel[1] * h,
        start[2] + vel[2] * elapsed + accel[2] * h,
    )


def _start_leg(cluster, host_start, client_start, host_vel, client_vel,
               host_accel=(0.0, 0.0, 0.0), client_accel=(0.0, 0.0, 0.0),
               lead_sec=0.55):
    st = cluster.cmd('Host', 'agent_telemetry', op='status')
    launch_ht = float(st['hostTime']) + lead_sec
    cluster.cmd(
        'Host', 'test_motion', enabled=True,
        absoluteStart=list(host_start), velocity=list(host_vel), acceleration=list(host_accel),
        yawDegreesPerSecond=0.0, alignForward=True, startHostTime=launch_ht,
    )
    cluster.cmd(
        'Client', 'test_motion', enabled=True,
        absoluteStart=list(client_start), velocity=list(client_vel), acceleration=list(client_accel),
        yawDegreesPerSecond=0.0, alignForward=True, startHostTime=launch_ht,
    )
    return launch_ht


def _find_cpa(samples, local_peer, remote_peer):
    """Find closest point of approach (minimum 3D distance) between two aircraft on one peer's screen."""
    best = None
    for s in samples:
        ac = _aircraft_by_peer(s)
        a = ac.get(local_peer)
        b = ac.get(remote_peer)
        if not a or not b:
            continue
        d3 = vec_dist(a['worldPos'], b['worldPos'])
        delta = vec_sub(b['worldPos'], a['worldPos'])
        along, cross, vert = decompose_offset(delta, a['vel'], a['rot'])
        if best is None or d3 < best['dist_3d_m']:
            best = dict(
                dist_3d_m=round(d3, 3),
                lateral_m=round(abs(cross), 3),
                along_m=round(along, 3),
                vertical_m=round(abs(vert), 3),
                hostTime=s['hostTime'],
                t=s['t'],
            )
    return best


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    flight = cluster.start_dogfight_flight(
        aircraft='AV8B', loadout='Air Superiority', spawn=0, airfield='ToramaruAirfield',
    )

    init_status = cluster.telemetry_start(interval_ms=50, phase='warmup', capacity=10000)
    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        cluster.cmd(
            'Host', 'video_capture', op='start', width=640, height=360, fps=20,
            slotOffsetRight=FORMATION_GAP_M * 0.5, backDist=90.0, upDist=26.0, lookAhead=-4.0, fov=52.0,
        )
        cluster.cmd(
            'Client', 'video_capture', op='start', width=640, height=360, fps=20,
            slotOffsetRight=-FORMATION_GAP_M * 0.5, backDist=90.0, upDist=26.0, lookAhead=-4.0, fov=52.0,
        )

    host_ac = next(p['aircraft'] for p in flight['Host']['players'] if p['peer'] == 1)
    sx, sy, sz = [float(v) for v in host_ac['absolutePosition']]
    base_y = sy + 260.0

    phase_windows = {}
    cpa_window = None

    try:
        # ── Phase 1: Steep 3D Climb (+55 m/s vy) and Dive (-55 m/s vy) ──────
        cluster.set_network()
        h0 = (sx, base_y, sz)
        c0 = (sx + FORMATION_GAP_M, base_y, sz)
        v_climb = (0.0, 55.0, 140.0)
        climb_dur = 4.5
        launch_climb = _start_leg(cluster, h0, c0, v_climb, v_climb, lead_sec=3.0)
        _wait_until_host_time(cluster, launch_climb + 1.2)
        cluster.telemetry_mark('climb_vertical_sync')
        t_climb_lo = launch_climb + 1.3
        _wait_until_host_time(cluster, launch_climb + climb_dur)
        t_climb_hi = launch_climb + climb_dur - 0.1
        phase_windows['climb_vertical_sync'] = (t_climb_lo, t_climb_hi)

        h1 = _analytic_3d(h0, v_climb, (0.0, 0.0, 0.0), climb_dur)
        c1 = _analytic_3d(c0, v_climb, (0.0, 0.0, 0.0), climb_dur)
        v_dive = (0.0, -55.0, 140.0)
        dive_dur = 4.5
        launch_dive = _start_leg(cluster, h1, c1, v_dive, v_dive, lead_sec=0.55)
        _wait_until_host_time(cluster, launch_dive + 1.2)
        cluster.telemetry_mark('dive_vertical_sync')
        t_dive_lo = launch_dive + 1.3
        _wait_until_host_time(cluster, launch_dive + dive_dur)
        t_dive_hi = launch_dive + dive_dur - 0.1
        phase_windows['dive_vertical_sync'] = (t_dive_lo, t_dive_hi)

        # ── Phase 2: Rapid Afterburner Surge (90 -> 230 m/s) & Airbrake Decel (230 -> 90 m/s) ─
        h2 = _analytic_3d(h1, v_dive, (0.0, 0.0, 0.0), dive_dur)
        c2 = _analytic_3d(c1, v_dive, (0.0, 0.0, 0.0), dive_dur)
        v_slow = (0.0, 0.0, 90.0)
        a_surge = (0.0, 0.0, 28.0)
        surge_dur = 5.0
        launch_surge = _start_leg(cluster, h2, c2, v_slow, v_slow, a_surge, a_surge, lead_sec=0.55)
        _wait_until_host_time(cluster, launch_surge + 1.1)
        cluster.telemetry_mark('speed_surge_and_brake')
        t_surge_lo = launch_surge + 1.2
        _wait_until_host_time(cluster, launch_surge + surge_dur)
        t_surge_hi = launch_surge + surge_dur - 0.1

        h3 = _analytic_3d(h2, v_slow, a_surge, surge_dur)
        c3 = _analytic_3d(c2, v_slow, a_surge, surge_dur)
        v_fast = (0.0, 0.0, 230.0)
        a_brake = (0.0, 0.0, -28.0)
        brake_dur = 5.0
        launch_brake = _start_leg(cluster, h3, c3, v_fast, v_fast, a_brake, a_brake, lead_sec=0.55)
        _wait_until_host_time(cluster, launch_brake + 1.1)
        t_brake_lo = launch_brake + 1.2
        _wait_until_host_time(cluster, launch_brake + brake_dur)
        t_brake_hi = launch_brake + brake_dur - 0.1
        phase_windows['speed_surge_and_brake'] = [(t_surge_lo, t_surge_hi), (t_brake_lo, t_brake_hi)]

        # ── Phases 3 & 4: Seamless Straight Leg Under Extreme WAN Chaos + Asymmetric FPS ─
        h4 = _analytic_3d(h3, v_fast, a_brake, brake_dur)
        c4 = _analytic_3d(c3, v_fast, a_brake, brake_dur)
        v_wan = (0.0, 0.0, 160.0)
        launch_wan = _start_leg(cluster, h4, c4, v_wan, v_wan, lead_sec=0.55)
        _wait_until_host_time(cluster, launch_wan + 1.0)

        # Extreme overseas/Wi-Fi WAN: 260ms RTT (130ms/way), +-45ms jitter, 10% loss, 4% duplicate
        cluster.set_network(delay_ms=130, jitter_ms=45, loss=0.10, duplicate=0.04)
        wan_ht = float(cluster.cmd('Host', 'agent_telemetry', op='status')['hostTime'])
        _wait_until_host_time(cluster, wan_ht + 2.0)
        cluster.telemetry_mark('extreme_wan_wifi_chaos')
        t_wan_lo = wan_ht + 2.1
        _wait_until_host_time(cluster, wan_ht + 9.5)
        t_wan_hi = wan_ht + 9.4
        phase_windows['extreme_wan_wifi_chaos'] = (t_wan_lo, t_wan_hi)

        # Heal network -> Phase 4: Client FPS drops to 15 fps while Host stays at 60 fps!
        cluster.set_network()
        heal_ht = float(cluster.cmd('Host', 'agent_telemetry', op='status')['hostTime'])
        _wait_until_host_time(cluster, heal_ht + 2.0)
        cluster.cmd('Client', 'test_frame_rate', fps=15)
        fps_ht = float(cluster.cmd('Host', 'agent_telemetry', op='status')['hostTime'])
        _wait_until_host_time(cluster, fps_ht + 1.2)
        cluster.telemetry_mark('asymmetric_fps_throttle')
        t_fps_lo = fps_ht + 1.3
        _wait_until_host_time(cluster, fps_ht + 6.0)
        t_fps_hi = fps_ht + 5.9
        phase_windows['asymmetric_fps_throttle'] = (t_fps_lo, t_fps_hi)
        cluster.cmd('Client', 'test_frame_rate', fps=60)
        rec_ht = float(cluster.cmd('Host', 'agent_telemetry', op='status')['hostTime'])
        _wait_until_host_time(cluster, rec_ht + 2.2)

        # ── Phase 5: Mach 1.2 (400 m/s Closing Speed) Head-On Crossing Pass at 25m Offset ─
        # Read actual current world positions, smoothly split apart to ~1,080m nose-to-nose, then cross!
        cur_ht = float(cluster.cmd('Host', 'agent_telemetry', op='status')['hostTime'])
        leg_elapsed = cur_ht - launch_wan
        h5_mid = _analytic_3d(h4, v_wan, (0.0, 0.0, 0.0), leg_elapsed + 0.6)
        c5_mid = (h5_mid[0] + 25.0, base_y, h5_mid[2])
        split_dur = 3.0
        cluster.telemetry_mark('head_on_split')
        launch_split = _start_leg(
            cluster, h5_mid, c5_mid,
            host_vel=(0.0, 0.0, -180.0), client_vel=(0.0, 0.0, 180.0),
            lead_sec=0.55,
        )
        _wait_until_host_time(cluster, launch_split + split_dur)

        # Host is at z - 540 heading North (+200 m/s); Client is at z + 540, x + 25 heading South (-200 m/s).
        # Exact CPA occurs at elapsed = 1080 / 400 = 2.70s with 25.0m lateral separation at 400 m/s closing speed!
        h_pass_start = _analytic_3d(h5_mid, (0.0, 0.0, -180.0), (0.0, 0.0, 0.0), split_dur)
        c_pass_start = _analytic_3d(c5_mid, (0.0, 0.0, 180.0), (0.0, 0.0, 0.0), split_dur)
        pass_dur = 4.6
        launch_pass = _start_leg(
            cluster, h_pass_start, c_pass_start,
            host_vel=(0.0, 0.0, 200.0), client_vel=(0.0, 0.0, -200.0),
            lead_sec=0.55,
        )
        _wait_until_host_time(cluster, launch_pass + 0.8)
        cluster.telemetry_mark('mach1_head_on_crossing')
        t_pass_lo = launch_pass + 0.9
        _wait_until_host_time(cluster, launch_pass + pass_dur)
        t_pass_hi = launch_pass + pass_dur - 0.1
        cpa_window = (t_pass_lo, t_pass_hi)
    finally:
        cluster.set_network()
        try:
            cluster.cmd('Client', 'test_frame_rate', fps=60)
        except Exception:
            pass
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

    def _slice(samples, spec):
        if isinstance(spec, list):
            return [s for s in samples if any(lo <= s['hostTime'] <= hi for lo, hi in spec)]
        lo, hi = spec
        return [s for s in samples if lo <= s['hostTime'] <= hi]

    phase_metrics = {}
    for pname, spec in phase_windows.items():
        h_s = _slice(host_all, spec)
        c_s = _slice(client_all, spec)
        host_form = _analyze_same_frame_formation(h_s, local_peer=1, remote_peer=2, expected_lateral_sign=+1.0)
        client_form = _analyze_same_frame_formation(c_s, local_peer=2, remote_peer=1, expected_lateral_sign=-1.0)
        client_viewing_host = _analyze_world_coordinate_error(h_s, c_s, owner_peer=1)
        host_viewing_client = _analyze_world_coordinate_error(c_s, h_s, owner_peer=2)
        h_jump, h_jump_ev = _max_replica_continuity_jump(h_s, remote_peer=2)
        c_jump, c_jump_ev = _max_replica_continuity_jump(c_s, remote_peer=1)
        h_orig = _origin_stats(h_s)
        c_orig = _origin_stats(c_s)

        phase_metrics[pname] = dict(
            samples=dict(host=len(h_s), client=len(c_s)),
            formation_host_view=host_form,
            formation_client_view=client_form,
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

        is_extreme_wan = pname == 'extreme_wan_wifi_chaos'
        is_fps = pname == 'asymmetric_fps_throttle'
        is_surge = pname == 'speed_surge_and_brake'
        xtrack_lim = 8.0 if is_extreme_wan else (4.0 if is_fps else 2.5)
        alt_lim = 4.0 if is_extreme_wan else (4.5 if 'vertical' in pname else 2.0)
        lat_lim = 9.0 if is_extreme_wan else (4.5 if is_fps else 3.0)
        along_lim = 24.0 if is_extreme_wan else (8.0 if is_fps else (9.0 if is_surge else 5.0))
        rot_lim = 8.0 if is_extreme_wan else 4.0
        jump_lim = 25.0 if is_extreme_wan else (16.0 if is_fps else 12.0)

        checks.add(f'{pname}.samples_present', min(len(h_s), len(c_s)), '>=', 20, 'samples', phase=pname)
        checks.add(
            f'{pname}.client_viewing_host.cross_track_p95',
            client_viewing_host['cross_track_err_m']['p95'], '<=', xtrack_lim, 'm',
            phase=pname, peer='Client', evidence=client_viewing_host['worst_off_axis_sample'],
            hint='Cross-track divergence during 3D/extreme maneuver.',
        )
        checks.add(
            f'{pname}.host_viewing_client.cross_track_p95',
            host_viewing_client['cross_track_err_m']['p95'], '<=', xtrack_lim, 'm',
            phase=pname, peer='Host', evidence=host_viewing_client['worst_off_axis_sample'],
            hint='Host replica cross-track divergence during 3D/extreme maneuver.',
        )
        checks.add(
            f'{pname}.altitude_err_max',
            max(client_viewing_host['altitude_err_m']['max'] or 0, host_viewing_client['altitude_err_m']['max'] or 0),
            '<=', alt_lim, 'm', phase=pname,
            hint='Vertical altitude drift during steep climb/dive or WAN chaos.',
        )
        checks.add(
            f'{pname}.formation_lateral_err_p95',
            max(host_form['lateral_err_m']['p95'] or 0, client_form['lateral_err_m']['p95'] or 0),
            '<=', lat_lim, 'm', phase=pname,
            hint='30m lateral wingtip separation drifted.',
        )
        checks.add(
            f'{pname}.formation_along_lag_p95',
            max(host_form['along_track_abs_m']['p95'] or 0, client_form['along_track_abs_m']['p95'] or 0),
            '<=', along_lim, 'm', phase=pname,
            hint='Along-track nose-to-nose sync drifted excessively under vertical/surge/WAN/FPS stress.',
        )
        if is_surge:
            checks.add(
                f'{pname}.formation_along_lag_p50',
                max(host_form['along_track_abs_m']['p50'] or 0, client_form['along_track_abs_m']['p50'] or 0),
                '<=', 3.5, 'm', phase=pname,
                hint='Median along-track lag during speed surge/airbrake exceeded tight SOTA budget.',
            )
        checks.add(
            f'{pname}.rot_err_p95',
            max(client_viewing_host['rotation_err_deg']['p95'] or 0, host_viewing_client['rotation_err_deg']['p95'] or 0),
            '<=', rot_lim, 'deg', phase=pname,
            hint='Pitch/attitude rotation divergence during climb/dive or WAN chaos.',
        )
        checks.add(
            f'{pname}.continuity.max_jump',
            max(h_jump, c_jump), '<=', jump_lim, 'm', phase=pname,
            hint='Sudden single-step position teleport/snap detected.',
            evidence=c_jump_ev if c_jump >= h_jump else h_jump_ev,
        )
        checks.add(
            f'{pname}.origin_service_vs_native_max',
            max(h_orig['max_service_vs_native_m'], c_orig['max_service_vs_native_m']), '<=', 0.5, 'm',
            phase=pname, hint='FloatingOriginService drifted from native FloatingOrigin.',
        )

    # ── Phase 5 Analysis: Mach 1.2 Head-On Crossing CPA ────────────────────
    h_pass = _slice(host_all, cpa_window)
    c_pass = _slice(client_all, cpa_window)
    h_cpa = _find_cpa(h_pass, local_peer=1, remote_peer=2)
    c_cpa = _find_cpa(c_pass, local_peer=2, remote_peer=1)
    pass_client_err = _analyze_world_coordinate_error(h_pass, c_pass, owner_peer=1)
    pass_host_err = _analyze_world_coordinate_error(c_pass, h_pass, owner_peer=2)
    pass_h_jump, pass_h_jev = _max_replica_continuity_jump(h_pass, remote_peer=2)
    pass_c_jump, pass_c_jev = _max_replica_continuity_jump(c_pass, remote_peer=1)
    cpa_time_skew = round(abs(h_cpa['hostTime'] - c_cpa['hostTime']), 4) if (h_cpa and c_cpa) else 99.0
    h_lat_err = round(abs(h_cpa['lateral_m'] - 25.0), 3) if h_cpa else 99.0
    c_lat_err = round(abs(c_cpa['lateral_m'] - 25.0), 3) if c_cpa else 99.0

    phase_metrics['mach1_head_on_crossing'] = dict(
        samples=dict(host=len(h_pass), client=len(c_pass)),
        host_cpa=h_cpa,
        client_cpa=c_cpa,
        cpa_time_skew_sec=cpa_time_skew,
        world_error_client_viewing_host=pass_client_err,
        world_error_host_viewing_client=pass_host_err,
        continuity=dict(host_replica_max_jump_m=pass_h_jump, client_replica_max_jump_m=pass_c_jump),
        origin=dict(
            host_shifts=_origin_stats(h_pass)['shifts'],
            client_shifts=_origin_stats(c_pass)['shifts'],
        ),
    )

    checks.add('mach1_head_on_crossing.host_cpa_lateral_err', h_lat_err, '<=', 2.5, 'm',
               phase='mach1_head_on_crossing', peer='Host', evidence=h_cpa,
               hint='Mach 1.2 head-on pass lateral miss distance deviated from 25.0m on Host.')
    checks.add('mach1_head_on_crossing.client_cpa_lateral_err', c_lat_err, '<=', 2.5, 'm',
               phase='mach1_head_on_crossing', peer='Client', evidence=c_cpa,
               hint='Mach 1.2 head-on pass lateral miss distance deviated from 25.0m on Client.')
    checks.add('mach1_head_on_crossing.cpa_time_skew', cpa_time_skew, '<=', 0.08, 's',
               phase='mach1_head_on_crossing',
               hint='Host and Client disagreed on when the Mach 1.2 head-on crossing occurred (along-track lag skew).')
    checks.add('mach1_head_on_crossing.along_err_p95',
               max(abs(pass_client_err['along_track_m']['p95'] or 0), abs(pass_host_err['along_track_m']['p95'] or 0),
                   abs(pass_client_err['along_track_m']['min'] or 0), abs(pass_host_err['along_track_m']['min'] or 0)),
               '<=', 8.0, 'm', phase='mach1_head_on_crossing',
               hint='High-speed 200 m/s oncoming aircraft drifted along-track during Mach 1.2 pass.')
    checks.add('mach1_head_on_crossing.continuity.max_jump', max(pass_h_jump, pass_c_jump), '<=', 12.0, 'm',
               phase='mach1_head_on_crossing',
               evidence=pass_c_jev if pass_c_jump >= pass_h_jump else pass_h_jev,
               hint='Oncoming jet jumped/snapped during Mach 1.2 crossing.')

    # Global health invariants
    gh = _health_stats(host_all)
    gc = _health_stats(client_all)
    checks.add('global.host.runtime_faults', gh.get('fault_count_end', 0), '==', 0, 'faults', peer='Host')
    checks.add('global.client.runtime_faults', gc.get('fault_count_end', 0), '==', 0, 'faults', peer='Client')
    checks.add('global.radar_list_bounded',
               max(gh.get('active_radars_max', 0), gc.get('active_radars_max', 0)), '<=', 16, 'radars')

    return dict(
        checks=checks,
        metrics=dict(
            global_health=dict(host=gh, client=gc),
            phases=phase_metrics,
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
