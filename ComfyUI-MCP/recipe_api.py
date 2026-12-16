"""
recipe_api.py - Schnittstelle fuer eigenstaendige Rezepte (recipes/<name>/recipe.py).

Ein Rezept mit eigenem Verhalten nutzt NUR diese Funktionen, nie comfy_mcp.py direkt.
Jeder Hook in recipe.py bekommt dieses Modul als ersten Parameter (api). Anleitung: recipes/README.md

comfy_mcp.py ruft beim Start bind() auf; vorher sind die Funktionen nicht nutzbar.
"""
import json
import os
import random
import re
import time
import urllib.parse

_c = None   # comfy_mcp (der laufende Kern)


def bind(core):
    global _c
    _c = core


# ---------------------------------------------------------------- Protokoll und Ordner

def log(*args):
    """Zeile ins Protokoll des Bild-MCP."""
    _c.log(*args)


def warn(*args):
    _c.warn(*args)


def comfy_dir():
    """Ordner der ComfyUI-Installation (darin models, custom_nodes, input, output)."""
    return _c.COMFY_DIR


def output_dir(args):
    """Zielordner fuer fertige Dateien: save_to aus den Werkzeug-Parametern, sonst der Bilder-Ordner."""
    return _c._save_dir(args)


def unique_path(folder, base, ext):
    """Freier Dateiname folder/base_0001.ext (zaehlt hoch, ueberschreibt nichts)."""
    os.makedirs(folder, exist_ok=True)
    for i in range(1, 100000):
        p = os.path.join(folder, f"{base}_{i:04d}.{ext.lstrip('.')}")
        if not os.path.exists(p):
            return p
    raise RuntimeError(f"Kein freier Dateiname fuer {base} in {folder}.")


def timeout(high=False):
    """Zeitlimit in Sekunden aus settings.json (high = fuer lange Auftraege)."""
    return _c.HIRES_TIMEOUT if high else _c.TIMEOUT_SEC


# ---------------------------------------------------------------- Workflow

def load_workflow(r, fname=None):
    """workflow.json (oder fname) aus dem Rezept-Ordner, mit den Sampler-Werten aus dem Manager."""
    return _c.load_wf(r, fname or r.get("workflow", "workflow.json"))


_PH = re.compile(r"%([A-Z][A-Z0-9_]*)(?::([^%]*))?%")


def default_value(text):
    """Standardwert aus %NAME:wert% als Zahl, Wahrheitswert oder Text."""
    t = (text or "").strip()
    if t.lower() in ("true", "false"):
        return t.lower() == "true"
    try:
        return int(t)
    except ValueError:
        try:
            return float(t)
        except ValueError:
            return t


def fill(wf, values):
    """Platzhalter ersetzen: values = {"PROMPT": "...", "SEED": 5}.
    %NAME% oder %NAME:standard% (Standard gilt, wenn values den Namen nicht hat oder None ist).
    Ein Eingang, der nur aus dem Platzhalter besteht, bekommt den Wert mit seinem Typ (Zahl bleibt Zahl);
    in laengeren Texten wird er als Text eingesetzt. Platzhalter ohne Wert und ohne Standard -> Fehler."""
    left = set()

    def value(m):
        v = values.get(m.group(1))
        if v is None and m.group(2) is not None:
            v = default_value(m.group(2))
        if v is None:
            left.add(m.group(0))
        return v

    for node in wf.values():
        inputs = node.get("inputs", {}) if isinstance(node, dict) else {}
        for key, val in list(inputs.items()):
            if not isinstance(val, str) or "%" not in val:
                continue
            whole = _PH.fullmatch(val)
            if whole:
                v = value(whole)
                inputs[key] = val if v is None else v
            else:
                inputs[key] = _PH.sub(lambda m: m.group(0) if value(m) is None else str(value(m)), val)
    if left:
        raise RuntimeError("Platzhalter ohne Wert im Workflow: " + ", ".join(sorted(left)))
    return wf


