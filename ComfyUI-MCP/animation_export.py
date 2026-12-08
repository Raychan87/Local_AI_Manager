"""
animation_export.py - fertige Einzelbilder (RGBA, freigestellt) als animierter Sticker speichern.

Wird vom Bild-MCP (comfy_mcp.py, Werkzeug animation_sticker) aufgerufen.

Ausgabe: genau eine Datei (512 x 512 px, transparent, Endlosschleife) in einem dieser Formate; die Angaben fuer
"Prompt anzeigen" im Chat stehen als Textmarke in der Datei.
  webm  Telegram-Videosticker: VP9 mit Alpha, hoechstens 3 s, 30 Bilder/s und 256 KB (braucht ffmpeg)
  webp  animiertes WebP, z. B. WhatsApp (hoechstens 500 KB)
  gif   ueberall abspielbar, harte Kanten
"""
import os
import shutil
import subprocess
import tempfile

from PIL import Image

SIZE = 512
TELEGRAM_MAX = 256 * 1024
WEBP_MAX = 500 * 1024


def find_ffmpeg(hint=None):
    """ffmpeg suchen: Einstellung, Local_AI\\Tools\\ffmpeg (Windows), sonst PATH (Linux: Systempaket)."""
    here = os.path.dirname(os.path.abspath(__file__))
    candidates = [hint, os.path.join(here, "..", "Tools", "ffmpeg", "bin", "ffmpeg.exe"),
                  os.path.join(here, "..", "Tools", "ffmpeg", "ffmpeg.exe"), shutil.which("ffmpeg")]
    for c in candidates:
        if c and os.path.isfile(c):
            return os.path.normpath(c)
    return None


def fit_frames(frames, size=SIZE):
    """Gemeinsamer Ausschnitt aller Bilder (die Figur springt nicht), eingepasst in size x size."""
    box = None
    for f in frames:
        b = f.getchannel("A").getbbox()
        if b:
            box = b if box is None else (min(box[0], b[0]), min(box[1], b[1]), max(box[2], b[2]), max(box[3], b[3]))
    if box:
        frames = [f.crop(box) for f in frames]
    w, h = frames[0].size
    k = size / float(max(w, h))
    nw, nh = max(1, round(w * k)), max(1, round(h * k))
    out = []
    for f in frames:
        c = Image.new("RGBA", (size, size), (0, 0, 0, 0))
        c.alpha_composite(f.resize((nw, nh), Image.LANCZOS), ((size - nw) // 2, (size - nh) // 2))
        out.append(c)
    return out


def _durations(n, fps):
    """Anzeigedauer je Bild in ms, so verteilt, dass die Summe stimmt (GIF/WebP rechnen in ganzen bzw. 10-ms-Schritten)."""
    step = 10
    marks = [round(i * 1000.0 / fps / step) * step for i in range(n + 1)]
    return [max(step, marks[i + 1] - marks[i]) for i in range(n)]


def _webm(frames, fps, target, ffmpeg, tag=None):
    """VP9 mit Alpha; Qualitaet schrittweise senken, bis die Datei unter 256 KB liegt. Gibt den CRF zurueck (None = zu gross)."""
    with tempfile.TemporaryDirectory() as tmp:
        for i, fr in enumerate(frames):
            fr.save(os.path.join(tmp, f"{i:04d}.png"), compress_level=1)
        for crf in (24, 30, 36, 42, 48, 54, 63):
            cmd = [ffmpeg, "-y", "-loglevel", "error", "-framerate", str(fps), "-i", os.path.join(tmp, "%04d.png"),
                   "-c:v", "libvpx-vp9", "-pix_fmt", "yuva420p", "-b:v", "0", "-crf", str(crf),
                   "-auto-alt-ref", "0", "-an"] + (["-metadata", "comment=" + tag] if tag else []) + [target]
            subprocess.run(cmd, check=True)
            if os.path.getsize(target) <= TELEGRAM_MAX:
                return crf
    return None


def _webp(frames, fps, target, extra=None):
    """Animiertes WebP unter 500 KB: erst Qualitaet (Farbe und Transparenz) senken, notfalls jedes zweite Bild weglassen."""
    for use in (frames, frames[::2]):
        rate = fps * len(use) / len(frames)
        for q, qa in ((85, 90), (70, 75), (55, 60), (40, 50), (25, 40)):
            use[0].save(target, "WEBP", save_all=True, append_images=use[1:], duration=_durations(len(use), rate),
                        loop=0, quality=q, alpha_quality=qa, method=4, **(extra or {}))
            if os.path.getsize(target) <= WEBP_MAX:
                return q, len(use) < len(frames)
    return None, True


def _gif_frame(fr):
    alpha = fr.getchannel("A")
    p = fr.convert("RGB").convert("P", palette=Image.ADAPTIVE, colors=255)
    p.paste(255, Image.eval(alpha, lambda a: 255 if a <= 128 else 0))
    p.info["transparency"] = 255
    return p


def export(frames, fps, fmt, folder, base, ffmpeg=None, tag=None):
    """frames: Liste RGBA-Bilder einer Schleife (ohne doppeltes Endbild), fmt: "webp", "webm" oder "gif".
    Gibt (pfad, [Hinweise], (mime, bytes) als Vorschau fuer den Chat) zurueck."""
    if not frames:
        raise ValueError("keine Einzelbilder")
    frames = fit_frames(frames)
    os.makedirs(folder, exist_ok=True)
    seconds = len(frames) / float(fps)
    notes = [f"{len(frames)} Bilder, {fps} Bilder/s, {seconds:.1f} s, {SIZE} x {SIZE} px"]
    if fmt == "webm" and not find_ffmpeg(ffmpeg):
        notes.append("ffmpeg fehlt (Local AI Manager -> Updates; Linux: sudo apt install ffmpeg), daher WebP statt WEBM.")
        fmt = "webp"
    target = os.path.join(folder, base + "." + fmt)
    extra = {}
    if tag:
        exif = Image.Exif()
        exif[0x010E] = tag
        extra["exif"] = exif.tobytes()
    if fmt == "webm":
        crf = _webm(frames, min(30, fps), target, find_ffmpeg(ffmpeg), tag)
        kb = os.path.getsize(target) // 1024
        notes.append(f"WEBM {kb} KB" + ("" if crf else " - UEBER 256 KB, fuer Telegram zu gross")
                     + (" - laenger als 3 s, fuer Telegram zu lang" if seconds > 3.0 else ""))
        # der Chat kann WEBM nicht als Bild zeigen: bewegte WebP-Vorschau, wird nicht gespeichert
        with tempfile.TemporaryDirectory() as tmp:
            view = os.path.join(tmp, "preview.webp")
            _webp(frames, fps, view)
            with open(view, "rb") as f:
                return target, notes, ("image/webp", f.read())
    if fmt == "gif":
        gif = [_gif_frame(x) for x in frames]
        gif[0].save(target, save_all=True, append_images=gif[1:], duration=_durations(len(gif), fps), loop=0,
                    transparency=255, disposal=2, optimize=False, **({"comment": tag.encode("ascii")} if tag else {}))
        notes.append(f"GIF {os.path.getsize(target) // 1024} KB")
    else:
        q, halved = _webp(frames, fps, target, extra)
        kb = os.path.getsize(target) // 1024
        notes.append(f"WebP {kb} KB" + (" (jedes zweite Bild)" if halved and q else "")
                     + ("" if q else " - UEBER 500 KB, fuer WhatsApp zu gross"))
    with open(target, "rb") as f:
        return target, notes, ("image/" + fmt, f.read())
