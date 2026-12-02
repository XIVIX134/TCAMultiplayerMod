"""Compose standalone BEFORE, standalone AFTER, and phase-synced side-by-side BEFORE vs AFTER MP4s
from two real hidden-GPU POV runs of the ejection_camera_respawn scenario.
"""
import argparse
import json
import os
import shutil
import subprocess
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont


ACTS = [
    (
        'act1_flight_cameras',
        'STEP 1: NORMAL FLIGHT & CAMERA CYCLING (F1 COCKPIT / F2 EXT / F3 CHASE)',
        'Cycling cameras in flight before ejection',
        'Cycling cameras in flight before ejection',
    ),
    (
        'act2_eject_and_padlock',
        'STEP 2: EJECTING IN FLIGHT & PRESSING PADLOCK',
        'Camera snaps w/ 4x zero-LookRot warnings; Padlock latches on unmanned jet',
        'Smooth external pilot view (0 warnings); Padlock blocked after eject',
    ),
    (
        'act3_map_hotkeys_and_esc',
        'STEP 3: PRESSING F2, F11 & ESC OVER THE MAP RESPAWN SCREEN',
        'F11 tears down MapCam; Esc opens Pause Menu + Photo Mode over Respawn UI',
        'F2 / F11 / Esc blocked cleanly — Map Respawn screen stays intact',
    ),
    (
        'act4_respawn_timeout_test',
        'STEP 4: RESPAWN REQUEST STALLS IN TRANSIT (6s WATCHDOG CHECK)',
        'Respawn menu vanishes forever — player stranded with NO Respawn button',
        'After 6s timeout, Map Respawn Menu auto-restores so player can retry',
    ),
    (
        'act5_respawn_and_cockpit',
        'STEP 5: TRYING TO SPAWN BACK INTO COCKPIT',
        'Button gone; even after respawn, Photo Mode traps camera outside cockpit!',
        'Restored Respawn button works — snaps straight into Cockpit, 0 old pilots',
    ),
]


def _load_font(size, bold=False):
    candidates = (
        ['C:/Windows/Fonts/segoeuib.ttf', 'C:/Windows/Fonts/arialbd.ttf', 'C:/Windows/Fonts/consolab.ttf']
        if bold
        else ['C:/Windows/Fonts/consola.ttf', 'C:/Windows/Fonts/segoeui.ttf', 'C:/Windows/Fonts/arial.ttf']
    )
    for path in candidates:
        if os.path.exists(path):
            try:
                return ImageFont.truetype(path, size)
            except OSError:
                pass
    return ImageFont.load_default()


def _find_ffmpeg():
    found = shutil.which('ffmpeg')
    if found and os.path.isfile(found):
        return found
    local_app = os.environ.get('LOCALAPPDATA', '')
    for p in (
        os.path.join(local_app, 'Microsoft', 'WinGet', 'Links', 'ffmpeg.exe'),
        os.path.expandvars(r'%USERPROFILE%\.stacher\ffmpeg.exe'),
        r'C:\Program Files\ShareX\ffmpeg.exe',
        r'C:\ProgramData\chocolatey\bin\ffmpeg.exe',
        r'C:\ffmpeg\bin\ffmpeg.exe',
    ):
        if p and os.path.isfile(p):
            return p
    raise RuntimeError('ffmpeg not found')


def _load_run(run_dir):
    role_dir = Path(run_dir) / 'Client'
    idx_path = role_dir / 'video-frames.jsonl'
    ptr = role_dir / 'video-rgb-path.txt'
    rgb_path = Path(ptr.read_text(encoding='utf-8-sig').strip()) if ptr.exists() else (role_dir / 'video.rgb')
    frames = []
    with open(idx_path, 'r', encoding='utf-8-sig') as f:
        for line in f:
            line = line.strip()
            if line:
                frames.append(json.loads(line))
    width = int(frames[0].get('width') or 640)
    height = int(frames[0].get('height') or 360)
    frame_bytes = width * height * 3
    max_idx = rgb_path.stat().st_size // frame_bytes
    frames = [fr for fr in frames if fr['idx'] < max_idx]
    by_phase = {}
    for fr in frames:
        ph = fr.get('phase') or ''
        by_phase.setdefault(ph, []).append(fr)
    return dict(rgb_path=rgb_path, frames=frames, by_phase=by_phase, width=width, height=height, frame_bytes=frame_bytes)


