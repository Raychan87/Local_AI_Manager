"""
Rezept omnilottie-tgs_sticker-normal: animierter Telegram-Sticker (TGS) mit OmniLottie.

Ablauf: OmniLottie (ComfyUI_OmniLottie) erzeugt aus Beschreibung oder Bild eine Lottie-Datei im Ausgabe-Ordner von
ComfyUI und meldet ihren Pfad (PreviewAny). Daraus wird hier ein TGS: 512 x 512, 60 Bilder/s, hoechstens 3 s,
Zahlen gerundet, gzip. Telegram nimmt TGS nur bis 64 KB.

Hooks (siehe recipes/README.md): tool() baut das Werkzeug sticker_tgs, run() fuehrt es aus.
"""
import gzip
import json
import os
import time

TOOL = "sticker_tgs"
SIZE = 512          # Telegram: Flaeche 512 x 512
FPS = 60            # Telegram: 60 Bilder/s
MAX_FRAMES = 180    # Telegram: hoechstens 3 Sekunden
MAX_BYTES = 64 * 1024
SEED_MAX = 2**31 - 1   # der Knoten nimmt nur int32
QUALITY = {   # Werte aus dem Beispiel-Workflow der Erweiterung
    "fast": {"CANDIDATES": 1, "STOP_ON_EOS": False},
    "normal": {"CANDIDATES": 4, "STOP_ON_EOS": True},
    "best": {"CANDIDATES": 8, "STOP_ON_EOS": False},
}


def tool(api, r):
    lines = [r.get("usage", ""), "",
             "Ohne image: Text-zu-Lottie. Mit image: das Bild (z. B. ein freigestellter Sticker aus image_sticker, "
             "Pfad aus 'Gespeichert:') wird als Vektor-Animation nachgebaut; prompt beschreibt dann Motiv und Bewegung.",
             "Prompt-Regeln: " + r.get("prompt_hint", ""),
             "Ergebnis ist stilisiert (flaechige Vektorgrafik), keine genaue Kopie einer Figur. "
             "Dauert inkl. Laden ca. 1-5 Minuten (Modell ca. 8,5 GB). Waehrend der Erzeugung keine weiteren Anfragen.",
             "Danach dem Nutzer Seed, Laenge, Dateigroesse und die Dateien (TGS, Lottie-JSON) nennen."]
    return {"name": TOOL, "description": "\n".join(lines),
            "inputSchema": {"type": "object", "required": ["prompt"], "properties": {
                "prompt": api.param("prompt", description="Motiv und Bewegung, Englisch"),
                "image": api.common_param("image"),
                "quality": api.param("quality", description="fast = 1 Versuch; normal = 4 Versuche, bester gewinnt "
                                     "(Standard); best = 8 Versuche, langsam", enum=QUALITY),
                "seed": api.common_param("seed"),
                "save_to": api.common_param("save_to"),
            }}}


def run(api, r, args):
    started = time.time()
    prompt = (args.get("prompt") or "").strip()
    if not prompt:
        raise RuntimeError("Bitte Motiv und Bewegung beschreiben (Parameter prompt, Englisch).")
    image = args.get("image")
    fname = r["workflow"] if image else r["workflow_text"]
    wf = api.load_workflow(r, fname)
    missing = api.missing(r, wf)
    if missing:
        raise RuntimeError(f"Rezept {r['name']}: es fehlt noch: " + "; ".join(missing))
    quality = str(args.get("quality") or "normal").strip().lower()
    if quality not in QUALITY:
        raise RuntimeError("quality: fast, normal oder best")
    seed = int(args["seed"]) % (SEED_MAX + 1) if args.get("seed") not in (None, "") else api.random_seed(SEED_MAX)
    values = dict(QUALITY[quality], PROMPT=prompt, SEED=seed)
    if image:
        values["IMAGE"] = api.comfy_input(image)[0]
    api.fill(wf, values)

    outputs = api.run_workflow(r, wf, args, note=fname)
    paths = [t for t in api.output_texts(outputs) if t.strip().lower().endswith(".json")]
    if not paths:
        raise RuntimeError("OmniLottie hat keine Lottie-Datei gemeldet: " + json.dumps(outputs)[:300])
    lottie = json.loads(api.read_output(paths[0].strip()).decode("utf-8"))

    tgs, info, hints = to_tgs(lottie)
    folder = api.output_dir(args)
    p_tgs = api.unique_path(folder, "tgs_sticker", "tgs")
    p_json = p_tgs[:-4] + ".json"
    with open(p_tgs, "wb") as fh:
        fh.write(tgs)
    with open(p_json, "w", encoding="utf-8") as fh:   # Lottie zum Ansehen (z. B. lottiefiles.com/preview)
        json.dump(lottie, fh, ensure_ascii=False, separators=(",", ":"))
    api.log(f"TGS gespeichert: {p_tgs} ({len(tgs)} Bytes)")

    lines = [f"Fertig nach {int(time.time() - started)}s.",
             f"Rezept: {r['name']} ({'Bild zu Lottie' if image else 'Text zu Lottie'}, Qualitaet {quality})",
             f"Seed: {seed}", info]
    if image:
        lines.append(f"Vorlage: {image}")
    if hints:
        lines.append("Hinweis: " + " | ".join(hints))
    lines.append("Telegram: im Bot @Stickers mit /newanimated ein Set anlegen und die .tgs als Datei senden.")
    return api.text_result(lines, [p_tgs, p_json])


