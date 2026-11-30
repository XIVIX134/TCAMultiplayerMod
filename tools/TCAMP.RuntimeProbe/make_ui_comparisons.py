"""Generate crisp side-by-side BEFORE vs. AFTER comparison PNGs for the UI redesign."""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

WORKSPACE = Path(__file__).resolve().parent.parent.parent
BASE = WORKSPACE / "artifacts" / "ui-redesign"
BEFORE_DIR = BASE / "before"
AFTER_DIR = BASE / "after"
OUT_DIR = BASE / "comparisons"
OUT_DIR.mkdir(parents=True, exist_ok=True)

SCREENS = [
    ("01-mp-hub.png", "Multiplayer Hub"),
    ("02-host-setup.png", "Host Game Setup"),
    ("03-direct-connect.png", "Direct Connect"),
    ("04-steam-browser.png", "Steam Lobby Browser"),
    ("05-lobby-dogfight.png", "Multiplayer Lobby — Team Dogfight"),
    ("06-lobby-campaign.png", "Multiplayer Lobby — Campaign Co-op"),
    ("07-mod-sync-review.png", "Mod Sync — Mismatch Review"),
    ("08-mod-sync-progress.png", "Mod Sync — Download Progress"),
    ("09-confirm-dialog.png", "Confirmation Dialog"),
    ("10-session-progress.png", "Joining Mission Progress"),
    ("11-respawn-overlay.png", "Respawn Overlay (With Live Points & Assists)"),
    ("12-mission-failed-overlay.png", "Campaign Mission Failed Screen"),
    ("13-ingame-hud-scoreboard.png", "In-Game HUD Chips & TAB Scoreboard"),
]


def load_font(size: int, bold: bool = False):
    candidates = [
        "C:/Windows/Fonts/consolab.ttf" if bold else "C:/Windows/Fonts/consola.ttf",
        "C:/Windows/Fonts/segoeuib.ttf" if bold else "C:/Windows/Fonts/segoeui.ttf",
        "C:/Windows/Fonts/arialbd.ttf" if bold else "C:/Windows/Fonts/arial.ttf",
    ]
    for path in candidates:
        if Path(path).exists():
            return ImageFont.truetype(path, size)
    return ImageFont.load_default()


def build_side_by_side(before_path: Path, after_path: Path, title: str, out_path: Path):
    img_b = Image.open(before_path).convert("RGB")
    img_a = Image.open(after_path).convert("RGB")

    # For wide 2-peer live HUD strips, zoom cleanly onto the Host live view pane
    # so the HUD chips and TAB scoreboard are crisp and directly readable side-by-side.
    if img_b.width / max(1, img_b.height) > 2.2:
        half_w = img_b.width // 2
        img_b = img_b.crop((0, int(img_b.height * 0.08), half_w, int(img_b.height * 0.88)))
    if img_a.width / max(1, img_a.height) > 2.2:
        half_w = img_a.width // 2
        img_a = img_a.crop((0, int(img_a.height * 0.08), half_w, int(img_a.height * 0.88)))

    # Normalize to crisp 960px per side
    target_w = 960
    ratio_b = img_b.height / img_b.width
    ratio_a = img_a.height / img_a.width
    target_h = int(round(target_w * max(ratio_b, ratio_a)))
    img_b = img_b.resize((target_w, target_h), Image.Resampling.LANCZOS)
    img_a = img_a.resize((target_w, target_h), Image.Resampling.LANCZOS)

    pad = 16
    top_h = 54
    sub_h = 34
    total_w = target_w * 2 + pad * 3
    total_h = top_h + sub_h + target_h + pad * 2

    canvas = Image.new("RGB", (total_w, total_h), (6, 12, 9))
    draw = ImageDraw.Draw(canvas)

    f_title = load_font(24, bold=True)
    f_tag = load_font(17, bold=True)

    # Top title bar
    draw.rectangle([0, 0, total_w, top_h], fill=(8, 22, 14))
    draw.line([0, top_h - 1, total_w, top_h - 1], fill=(0, 255, 100), width=2)
    draw.text((pad, 13), title.upper(), fill=(0, 255, 100), font=f_title)

    # BEFORE header pill + frame
    bx = pad
    by = top_h + pad // 2
    draw.rectangle([bx, by, bx + target_w, by + sub_h - 4], fill=(42, 12, 12), outline=(255, 88, 80), width=1)
    draw.text((bx + 14, by + 6), "BEFORE  (ORIGINAL MOD UI)", fill=(255, 110, 102), font=f_tag)

    # AFTER header pill + frame
    ax = pad * 2 + target_w
    draw.rectangle([ax, by, ax + target_w, by + sub_h - 4], fill=(10, 44, 26), outline=(0, 255, 100), width=1)
    draw.text((ax + 14, by + 6), "AFTER  (REDESIGNED NATIVE TCA UI)", fill=(0, 255, 100), font=f_tag)

    iy = by + sub_h
    canvas.paste(img_b, (bx, iy))
    canvas.paste(img_a, (ax, iy))

    draw.rectangle([bx - 1, iy - 1, bx + target_w, iy + target_h], outline=(110, 45, 45), width=2)
    draw.rectangle([ax - 1, iy - 1, ax + target_w, iy + target_h], outline=(0, 220, 90), width=2)

    canvas.save(out_path, optimize=True)
    print(f"  [CMP] {out_path.name} ({total_w}x{total_h})")


def main():
    built = []
    for fname, title in SCREENS:
        bp = BEFORE_DIR / fname
        ap = AFTER_DIR / fname
        if not bp.exists() or not ap.exists():
            print(f"  [SKIP] {fname}: before={bp.exists()}, after={ap.exists()}")
            continue
        out = OUT_DIR / f"compare-{fname}"
        build_side_by_side(bp, ap, title, out)
        built.append(out)
    print(f"Generated {len(built)} Before/After comparison PNGs -> {OUT_DIR}")


if __name__ == "__main__":
    main()