def _read_img(fh, fr, width, height, frame_bytes):
    fh.seek(fr['idx'] * frame_bytes)
    raw = fh.read(frame_bytes)
    return Image.frombytes('RGB', (width, height), raw).transpose(Image.FLIP_TOP_BOTTOM)


def _draw_pill(draw, x, y, label, bg, fg, font):
    bb = draw.textbbox((0, 0), label, font=font)
    tw, th = bb[2] - bb[0], bb[3] - bb[1]
    pad_x, pad_y = 7, 3
    draw.rounded_rectangle([x, y, x + tw + pad_x * 2, y + th + pad_y * 2], radius=4, fill=bg)
    draw.text((x + pad_x, y + pad_y - 1), label, fill=fg, font=font)
    return x + tw + pad_x * 2 + 6


def _draw_state_strip(draw, x0, y0, panel_w, fr, phase, is_after, font_pill):
    cs = fr.get('camState') or {}
    cam = cs.get('activeCam') or 'None'
    photo = bool(cs.get('photoMode'))
    padlock = bool(cs.get('padlock'))
    map_open = bool(cs.get('mapRespawnOpen'))
    pause_open = bool(cs.get('pauseMenuOpen'))
    blocked_cam = bool(cs.get('inputBlockedCam'))
    pilots = int(cs.get('detachedPilots') or 0)
    zrot = int(cs.get('zeroLookRot') or 0)
    life = int(cs.get('life') or 0)
    state = cs.get('state') or fr.get('state') or '?'

    GOOD = (22, 101, 52)
    BAD = (153, 27, 27)
    WARN = (146, 64, 14)
    NEUT = (30, 41, 59)
    FG = (248, 250, 252)

    # Row 1: Camera, Map Respawn Menu, Photo/Pause, Life/State
    rx = x0 + 10
    ry1 = y0 + 7
    cam_bad = (
        (phase == 'act3_map_hotkeys_and_esc' and map_open and cam != 'Map')
        or (phase == 'act5_respawn_and_cockpit' and state == 'InGame' and cam != 'Cockpit')
        or photo
    )
    cam_lbl = f'CAM: {cam}' + (' [PHOTO STUCK!]' if photo else '') + (' [PADLOCK!]' if padlock and state != 'InGame' else '')
    rx = _draw_pill(draw, rx, ry1, cam_lbl, BAD if cam_bad else (GOOD if cam in ('Cockpit', 'Map') else NEUT), FG, font_pill)

    menu_lbl = (
        'MAP MENU: OPEN' if map_open
        else ('WAITING (6s WATCHDOG)' if (state == 'Respawning' and is_after and phase == 'act4_respawn_timeout_test')
              else ('MAP MENU: GONE!' if state == 'Respawning' else 'IN FLIGHT'))
    )
    menu_bg = (
        BAD if (state == 'Respawning' and not map_open and not is_after and phase in ('act4_respawn_timeout_test', 'act5_respawn_and_cockpit'))
        else (GOOD if map_open or state == 'InGame' else WARN)
    )
    rx = _draw_pill(draw, rx, ry1, menu_lbl, menu_bg, FG, font_pill)

    if pause_open:
        rx = _draw_pill(draw, rx, ry1, 'PAUSE OVER MENU!', BAD, FG, font_pill)
    else:
        rx = _draw_pill(draw, rx, ry1, f'LIFE {life} · {state}', NEUT, FG, font_pill)

    # Row 2: Controls, Old Ejected Pilots, Engine Warnings
    rx = x0 + 10
    ry2 = y0 + 34
    ctrl_lbl = 'CONTROLS: BLOCKED!' if blocked_cam else 'CONTROLS: OK'
    rx = _draw_pill(draw, rx, ry2, ctrl_lbl, BAD if blocked_cam else GOOD, FG, font_pill)

    pil_bad = (phase == 'act5_respawn_and_cockpit' and state == 'InGame' and pilots > 0)
    pil_lbl = f'OLD PILOTS: {pilots}' + (' (LEAKED)' if pil_bad else '')
    rx = _draw_pill(draw, rx, ry2, pil_lbl, BAD if pil_bad else (NEUT if pilots > 0 else GOOD), FG, font_pill)

    warn_lbl = f'CAM WARNINGS: {zrot}'
    rx = _draw_pill(draw, rx, ry2, warn_lbl, BAD if zrot > 0 else GOOD, FG, font_pill)

    if padlock and phase == 'act2_eject_and_padlock':
        _draw_pill(draw, rx, ry2, 'PADLOCK LATCHED!', BAD, FG, font_pill)