# ---------------------------------------------------------------- Lottie -> TGS

def to_tgs(lottie):
    """Lottie (dict, wird angepasst) -> (gzip-Bytes, Infozeile, Hinweise)."""
    for k in ("fr", "ip", "op", "w", "h", "layers"):
        if k not in lottie:
            raise RuntimeError(f"Lottie-Datei unvollstaendig: Feld '{k}' fehlt.")
    if not lottie["layers"]:
        raise RuntimeError("Lottie-Datei ohne Ebenen (leere Animation) - anderen Seed oder quality=best versuchen.")
    if any(isinstance(a, dict) and "p" in a and "layers" not in a for a in lottie.get("assets") or []):
        raise RuntimeError("Lottie enthaelt Rasterbilder; Telegram nimmt nur reine Vektor-Animationen.")
    hints = []
    fr = float(lottie["fr"]) or FPS
    if fr != FPS:
        _retime(lottie, FPS / fr)
        lottie["fr"] = FPS
    if lottie["op"] - lottie["ip"] > MAX_FRAMES:
        hints.append(f"auf 3 s gekuerzt (war {(lottie['op'] - lottie['ip']) / FPS:.1f} s)")
        lottie["op"] = lottie["ip"] + MAX_FRAMES
    if (lottie["w"], lottie["h"]) != (SIZE, SIZE):
        _fit(lottie)
    lottie["tgs"] = 1
    data = b""
    for digits in (3, 2, 1):   # erst fein runden; zu gross -> grober
        text = json.dumps(_rounded(lottie, digits), ensure_ascii=False, separators=(",", ":"))
        data = gzip.compress(text.encode("utf-8"), compresslevel=9, mtime=0)
        if len(data) <= MAX_BYTES:
            break
    if len(data) > MAX_BYTES:
        hints.append(f"{len(data) // 1024} KB - zu gross fuer Telegram (max. 64 KB); quality=fast oder einfacheres Motiv")
    seconds = (lottie["op"] - lottie["ip"]) / FPS
    info = f"TGS: {SIZE}x{SIZE}, {FPS} Bilder/s (Modell: {fr:g}), {seconds:.1f} s, {len(data) / 1024:.1f} KB"
    return data, info, hints


def _retime(o, f, root=True):
    """Alle Zeiten (Ebenen ip/op/st, Keyframes t) mit f malnehmen."""
    if isinstance(o, list):
        for x in o:
            _retime(x, f, False)
        return
    if not isinstance(o, dict):
        return
    if root or ("ty" in o and "ip" in o and "op" in o):   # Wurzel oder Ebene
        for k in ("ip", "op", "st"):
            if isinstance(o.get(k), (int, float)):
                o[k] = o[k] * f
    if o.get("a") == 1 and isinstance(o.get("k"), list):   # animierte Eigenschaft
        for kf in o["k"]:
            if isinstance(kf, dict) and isinstance(kf.get("t"), (int, float)):
                kf["t"] = kf["t"] * f
    for k, v in o.items():
        if isinstance(v, (dict, list)) and k not in ("ip", "op", "st"):
            _retime(v, f, False)


def _fit(lottie):
    """Andere Flaeche als 512 x 512: alle Ebenen an eine unsichtbare Eltern-Ebene haengen, die skaliert und mittig setzt."""
    w, h = float(lottie["w"]), float(lottie["h"])
    s = min(SIZE / w, SIZE / h)
    layers = lottie["layers"]
    used = {l.get("ind") for l in layers if isinstance(l.get("ind"), int)}
    nxt = max(used | {0}) + 1
    for l in layers:   # Ebenen ohne Nummer koennen keine Eltern-Ebene haben
        if not isinstance(l.get("ind"), int):
            l["ind"], nxt = nxt, nxt + 1
    holder = nxt
    for l in layers:
        if "parent" not in l:
            l["parent"] = holder
    layers.append({"ddd": 0, "ind": holder, "ty": 3, "nm": "tgs_fit", "sr": 1, "ao": 0, "bm": 0, "st": 0,
                   "ip": lottie["ip"], "op": lottie["op"],
                   "ks": {"o": {"a": 0, "k": 100}, "r": {"a": 0, "k": 0}, "a": {"a": 0, "k": [0, 0, 0]},
                          "p": {"a": 0, "k": [(SIZE - w * s) / 2, (SIZE - h * s) / 2, 0]},
                          "s": {"a": 0, "k": [s * 100, s * 100, 100]}}})
    lottie["w"] = lottie["h"] = SIZE


def _rounded(o, digits):
    if isinstance(o, float):
        r = round(o, digits if abs(o) < 1 else max(1, digits - 1))
        return int(r) if r == int(r) else r
    if isinstance(o, list):
        return [_rounded(x, digits) for x in o]
    if isinstance(o, dict):
        return {k: _rounded(v, digits) for k, v in o.items()}
    return o
