"""Scenario: ejection_camera_respawn — Reproduces & verifies ejection, camera-mode switching,
Map Respawn Menu hotkey/Esc/Photo-Mode protection, stalled respawn timeout recovery, and clean cockpit return.

Designed to run identically against BOTH an older BEFORE build (e.g. v1.0.1-T) and the fixed AFTER build
so a synchronized side-by-side POV video can be composed from real hidden/silent game footage.
"""
import time
from agent_suite.framework import CheckRegistry
from agent_suite.scenarios.formation_sync import (
    _start_formation_leg,
    _wait_until_host_time,
)


def _player(status, peer_id):
    return next((p for p in (status.get('players') or []) if p['peer'] == peer_id), None)


def _sleep_until(deadline):
    rem = deadline - time.monotonic()
    if rem > 0:
        time.sleep(rem)


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    flight = cluster.start_dogfight_flight(
        aircraft='AV8B', loadout='Air Superiority', spawn=0, airfield='ToramaruAirfield',
    )

    cluster.telemetry_start(interval_ms=50, phase='setup', capacity=8000)
    host_ac0 = _player(flight['Host'], 1)['aircraft']
    sx, sy, sz = [float(v) for v in host_ac0['absolutePosition']]
    cruise_y = sy + 420.0

    # Stage Host and Client cleanly in mid-air cruising side-by-side (55 m apart)
    launch_stage = _start_formation_leg(
        cluster,
        host_start=(sx, cruise_y, sz),
        client_start=(sx + 55.0, cruise_y, sz),
        host_vel=(0.0, 0.0, 125.0),
        client_vel=(0.0, 0.0, 125.0),
        yaw_rate=0.0,
        lead_sec=2.2,
    )
    _wait_until_host_time(cluster, launch_stage + 0.3)
    cluster.cmd('Host', 'hold', enabled=True)
    cluster.cmd('Client', 'hold', enabled=True)
    time.sleep(0.3)

    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        # Dismiss any dev-build updater repair prompt opened on the main menu before live autostart.
        cluster.cmd('Client', 'camera_demo', op='dismiss_update_dialog')
        time.sleep(0.15)
        # Capture Client's ACTUAL live POV cameras + all real game UI overlays (HUD, CameraText, Map Respawn Menu, Pause/Photo UI).
        cluster.cmd(
            'Client', 'video_capture',
            op='start', width=640, height=360, fps=20, maxFrames=1200,
            pov=True, captureAllUi=True,
        )

    phase_results = {}
    try:
        # ── ACT 1 (4.4s): In-flight camera cycling ──────────────────────────
        t_act1 = time.monotonic()
        cluster.telemetry_mark('act1_flight_cameras')
        cluster.cmd('Client', 'camera_demo', op='hotkey', method='SwitchToCockpit', actionId=12)
        _sleep_until(t_act1 + 1.1)
        cluster.cmd('Client', 'camera_demo', op='hotkey', method='SwitchToExternal', actionId=13)
        _sleep_until(t_act1 + 2.2)
        cluster.cmd('Client', 'camera_demo', op='hotkey', method='SwitchToChase', actionId=14)
        _sleep_until(t_act1 + 3.3)
        cluster.cmd('Client', 'camera_demo', op='hotkey', method='SwitchToCockpit', actionId=12)
        _sleep_until(t_act1 + 4.4)
        s1 = cluster.cmd('Client', 'camera_demo', op='status')
        phase_results['act1_flight_cameras'] = s1

        # ── ACT 2 (4.6s): Eject + Padlock hotkey check ──────────────────────
        t_act2 = time.monotonic()
        cluster.telemetry_mark('act2_eject_and_padlock')
        # Let ejection seat + aircraft fly naturally during ejection
        cluster.cmd('Client', 'hold', enabled=False)
        cluster.cmd('Client', 'eject')
        _sleep_until(t_act2 + 1.4)
        s2_eject = cluster.cmd('Client', 'camera_demo', op='status')
        # Player tries Padlock hotkey right after ejecting
        cluster.cmd('Client', 'camera_demo', op='hotkey', method='SwitchToPadlockCockpit', actionId=103)
        _sleep_until(t_act2 + 2.6)
        s2_padlock = cluster.cmd('Client', 'camera_demo', op='status')
        _sleep_until(t_act2 + 4.6)
        s2_end = cluster.cmd('Client', 'camera_demo', op='status')
        phase_results['act2_eject_and_padlock'] = dict(after_eject=s2_eject, after_padlock=s2_padlock, end=s2_end)

        # ── ACT 3 (6.2s): Map Respawn Menu — F2/F11 camera hotkeys + Esc/Photo Mode ─
        t_act3 = time.monotonic()
        cluster.telemetry_mark('act3_map_hotkeys_and_esc')
        _sleep_until(t_act3 + 1.0)
        # Try F2 External camera hotkey while Map Respawn Menu is open
        cluster.cmd('Client', 'camera_demo', op='hotkey', method='SwitchToExternal', actionId=13)
        _sleep_until(t_act3 + 2.3)
        s3_ext = cluster.cmd('Client', 'camera_demo', op='status')
        # Try F11 Free Camera hotkey while Map Respawn Menu is open
        cluster.cmd('Client', 'camera_demo', op='hotkey', method='SwitchToFreeCamera', actionId=16)
        _sleep_until(t_act3 + 3.6)
        s3_free = cluster.cmd('Client', 'camera_demo', op='status')
        # Try Esc (Pause Menu) over Map Respawn Menu
        cluster.cmd('Client', 'camera_demo', op='open_pause')
        _sleep_until(t_act3 + 4.8)
        s3_pause = cluster.cmd('Client', 'camera_demo', op='status')
        # If Pause Menu opened (BEFORE bug), player clicks Photo Mode from it;
        # we also test starting Photo Mode on BEFORE if pause opened so Act 5 demonstrates the Photo Mode trap.
        if s3_pause.get('pauseMenuOpen'):
            cluster.cmd('Client', 'camera_demo', op='start_photo')
        _sleep_until(t_act3 + 6.2)
        s3_end = cluster.cmd('Client', 'camera_demo', op='status')
        phase_results['act3_map_hotkeys_and_esc'] = dict(
            after_f2=s3_ext, after_f11=s3_free, after_esc=s3_pause, end=s3_end,
        )

        # ── ACT 4 (7.4s): Stalled Respawn Request -> 6s Timeout Recovery ────
        t_act4 = time.monotonic()
        cluster.telemetry_mark('act4_respawn_timeout_test')
        # Host silently drops RequestRespawn (reproducing stale-life / dropped-request deadlock)
        cluster.cmd('Host', 'camera_demo', op='suppress_respawn_requests', enabled=True)
        time.sleep(0.15)
        cluster.cmd('Client', 'camera_demo', op='click_respawn', fallbackRequest=True)
        _sleep_until(t_act4 + 3.0)
        s4_mid = cluster.cmd('Client', 'camera_demo', op='status')
        _sleep_until(t_act4 + 6.9)
        s4_after_timeout = cluster.cmd('Client', 'camera_demo', op='status')
        cluster.cmd('Host', 'camera_demo', op='suppress_respawn_requests', enabled=False)
        _sleep_until(t_act4 + 7.4)
        phase_results['act4_respawn_timeout_test'] = dict(mid=s4_mid, after_timeout=s4_after_timeout)

        # ── ACT 5 (5.6s): Respawn & Cockpit Return + Old Pilot Cleanup ──────
        t_act5 = time.monotonic()
        cluster.telemetry_mark('act5_respawn_and_cockpit')
        # First click the Map Respawn Menu button directly (no fallback):
        # on BEFORE the menu vanished in Act 4, so clicking the button does nothing!
        click_res = cluster.cmd('Client', 'camera_demo', op='click_respawn', fallbackRequest=False)
        _sleep_until(t_act5 + 1.8)
        s5_after_btn = cluster.cmd('Client', 'camera_demo', op='status')
        # If button was missing (BEFORE), still send a fallback request so the video ALSO
        # shows what happens when respawn arrives while Photo Mode is active!
        if not click_res.get('invokedMapButton'):
            cluster.cmd('Client', 'camera_demo', op='click_respawn', fallbackRequest=True)
        _sleep_until(t_act5 + 3.4)
        s5_spawned = cluster.cmd('Client', 'camera_demo', op='status')
        _sleep_until(t_act5 + 5.6)
        s5_end = cluster.cmd('Client', 'camera_demo', op='status')
        phase_results['act5_respawn_and_cockpit'] = dict(
            button_click=click_res, after_btn=s5_after_btn, spawned=s5_spawned, end=s5_end,
        )

        # Record structured checks (AFTER passes all; BEFORE shows exact expected failures!)
        checks.add('eject.zero_look_rotation_clean', int(s2_end.get('zeroLookRot') or 0), '==', 0, 'warnings',
                   phase='act2_eject_and_padlock', peer='Client',
                   hint='Ejection camera snapped with zero LookRotation on uninitialized PilotProxy Viewable.')
        checks.add('eject.padlock_blocked_when_ejected', 0 if not s2_padlock.get('padlock') else 1, '==', 0, 'latched',
                   phase='act2_eject_and_padlock', peer='Client',
                   hint='Pressing Padlock after ejection latched Cockpit.UsePadlockMode on an unmanned jet.')
        checks.add('respawn_menu.f2_blocked', 1 if s3_ext.get('activeCam') == 'Map' else 0, '==', 1, 'ok',
                   phase='act3_map_hotkeys_and_esc', peer='Client',
                   hint='F2 External hotkey tore down MapCam behind the open Map Respawn Menu.')
        checks.add('respawn_menu.f11_blocked', 1 if s3_free.get('activeCam') == 'Map' else 0, '==', 1, 'ok',
                   phase='act3_map_hotkeys_and_esc', peer='Client',
                   hint='F11 FreeCam hotkey tore down MapCam and set IsInputBlockedFromCamera behind the menu.')
        checks.add('respawn_menu.esc_pause_blocked', 0 if not s3_pause.get('pauseMenuOpen') else 1, '==', 0, 'opened',
                   phase='act3_map_hotkeys_and_esc', peer='Client',
                   hint='Esc opened the flight Pause Menu / Photo Mode on top of the Map Respawn Menu.')
        checks.add('respawn_timeout.menu_restored', 1 if s4_after_timeout.get('mapRespawnOpen') else 0, '==', 1, 'open',
                   phase='act4_respawn_timeout_test', peer='Client',
                   hint='Unanswered Respawn click left the player permanently stranded with no Respawn button.')
        checks.add('respawn_return.button_clickable', 1 if click_res.get('invokedMapButton') else 0, '==', 1, 'clicked',
                   phase='act5_respawn_and_cockpit', peer='Client',
                   hint='Map Respawn button was gone after timeout, so player could not click Respawn.')
        checks.add('respawn_return.in_cockpit', 1 if s5_end.get('activeCam') == 'Cockpit' else 0, '==', 1, 'ok',
                   phase='act5_respawn_and_cockpit', peer='Client',
                   hint='Respawn failed to return camera to Cockpit (trapped in Photo Mode / FreeCam).')
        checks.add('respawn_return.controls_unblocked', 0 if not s5_end.get('inputBlockedCam') else 1, '==', 0, 'blocked',
                   phase='act5_respawn_and_cockpit', peer='Client',
                   hint='PlayerInput.IsInputBlockedFromCamera remained true after respawn.')
        checks.add('respawn_return.old_pilots_cleaned', int(s5_end.get('detachedPilots') or 0), '==', 0, 'pilots',
                   phase='act5_respawn_and_cockpit', peer='Client',
                   hint='Detached ejected PilotProxy from the previous life lingered after respawn.')

    finally:
        try:
            cluster.cmd('Host', 'camera_demo', op='suppress_respawn_requests', enabled=False)
        except Exception:
            pass
        cluster.set_network()
        if capture_video:
            try:
                cluster.cmd('Client', 'video_capture', op='stop')
            except Exception:
                pass
        telemetry_files = cluster.telemetry_stop()

    return dict(
        checks=checks,
        metrics=dict(phases=phase_results),
        telemetry_files=telemetry_files,
    )