def missing(r, wf=None):
    """Was fuer das Rezept noch fehlt (Modelldateien, Zusatz-Nodes), als Liste von Texten; leer = bereit."""
    return _c.missing_files(wf if wf is not None else load_workflow(r))


def random_seed(maximum=2**31 - 1):
    return random.randint(0, maximum)


# ---------------------------------------------------------------- Eingabebilder

def resolve_image(value):
    """Parameter image (Pfad, upload:<name>, Link, Base64) -> Pfad auf diesem PC.
    Bei Werkzeug-Parametern namens image/image2 ist das schon geschehen."""
    return _c.resolve_image(value)


def comfy_input(path):
    """Bild nach ComfyUI\\input legen (Transparenz wird weiss) -> (Dateiname fuer LoadImage, (Breite, Hoehe))."""
    return _c.prepare_image(path)


# ---------------------------------------------------------------- Ausfuehren

def run_workflow(r, wf, args=None, high=False, note=""):
    """Workflow an ComfyUI schicken und warten. Zeigt Rezept und Zustand im Tray-Programm an.
    Rueckgabe: outputs aus /history ({knoten_id: {"images": [...], "text": [...], ...}})."""
    stat = {"recipe": r["name"], "area": r.get("area", ""), "variant": note or r.get("workflow", "workflow.json"),
            "start": time.time()}
    _c.write_status(state="running", **stat)
    try:
        out = _c._comfy_run(wf, timeout(high))
    except Exception as e:
        _c.write_status(state="error", end=time.time(), error=str(e)[:300], **stat)
        raise
    _c.write_status(state="done", end=time.time(), **stat)
    return out


def output_texts(outputs):
    """Alle Texte der Ausgabe-Knoten (z. B. PreviewAny), in Knoten-Reihenfolge."""
    return [t for _, o in sorted(outputs.items()) for t in (o.get("text") or []) if isinstance(t, str)]


def output_files(outputs):
    """Dateien der Ausgabe-Knoten (SaveImage usw.) als [{"filename", "subfolder", "type"}]."""
    return [f for _, o in sorted(outputs.items()) for f in (o.get("images") or [])]


def read_output(filename, subfolder="", kind="output"):
    """Datei aus dem Ausgabe-Ordner von ComfyUI als Bytes (funktioniert auch, wenn ComfyUI auf einem anderen PC laeuft).
    filename darf ein voller Pfad sein, den ein Knoten als Text gemeldet hat: dann zaehlt nur der Name."""
    q = urllib.parse.urlencode({"filename": os.path.basename(filename.replace("\\", "/")),
                                "subfolder": subfolder, "type": kind})
    return _c.http("GET", "/view?" + q, timeout=120, raw=True)


# ---------------------------------------------------------------- Ergebnis fuer den Chat

def text_result(lines, files=()):
    """Antwort des Werkzeugs: Textzeilen, dazu 'Gespeichert:' mit den Dateien (der Chat macht daraus Links)."""
    lines = list(lines)
    if files:
        lines.append("Gespeichert:\n" + "\n".join(files))
    return [{"type": "text", "text": "\n".join(lines)}]


def image_result(path):
    """Bild (PNG/JPG/WebP) als Vorschau fuer den Chat."""
    import base64
    with open(path, "rb") as fh:
        raw = fh.read()
    data = _c._chat_image(raw)
    ext = os.path.splitext(path)[1].lower().lstrip(".")
    mime = "image/png" if data is not raw or ext == "png" else "image/" + ext.replace("jpg", "jpeg")
    return {"type": "image", "mimeType": mime, "data": base64.b64encode(data).decode("ascii")}


def param(name, kind="string", description="", enum=None):
    """Kurzform fuer einen Werkzeug-Parameter im inputSchema."""
    p = {"type": kind, "description": description}
    if enum:
        p["enum"] = list(enum)
    return p


def common_param(name):
    """Fertige Beschreibung eines Standard-Parameters: image, image2, seed, save_to, negative, prompt."""
    src = _c.OPT_PROPS if name in _c.OPT_PROPS else _c.BASE_PROPS
    return json.loads(json.dumps(src[name]))