def _open_ffmpeg(ffmpeg, out_path, w, h, fps):
    cmd = [
        ffmpeg, '-y', '-loglevel', 'error',
        '-f', 'rawvideo', '-pix_fmt', 'rgb24',
        '-s', f'{w}x{h}', '-r', str(fps),
        '-i', '-',
        '-c:v', 'libx264', '-pix_fmt', 'yuv420p',
        '-crf', '19', '-preset', 'fast', '-movflags', '+faststart',
        str(out_path),
    ]
    return subprocess.Popen(cmd, stdin=subprocess.PIPE, stderr=subprocess.PIPE)


def _close_ffmpeg(proc):
    proc.stdin.close()
    err = proc.stderr.read().decode('utf-8', errors='replace')
    rc = proc.wait()
    if rc != 0:
        raise RuntimeError(f'ffmpeg failed (rc={rc}): {err}')


def _compose_single(ffmpeg, run_data, out_path, is_after, fps=20):
    w, h = run_data['width'], run_data['height']
    # Upscale 640x360 game viewport to 960x540 for crisp standalone viewing
    vw, vh = 960, 540
    top_h, bot_h = 84, 64
    out_w, out_h = vw, top_h + vh + bot_h

    font_title = _load_font(18, bold=True)
    font_pill = _load_font(12, bold=True)
    font_desc = _load_font(14, bold=True)

    proc = _open_ffmpeg(ffmpeg, out_path, out_w, out_h, fps)
    total = 0
    with open(run_data['rgb_path'], 'rb') as fh:
        for phase, title, b_desc, a_desc in ACTS:
            p_frames = run_data['by_phase'].get(phase) or []
            desc = a_desc if is_after else b_desc
            for fr in p_frames:
                img = _read_img(fh, fr, w, h, run_data['frame_bytes']).resize((vw, vh), Image.BILINEAR)
                canvas = Image.new('RGB', (out_w, out_h), (13, 18, 30))
                canvas.paste(img, (0, top_h))
                draw = ImageDraw.Draw(canvas)

                # Title row
                tb = draw.textbbox((0, 0), title, font=font_title)
                draw.text(((out_w - (tb[2] - tb[0])) // 2, 10), title, fill=(248, 250, 252), font=font_title)

                # Sub-banner
                bg = (11, 56, 42) if is_after else (69, 17, 26)
                accent = (34, 197, 94) if is_after else (239, 68, 68)
                pill_bg = (22, 163, 74) if is_after else (220, 38, 38)
                pill_txt = 'AFTER · FIXED BUILD' if is_after else 'BEFORE · v1.0.1-T'
                desc_fg = (220, 252, 231) if is_after else (254, 226, 226)
                draw.rectangle([0, 44, out_w - 1, top_h - 1], fill=bg)
                draw.rectangle([0, 44, out_w - 1, 47], fill=accent)
                nx = _draw_pill(draw, 14, 53, pill_txt, pill_bg, (255, 255, 255), font_pill)
                draw.text((nx + 6, 55), desc, fill=desc_fg, font=font_desc)

                # Bottom telemetry bar
                by = top_h + vh
                draw.line([(0, by), (out_w, by)], fill=(51, 65, 85), width=1)
                _draw_state_strip(draw, 0, by, out_w, fr, phase, is_after, font_pill)

                proc.stdin.write(canvas.tobytes())
                total += 1
    _close_ffmpeg(proc)
    return dict(path=str(out_path), frames=total, duration_sec=round(total / float(fps), 2),
                size_mb=round(Path(out_path).stat().st_size / (1024 * 1024), 2))


def _compose_side_by_side(ffmpeg, before_data, after_data, out_dir, fps=20):
    w, h = before_data['width'], before_data['height']
    top_h, bot_h, div_w = 88, 64, 2
    out_w = w * 2 + div_w
    out_h = top_h + h + bot_h

    font_title = _load_font(18, bold=True)
    font_pill = _load_font(12, bold=True)
    font_desc = _load_font(13, bold=True)

    out_path = Path(out_dir) / 'before-vs-after.mp4'
    proc = _open_ffmpeg(ffmpeg, out_path, out_w, out_h, fps)
    previews = {}
    total = 0

    with open(before_data['rgb_path'], 'rb') as fb, open(after_data['rgb_path'], 'rb') as fa:
        for act_i, (phase, title, b_desc, a_desc) in enumerate(ACTS, start=1):
            bf_list = before_data['by_phase'].get(phase) or []
            af_list = after_data['by_phase'].get(phase) or []
            if not bf_list or not af_list:
                continue
            n = max(len(bf_list), len(af_list))
            frac = 0.94 if phase == 'act4_respawn_timeout_test' else 0.72
            preview_at = min(n - 1, int(n * frac))
            for k in range(n):
                b_fr = bf_list[min(k, len(bf_list) - 1)]
                a_fr = af_list[min(k, len(af_list) - 1)]
                b_img = _read_img(fb, b_fr, w, h, before_data['frame_bytes'])
                a_img = _read_img(fa, a_fr, w, h, after_data['frame_bytes'])

                canvas = Image.new('RGB', (out_w, out_h), (13, 18, 30))
                canvas.paste(b_img, (0, top_h))
                canvas.paste(a_img, (w + div_w, top_h))
                draw = ImageDraw.Draw(canvas)

                # Center divider
                draw.rectangle([w, 44, w + div_w - 1, out_h - 1], fill=(71, 85, 105))

                # Top title
                tb = draw.textbbox((0, 0), title, font=font_title)
                draw.text(((out_w - (tb[2] - tb[0])) // 2, 11), title, fill=(248, 250, 252), font=font_title)

                # Left sub-banner (BEFORE)
                draw.rectangle([0, 44, w - 1, top_h - 1], fill=(69, 17, 26))
                draw.rectangle([0, 44, w - 1, 47], fill=(239, 68, 68))
                nx = _draw_pill(draw, 10, 55, 'BEFORE · v1.0.1-T', (220, 38, 38), (255, 255, 255), font_pill)
                draw.text((nx + 4, 57), b_desc, fill=(254, 226, 226), font=font_desc)

                # Right sub-banner (AFTER)
                rx0 = w + div_w
                draw.rectangle([rx0, 44, out_w - 1, top_h - 1], fill=(11, 56, 42))
                draw.rectangle([rx0, 44, out_w - 1, 47], fill=(34, 197, 94))
                nx = _draw_pill(draw, rx0 + 10, 55, 'AFTER · FIXED', (22, 163, 74), (255, 255, 255), font_pill)
                draw.text((nx + 4, 57), a_desc, fill=(220, 252, 231), font=font_desc)

                # Bottom telemetry strips
                by = top_h + h
                draw.line([(0, by), (out_w, by)], fill=(51, 65, 85), width=1)
                _draw_state_strip(draw, 0, by, w, b_fr, phase, False, font_pill)
                _draw_state_strip(draw, rx0, by, w, a_fr, phase, True, font_pill)

                if k == preview_at:
                    p_path = Path(out_dir) / f'preview-step{act_i}-{phase}.png'
                    canvas.save(p_path)
                    previews[phase] = str(p_path)

                proc.stdin.write(canvas.tobytes())
                total += 1

    _close_ffmpeg(proc)
    return dict(path=str(out_path), frames=total, duration_sec=round(total / float(fps), 2),
                resolution=f'{out_w}x{out_h}',
                size_mb=round(out_path.stat().st_size / (1024 * 1024), 2),
                previews=previews)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--before-dir', required=True)
    ap.add_argument('--after-dir', required=True)
    ap.add_argument('--out-dir', required=True)
    ap.add_argument('--fps', type=int, default=20)
    args = ap.parse_args()

    out_dir = Path(args.out_dir).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)
    ffmpeg = _find_ffmpeg()

    before_data = _load_run(args.before_dir)
    after_data = _load_run(args.after_dir)

    res_before = _compose_single(ffmpeg, before_data, out_dir / 'before-v1.0.1-T.mp4', is_after=False, fps=args.fps)
    res_after = _compose_single(ffmpeg, after_data, out_dir / 'after-fixed.mp4', is_after=True, fps=args.fps)
    res_sbs = _compose_side_by_side(ffmpeg, before_data, after_data, out_dir, fps=args.fps)

    manifest = dict(before=res_before, after=res_after, side_by_side=res_sbs)
    (out_dir / 'videos.json').write_text(json.dumps(manifest, indent=2), encoding='utf-8')
    print(json.dumps(manifest, indent=2))


if __name__ == '__main__':
    main()
