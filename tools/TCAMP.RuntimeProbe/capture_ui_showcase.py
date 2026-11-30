"""Capture lossless 1280x720 screenshots of native TCA UI and every TCAMP mod UI screen.

Uses isolated silent headless GPU mode via Run.ps1 (-Peers 1 -ManualStartup -CaptureVideo)
and ALWAYS restores owned game copies via Restore.ps1 in finally.
"""
import argparse
import json
import subprocess
import sys
import time
from pathlib import Path

PROBE_ROOT = Path(__file__).resolve().parent
WORKSPACE = PROBE_ROOT.parent.parent
sys.path.insert(0, str(PROBE_ROOT))

from agent_suite.framework import PeerCluster


def capture_shot(cluster, out_path, width=1280, height=720, settle=0.45):
    time.sleep(settle)
    cluster.cmd('Host', 'ui_showcase', op='capture', path=str(out_path), width=width, height=height)
    deadline = time.monotonic() + 15.0
    while time.monotonic() < deadline:
        st = cluster.cmd('Host', 'ui_showcase', op='status')
        if not st.get('pending'):
            if st.get('lastError'):
                raise RuntimeError(f'Capture failed for {out_path.name}: {st["lastError"]}')
            print(f'  [SHOT] {out_path.name} (canvases={st.get("canvasCount")}, uiPx={st.get("uiPixels")})')
            return st
        time.sleep(0.08)
    raise TimeoutError(f'Timed out capturing {out_path.name}')


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--tag', required=True, help='Output subfolder under artifacts/ui-redesign/ (e.g. before or after)')
    ap.add_argument('--include-native', action='store_true', help='Also capture native TCA reference menus & style audit')
    args = ap.parse_args()

    out_dir = WORKSPACE / 'artifacts' / 'ui-redesign' / args.tag
    out_dir.mkdir(parents=True, exist_ok=True)
    native_dir = WORKSPACE / 'artifacts' / 'ui-redesign' / 'native-ref'
    if args.include_native:
        native_dir.mkdir(parents=True, exist_ok=True)

    run_name = f'ui-showcase-{args.tag}-{int(time.time())}'
    runs_base = WORKSPACE / 'artifacts' / 'agent-suite-runs'
    run_root = runs_base / run_name
    build_dll = WORKSPACE / 'src' / 'bin' / 'Release' / 'net472' / 'TCAMP.dll'

    launched = False
    try:
        cmd = [
            'pwsh', '-NoProfile', '-ExecutionPolicy', 'Bypass',
            '-File', str(PROBE_ROOT / 'Run.ps1'),
            '-Run', run_name,
            '-RunsBase', str(runs_base),
            '-BuildDll', str(build_dll),
            '-Peers', '1',
            '-ManualStartup',
            '-CaptureVideo',
        ]
        res = subprocess.run(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        if res.returncode != 0:
            raise RuntimeError(f'Run.ps1 failed (rc={res.returncode})')
        launched = True

        cluster = PeerCluster(run_root, roles=('Host',))
        cluster.wait_ready(timeout=60)
        # Wait until MainMenu is active and UIFactory initialized
        deadline = time.monotonic() + 30.0
        while time.monotonic() < deadline:
            btns = cluster.cmd('Host', 'buttons') or []
            if any('multiplayer' in (b.get('text') or '').lower() for b in btns):
                break
            time.sleep(0.3)
        time.sleep(0.8)

        if args.include_native:
            print('=== Capturing Native TCA Reference UI ===')
            audits = {}
            audits['main'] = cluster.cmd('Host', 'ui_showcase', op='audit_native')
            capture_shot(cluster, native_dir / 'native-01-main-menu.png')

            for key, fname in (
                ('qmb', 'native-02-quick-mission.png'),
                ('arena', 'native-03-arena-selector.png'),
                ('settings', 'native-04-settings.png'),
                ('mods', 'native-05-mods.png'),
            ):
                r = cluster.cmd('Host', 'ui_showcase', op='open_native', screen=key)
                if r.get('ok'):
                    time.sleep(0.5)
                    audits[key] = cluster.cmd('Host', 'ui_showcase', op='audit_native')
                    capture_shot(cluster, native_dir / fname)
                else:
                    print(f'  [SKIP] native {key}: {r}')

            cluster.cmd('Host', 'ui_showcase', op='open_native', screen='main')
            (native_dir / 'native-ui-audit.json').write_text(json.dumps(audits, indent=2), encoding='utf-8')
            print(f'  [AUDIT] Wrote {native_dir / "native-ui-audit.json"}')

        print(f'=== Capturing Mod UI Screens ({args.tag}) ===')
        mod_screens = [
            ('mp_hub', {}, '01-mp-hub.png'),
            ('host_setup', {'steam': False, 'advancedPort': True}, '02-host-setup.png'),
            ('direct_connect', {'advancedPort': False}, '03-direct-connect.png'),
            ('steam_browser', {}, '04-steam-browser.png'),
            ('lobby_dogfight', {}, '05-lobby-dogfight.png'),
            ('lobby_campaign', {}, '06-lobby-campaign.png'),
            ('mod_sync', {}, '07-mod-sync-review.png'),
            ('mod_sync_progress', {}, '08-mod-sync-progress.png'),
            ('confirm_dialog', {'destructive': False}, '09-confirm-dialog.png'),
            ('session_progress', {}, '10-session-progress.png'),
            ('respawn_overlay', {'failed': False}, '11-respawn-overlay.png'),
            ('respawn_overlay', {'failed': True}, '12-mission-failed-overlay.png'),
        ]
        for screen, kwargs, fname in mod_screens:
            try:
                cluster.cmd('Host', 'ui_showcase', op='open_mod', screen=screen, **kwargs)
                capture_shot(cluster, out_dir / fname)
            except Exception as ex:
                print(f'  [ERR] {screen} ({fname}): {ex}')

        cluster.cmd('Host', 'ui_showcase', op='open_mod', screen='close')
        print(f'Done capturing UI showcase -> {out_dir}')
    finally:
        if launched:
            subprocess.run([
                'pwsh', '-NoProfile', '-ExecutionPolicy', 'Bypass',
                '-File', str(PROBE_ROOT / 'Restore.ps1'),
                '-Run', run_name,
                '-RunsBase', str(runs_base),
            ], capture_output=True, text=True)


if __name__ == '__main__':
    main()
