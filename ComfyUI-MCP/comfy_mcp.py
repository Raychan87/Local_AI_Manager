"""
comfy_mcp.py 2.1 - MCP-Server fuer ComfyUI mit Rezept-Katalog.

Nur Python-Standardbibliothek (+ Pillow fuer Eingabebilder). Laeuft mit dem Python aus ComfyUI Portable.

Zwei Betriebsarten:
  python -I comfy_mcp.py                       stdio (ein Prozess je Programm, nur auf diesem PC)
  python -I comfy_mcp.py --http [--port 9294]  Dauerdienst ueber HTTP (startet der Local AI Manager mit llama-swap):
      POST /mcp        MCP "Streamable HTTP" (lange Bildauftraege mit Lebenszeichen als Event-Stream)
      POST /upload     Eingabebild hochladen (roh oder multipart) -> {"image": "upload:<name>"}
      POST /frames?name=..&count=12  Animation (GIF, WebP, MP4, WebM) roh -> {"frames": [{"data", "t"}], "duration"}
      GET  /images/..  fertige Dateien aus dem Bilder-Ordner herunterladen
      GET  /images/    Liste der fertigen Bilder (neueste zuerst; Bilder-Reiter des Chats)
      GET  /thumbs/..  Vorschaubild (JPEG, zwischengespeichert in <Bilder-Ordner>/.thumbs)
      POST /images/delete  {"path": ..., "siblings": true} Bild (mit Zusatzformaten) in den Papierkorb
      GET  /image-info/<pfad>  Prompt, Seed, Rezept usw. eines fertigen Bildes (Text-Block "lokalki" im PNG)
      GET  /image-props/<pfad> Eigenschaften der Datei: Format, Aufloesung, Groesse, Datum, Animation, Zusatzformate
      GET  /characters Figuren fuer die Karten im Chat; GET /characters/<name>/image Vorschau aus reference.png
      GET  /extras     Extras fuer die Karten im Chat; GET /extras/<name>/image Vorschau (von Civitai, zwischengespeichert)
      GET  /cards      private Zusatzkarten fuer den Chat aus cards.local.json (z. B. NSFW, nie im Repo)
      GET  /health     Lebenszeichen ohne Key (fuer den Local AI Manager)
    Schutz: API-Key aus LLAMA_SWAP_KEY als "Authorization: Bearer <Key>" oder Browser-Anmeldung (Passwort = Key).
    Ohne Key nur auf 127.0.0.1.

Aufbau neben diesem Skript:
  settings.json        Weg zu ComfyUI (route: llama-swap oder direct), Ordner, Zeitlimits
                       (rechner-eigene Werte/Key optional in settings.local.json, nicht im Repo)
  areas.json           Bereiche = ein MCP-Werkzeug je Bereich (image_anime, image_photo, ...; "kind": "animation"
                       = animierte Sticker, Werkzeug animation_sticker)
  animation_export.py  Einzelbilder einer Animation -> WEBM (Telegram), WebP (WhatsApp), GIF
  png_parameters.py    Text-Eintrag "parameters" (A1111-Format) in fertige PNGs; als Skript fuer alte Bilder
  comfy_workflows.py   Rezepte als Workflows fuer die Oberflaeche von ComfyUI (Ordner "Local AI" der Workflow-Liste)
  recipes/<name>/      ein Ordner je Rezept: recipe.json + workflow.json (ComfyUI-API-Format), optional recipe.py
                       (eigenes Werkzeug/Ablauf; nutzt nur recipe_api.py - Anleitung in recipes/README.md)
  characters/<name>/   Figuren (Charakter-LoRAs): character.json, optional reference.png
  extras/<name>/       Zusatz-LoRAs (Stil, Kleidung, Pose ...): extra.json
  ../Data/Images/      fertige Bilder (Ordner in settings.json, relativ zu diesem Skript)

Rezeptnamen: modell-zweck-stufe (z. B. illustrious-anime-high). Bindestrich trennt die Teile,
Unterstrich verbindet Woerter im Zweck. Der Parameter "recipe" nimmt den vollen Namen ODER
Namensteile ("illustrious", "illustrious high", "anima 4k").

Platzhalter in workflow.json (Werte als String):
  %PROMPT% %NEGATIVE% %DESCRIPTION%   Texte
  %IMAGE% %IMAGE2%                    Dateiname des Eingabebildes (wird nach ComfyUI\\input kopiert)
  %TARGET_W% %TARGET_H%               Endgroesse aus target_size (lange Seite) und Seitenverhaeltnis
  %EDIT_W% %EDIT_H%                   Bearbeitungsgroesse fuer Edit-Modelle (ca. 2 MP)
  %STRENGTH:0.3%                      Denoise des Nachschliffs, Zahl = Standard
  %CROP% %BACKGROUND%                 Bildausschnitt bzw. Hintergrundfarbe zum Freistellen
  %LENGTH%                            Animationen: Anzahl Bilder (4n+1, erstes = letztes Bild)
  seed / noise_seed                    bekommen alle denselben (zufaelligen oder angegebenen) Seed
"""
import base64
import collections
import colorsys
import itertools
import json
import math
import os
import random
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

HERE = os.path.dirname(os.path.abspath(__file__))
SERVER_INFO = {"name": "comfyui-recipes", "version": "2.1.0"}


# Protokoll (stderr; im Dienst schreibt der Manager es nach Data/Logs/comfy-mcp.log): nur Warnungen und Fehler.
# log() merkt sich normale Infos nur im Speicher (die letzten 50); erst warn()/error() schreibt sie als Vorgeschichte
# vor die Meldung. Ohne Probleme bleibt das Protokoll leer.
_log_buffer = collections.deque(maxlen=50)
_log_lock = threading.Lock()


def _log_text(args):
    return " ".join(str(a) for a in args)


def _log_flush():
    """Vorgeschichte schreiben (Aufruf mit _log_lock)."""
    for line in _log_buffer:
        print("[comfy-mcp]", line, file=sys.stderr)
    _log_buffer.clear()


def log(*args):
    """Info: nur im Speicher, bis eine Warnung oder ein Fehler kommt."""
    with _log_lock:
        _log_buffer.append(f"{time.strftime('%H:%M:%S')} {_log_text(args)}")


def _log_emit(kind, args):
    with _log_lock:
        _log_flush()
        print("[comfy-mcp]", time.strftime('%H:%M:%S'), kind, _log_text(args), file=sys.stderr, flush=True)


def warn(*args):
    _log_emit("WARNUNG:", args)


def error(*args):
    _log_emit("FEHLER:", args)


def _excepthook(kind, value, tb):   # Absturz: Vorgeschichte vor den Traceback
    with _log_lock:
        _log_flush()
    sys.__excepthook__(kind, value, tb)


def _thread_excepthook(a):
    with _log_lock:
        _log_flush()
    threading.__excepthook__(a)


sys.excepthook = _excepthook
threading.excepthook = _thread_excepthook


STATUS_FILE = os.path.join(HERE, "status.json")  # liest das Tray-Programm (Rezept, Zustand, Dauer)


def write_status(**values):
    values["updated"] = time.time()
    # im HTTP-Dienst schreiben mehrere Auftraege gleichzeitig: eigene Zwischendatei je Thread
    tmp =f"{STATUS_FILE}.{os.getpid()}-{threading.get_ident()}.tmp"
    for attempt in range(3):
        try:
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump(values, f, ensure_ascii=False)
            os.replace(tmp, STATUS_FILE)
            return
        except OSError as e:  # Datei kurz vom Tray gesperrt
            if attempt == 2:
                warn("status.json nicht geschrieben:", e)
            time.sleep(0.1)


def _load_json(path, default=None):
    try:
        with open(path, encoding="utf-8-sig") as f:
            return json.load(f)
    except FileNotFoundError:
        return default
    except ValueError as e:
        raise RuntimeError(f"{os.path.basename(path)} ist kein gueltiges JSON: {e}")


def _path(p, default):
    p = (p or default).replace("\\", os.sep).replace("/", os.sep)
    return p if os.path.isabs(p) else os.path.normpath(os.path.join(HERE, p))


def _save_dir(args):
    """Zielordner fuer fertige Bilder: save_to, wenn er sich auf diesem PC anlegen laesst, sonst OUTPUT_DIR.
    save_to kann von einem anderen Rechner stammen (z. B. ein Chat-Pfad vom Notebook), den es hier nicht gibt."""
    wanted = args.get("save_to")
    if wanted:
        try:
            os.makedirs(wanted, exist_ok=True)
            return wanted
        except OSError as e:
            warn("save_to nicht nutzbar:", wanted, e)
            args["_hints"] = args.get("_hints", []) + [
                f"Zielordner {wanted} gibt es auf dem Bild-PC nicht (Fehler: {e}), stattdessen im Bilder-Ordner gespeichert"]
    return OUTPUT_DIR


# ---------------------------------------------------------------- Einstellungen

S = _load_json(os.environ.get("COMFY_MCP_SETTINGS") or os.path.join(HERE, "settings.json"), {}) or {}


def _merge(base, new):
    for k, v in (new or {}).items():
        if isinstance(v, dict) and isinstance(base.get(k), dict):
            _merge(base[k], v)
        else:
            base[k] = v


# Rechner-eigene Werte (z. B. anderer Pfad auf dem Notebook) in settings.local.json - kommt nicht ins Git-Repo
_merge(S, _load_json(os.path.join(HERE, "settings.local.json"), {}) or {})
_C, _O = S.get("comfyui", {}), S.get("folders", {})

COMFY_DIR = os.environ.get("COMFY_DIR") or _path(_O.get("comfyui"), r"..\Tools\ComfyUI\ComfyUI")
COMFY_INPUT_DIR = os.path.join(COMFY_DIR, "input")
RECIPE_DIR = _path(_O.get("recipes"), "recipes")
CHARACTER_DIR = _path(_O.get("characters"), "characters")
EXTRA_DIR = _path(_O.get("extras"), "extras")
OUTPUT_DIR = os.environ.get("OUTPUT_DIR") or _path(_O.get("images"), r"..\Data\Images")
# Malen nach Zahlen direkt aus dem eigenen Knoten-Ordner (in ComfyUI steht nur eine Verknuepfung darauf)
PBN_DIR = os.path.join(HERE, "custom_nodes", "comfyui-paint-by-numbers")
if not os.path.isdir(PBN_DIR):
    PBN_DIR = os.path.join(COMFY_DIR, "custom_nodes", "comfyui-paint-by-numbers")

ROUTE = (os.environ.get("COMFY_ROUTE") or _C.get("route") or "llama-swap").lower()
if ROUTE == "direct":
    COMFY = (os.environ.get("COMFY_URL") or _C.get("direct_url") or "http://127.0.0.1:8188").rstrip("/")
    KEY = ""
else:
    SWAP_URL = (os.environ.get("SWAP_URL") or _C.get("llama_swap_url") or "http://127.0.0.1:9292").rstrip("/")
    COMFY = SWAP_URL + "/comfyui"
    # Key nur aus der Umgebung (setx LLAMA_SWAP_KEY ...) oder aus settings.local.json, nie aus settings.json
    KEY = (os.environ.get("SWAP_KEY") or os.environ.get(_C.get("api_key_env") or "LLAMA_SWAP_KEY")
           or _C.get("api_key") or "").strip()

# Key, mit dem sich Programme beim HTTP-Dienst anmelden (derselbe wie bei llama-swap)
MCP_KEY = (os.environ.get("SWAP_KEY") or os.environ.get(_C.get("api_key_env") or "LLAMA_SWAP_KEY")
           or _C.get("api_key") or "").strip()
HTTP_PORT = 9294

TIMEOUT_SEC = int(os.environ.get("TIMEOUT_SEC") or S.get("timeout_sec") or 900)
HIRES_TIMEOUT = max(TIMEOUT_SEC, int(S.get("timeout_high_sec") or 2400))
MAX_SIDE = int(S.get("max_side") or 8192)
EDIT_MP = float(S.get("edit_megapixel") or 2.0)

# Modellfamilie eines Rezepts (bestimmt, welche Figuren-LoRA passt)
FAMILIES = {"anima": "anima", "illustrious": "illustrious", "noobai": "illustrious", "nova": "illustrious",
            "wai": "illustrious", "pony": "pony", "lustify": "krea2"}   # Lustify ist ein Krea-2-Ableger

FORMATS = {"square": (1024, 1024), "portrait": (832, 1216), "landscape": (1216, 832),
           "16:9": (1344, 768), "9:16": (768, 1344), "21:9": (1536, 640)}
# deutsche und andere gebraeuchliche Namen bleiben gueltig
FORMAT_ALIAS = {"quadrat": "square", "quadratisch": "square", "1:1": "square",
                "hoch": "portrait", "hochformat": "portrait", "2:3": "portrait",
                "quer": "landscape", "querformat": "landscape", "3:2": "landscape",
                "breit": "16:9", "wide": "16:9", "wallpaper": "16:9", "handy": "9:16", "phone": "9:16",
                "ultrawide": "21:9", "panorama": "21:9"}


# ---------------------------------------------------------------- HTTP

def http(method, path, body=None, timeout=60, raw=False, data=None, ctype=None):
    if method == "POST" and path == "/prompt" and isinstance(body, dict):
        _make_room(body.get("prompt") or {})
    url = COMFY + path
    headers = {}
    if body is not None:
        data = json.dumps(body).encode("utf-8")
        headers["Content-Type"] = "application/json"
    elif data is not None and ctype:
        headers["Content-Type"] = ctype
    if KEY:
        headers["Authorization"] = "Bearer " + KEY
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            content = resp.read()
    except urllib.error.HTTPError as e:
        detail = e.read().decode("utf-8", "replace")[:500]
        raise RuntimeError(f"HTTP {e.code} bei {path}: {detail}")
    except urllib.error.URLError as e:
        raise RuntimeError(f"ComfyUI nicht erreichbar ({COMFY}, Weg '{ROUTE}'): {e.reason}")
    if raw:
        return content
    return json.loads(content.decode("utf-8")) if content else {}


# ---------------------------------------------------------------- Katalog

def load_areas():
    b = _load_json(os.path.join(HERE, "areas.json"), {}) or {}
    # private Bereiche (z. B. fuer gitignorierte Rezepte) - kommt nicht ins Git-Repo
    b.update(_load_json(os.path.join(HERE, "areas.local.json"), {}) or {})
    return b


RECIPES_LOCAL = os.path.join(HERE, "recipes.local.json")


def load_recipes_local():
    """Eigene Anpassungen aus dem Local AI Manager (nicht im Repo):
    {"<rezept>": {"disabled": true, "default": false, "prompt_hint": "...",
                  "nodes": {"workflow.json": {"19": {"steps": 30, "cfg": 4.0}}}}}"""
    return _load_json(RECIPES_LOCAL, {}) or {}


def load_recipes():
    recipes = {}
    if not os.path.isdir(RECIPE_DIR):
        return recipes
    local = load_recipes_local()
    for d in sorted(os.listdir(RECIPE_DIR)):
        if d.startswith("_"):   # _template = Kopiervorlage, kein Rezept
            continue
        rec_path = os.path.join(RECIPE_DIR, d, "recipe.json")
        if not os.path.isfile(rec_path):
            continue
        try:
            rec = _load_json(rec_path)
        except RuntimeError as e:
            warn(e)
            continue
        rec.setdefault("name", d)
        rec["_folder"] = os.path.join(RECIPE_DIR, d)
        override = local.get(rec["name"]) or {}
        rec["_nodes"] = override.get("nodes") or {}
        if override.get("styles"):   # eigene Stile (meist mit Extra-LoRA) zusaetzlich zu denen des Rezepts
            rec["styles"] = dict(rec.get("styles") or {}, **override["styles"])
            rec["_own_styles"] = sorted(override["styles"])
        if "default_style" in override:
            if override["default_style"]:
                rec["default_style"] = override["default_style"]
            else:
                rec.pop("default_style", None)
        if override.get("prompt_hint"):   # eigener Prompt-Hinweis aus dem Manager statt dem aus recipe.json
            rec["prompt_hint"] = override["prompt_hint"]
        if "default" in override:
            rec["default"] = bool(override["default"])
        if override.get("disabled"):   # ausgeschaltet = wie "geplant": nicht anbieten, nicht auswaehlen
            rec["_disabled"] = True
            rec["status"] = "planned"
        # eigenstaendige Rezepte: eigene Lade-Knoten und Zusatz-Nodes (fuer die Pruefung "was fehlt")
        for ct, (key, folder) in (rec.get("model_loaders") or {}).items():
            MODEL_DIRS.setdefault(ct, (key, (folder,)))
        for ct, folder in (rec.get("custom_nodes") or {}).items():
            CUSTOM_NODES.setdefault(ct, folder)
        rec["_module"] = recipe_module(rec)
        recipes[rec["name"]] = rec
    return recipes


_recipe_modules = {}   # Pfad -> (Aenderungszeit, Modul)


def recipe_module(rec):
    """recipes/<name>/recipe.py (Hooks eines eigenstaendigen Rezepts, siehe recipes/README.md) oder None."""
    path = os.path.join(rec["_folder"], "recipe.py")
    if not os.path.isfile(path):
        return None
    mtime = os.path.getmtime(path)
    cached = _recipe_modules.get(path)
    if cached and cached[0] == mtime:
        return cached[1]
    import importlib.util
    try:
        spec = importlib.util.spec_from_file_location("recipe_" + re.sub(r"\W", "_", rec["name"]), path)
        mod = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(mod)
    except Exception as e:   # ein kaputtes Rezept darf die anderen nicht aufhalten
        warn(f"{rec['name']}/recipe.py nicht geladen:", e)
        rec["_module_error"] = str(e)
        return None
    _recipe_modules[path] = (mtime, mod)
    return mod


def recipe_hook(r, name):
    """Hook-Funktion aus recipe.py (tool, run, post_process) oder None."""
    return getattr(r.get("_module"), name, None)


def _words(r):
    w = set(r["name"].replace("_", "-").split("-"))
    w |= {str(r.get("model", "")), str(r.get("tier", "")), TIER_ALIAS.get(r.get("tier"), "")}
    w |= set(str(r.get("purpose", "")).split("_"))
    w |= {a.lower() for a in r.get("aliases", [])}
    return {x.lower() for x in w if x}


# mobile = fuer Grafikkarten mit 6 GB (Notebook); nur auf Wunsch, nie als Standard
_TIER_ORDER = {"normal": 0, "high": 1, "fast": 2, "mobile": 4}
TIER_ALIAS = {"fast": "schnell", "mobile": "mobil"}   # deutsches Wort bleibt als Namensteil gueltig


def resolve(recipes, area, text, target_hint):
    """Rezept aus vollem Namen, altem Namen oder Namensteilen bestimmen."""
    pool = [r for r in recipes.values() if r.get("area") == area and r.get("status") != "planned"]
    if not text:
        if not pool:
            raise RuntimeError(f"Im Bereich '{area}' gibt es noch kein Rezept.")
        return sorted(pool, key=lambda r: (not r.get("default"), _TIER_ORDER.get(r.get("tier"), 3)))[0]
    t = text.strip().lower()
    for r in recipes.values():
        if t == r["name"].lower() or t in [a.lower() for a in r.get("old_names", [])]:
            return _guard(r, area)
    tokens = [x for x in re.split(r"[\s,\-_/+]+", t) if x]
    for i, tok in enumerate(tokens):
        m = re.fullmatch(r"(\d+(?:\.\d+)?)k", tok)
        if m:  # "4k" -> Stufe high + Zielgroesse
            target_hint["target_size"] = int(float(m.group(1)) * 1024)
            tokens[i] = "high"
    cands = [r for r in pool if all(tok in _words(r) for tok in tokens)]
    if not cands:  # auch in anderen Bereichen suchen (ausser NSFW)
        cands = [r for r in recipes.values() if r.get("status") != "planned" and not r.get("nsfw")
                 and all(tok in _words(r) for tok in tokens)]
    if not cands:
        raise RuntimeError(f"Kein Rezept passt zu '{text}'. Vorhanden in '{area}': "
                           + ", ".join(sorted(r["name"] for r in pool)))
    cands.sort(key=lambda r: (not r.get("default"), _TIER_ORDER.get(r.get("tier"), 3), r["name"]))
    return _guard(cands[0], area)


def _guard(r, area):
    if r.get("nsfw") and area != "nsfw":
        raise RuntimeError("NSFW-Rezepte gibt es nur ueber das Werkzeug image_nsfw, und nur auf ausdrueckliche Anfrage.")
    return r


# ---------------------------------------------------------------- Figuren (Charakter-LoRAs)

def load_characters():
    chars = {}
    if not os.path.isdir(CHARACTER_DIR):
        return chars
    for d in sorted(os.listdir(CHARACTER_DIR)):
        if d.startswith("_"):   # _beispiel = Vorlage
            continue
        p = os.path.join(CHARACTER_DIR, d, "character.json")
        if os.path.isfile(p):
            try:
                f = _load_json(p)
            except RuntimeError as e:
                warn(e)
                continue
            f.setdefault("name", d)
            f["_folder"] = os.path.join(CHARACTER_DIR, d)
            chars[f["name"].lower()] = f
    return chars


# Freie Person ohne Ordner und ohne LoRA (Karten "+ Maedchen"/"+ Junge" im Bild-Generator): girl_1, boy_2 ... Merkmale
# kommen ueber character_details. Sie bekommt wie eine LoRA-Figur einen eigenen Bereich und ihr eigenes Gesicht-Nachmalen.
FREE_FIGURE = re.compile(r"^(girl|boy)_(\d{1,2})$")


def find_character(name):
    chars = load_characters()
    n = str(name).strip().lower()
    for f in chars.values():
        if n == f["name"].lower() or n in [a.lower() for a in f.get("aliases", [])]:
            return f
    free = FREE_FIGURE.match(n)
    if free:
        return {"name": n, "display_name": f"Person {free.group(2)}", "gender": "female" if free.group(1) == "girl" else "male",
                "description": "", "loras": {}, "adult": True, "_free": True}
    raise RuntimeError(f"Figur '{name}' nicht gefunden. Vorhanden: {', '.join(chars) or 'keine'}")


# ---------------------------------------------------------------- Extras (Stil-, Kleidungs-, Pose-, Gebaeude-LoRAs ...)

EXTRA_KINDS = {"style": "Stil", "clothing": "Kleidung", "pose": "Pose", "action": "Aktion", "background": "Hintergrund",
               "building": "Gebaeude", "vehicle": "Fahrzeug", "object": "Objekt", "concept": "Konzept",
               "asset": "Asset", "other": "Sonstiges"}


def load_extras():
    """extras/<name>/extra.json: name, display_name, kind, description, tags (ohne LoRA), loras.<familie> = file/strength/trigger."""
    ex = {}
    if not os.path.isdir(EXTRA_DIR):
        return ex
    for d in sorted(os.listdir(EXTRA_DIR)):
        if d.startswith("_"):
            continue
        p = os.path.join(EXTRA_DIR, d, "extra.json")
        if os.path.isfile(p):
            try:
                x = _load_json(p)
            except RuntimeError as e:
                warn(e)
                continue
            x.setdefault("name", d)
            x["_folder"] = os.path.join(EXTRA_DIR, d)
            ex[x["name"].lower()] = x
    return ex


def find_extra(name):
    ex = load_extras()
    n = str(name).strip().lower()
    for x in ex.values():
        if n == x["name"].lower() or n in [a.lower() for a in x.get("aliases", [])]:
            return x
    raise RuntimeError(f"Extra '{name}' nicht gefunden. Vorhanden: {', '.join(ex) or 'keine'}")


def apply_extra(wf, r, x, strength=None, collect=None):
    """LoRA des Extras fuer die Familie des Rezepts einsetzen. Gibt die Ausloesewoerter (oder Ersatz-Tags) zurueck.
    collect: Liste statt Workflow - die LoRA gilt dann nur im Bereich einer Figur (Outfit-Extra bei getrennten Figuren)."""
    fam = family(r)
    lo = (x.get("loras") or {}).get(fam)
    if lo and lora_exists(lo["file"]):
        s = strength if strength is not None else lo.get("strength", 0.8)
        if collect is not None:
            collect.append((lo["file"], s))
        else:
            inject_lora(wf, lo["file"], s)
        return lo.get("trigger", "")
    if x.get("tags"):
        return x["tags"]
    matching = sorted(f for f, l in (x.get("loras") or {}).items() if lora_exists(l.get("file", "")))
    raise RuntimeError(f"Extra '{x['name']}' gibt es nicht fuer die Modellfamilie '{fam}' (Rezept {r['name']}). "
                       + (f"Passende Familien: {', '.join(matching)} - ein Rezept dieser Familie nehmen."
                          if matching else "Die LoRA-Datei fehlt noch."))


def extra_names(value):
    if isinstance(value, list):
        return [str(x).strip() for x in value if str(x).strip()]
    return [t.strip() for t in re.split(r"[,+;]", str(value or "")) if t.strip()]


def apply_extras(wf, r, args):
    tags, names = [], []
    for n in extra_names(args.get("extras")):
        x = find_extra(n)
        t = apply_extra(wf, r, x)
        if t:
            tags.append(t)
        names.append(x["name"])
    return ", ".join(tags), names


def family(r):
    return r.get("family") or FAMILIES.get(r.get("model"), r.get("model"))


def lora_exists(filename):
    p = os.path.join(COMFY_DIR, "models", "loras", filename.replace("\\", os.sep).replace("/", os.sep))
    return os.path.isfile(p) or not os.path.isdir(os.path.join(COMFY_DIR, "models"))


MULTI_NEGATIVE = "multiple girls, multiple boys, 2girls, 2boys, multiple views, reference sheet, split screen, clone"
TAG_FAMILIES = ("illustrious", "pony", "anima")   # Danbooru-Tags mit Personenzahl (1girl, 2girls, solo …)


def _person_count(r, wf, prompt, negative, args):
    """Danbooru-Modelle (Anima, Illustrious/NoobAI/WAI, Pony) brauchen die Personenzahl als Tag, sonst malen sie
    gern mehrere Figuren nebeneinander bzw. verschmelzen mehrere zu einer.
      keine Angabe oder genau eine Person -> 'solo' ergaenzen, mehrere Figuren im Negativ ausschliessen
      mehrere (2girls, 1girl+1boy, group …) -> 'multiple girls/boys' ergaenzen, 'solo' im Negativ ausschliessen
    Nicht bei Rezepten ohne Personen (ihr Negativ-Prompt schliesst Menschen aus) und bei 'no humans'.
    Gibt (prompt, negative, hinweis|None) zurueck."""
    if family(r) not in TAG_FAMILIES or r.get("prompt_type") == "text":
        return prompt, negative, None
    p = prompt.lower()
    neg_template = " ".join(n.get("inputs", {}).get("text", "") for n in wf.values()
                           if isinstance(n.get("inputs", {}).get("text"), str) and "%NEGATIVE%" in n["inputs"]["text"])
    if re.search(r"\b(1girl|1boy|people|humans?)\b", neg_template, re.I) or re.search(r"\bno[ _]humans\b", p):
        return prompt, negative, None

    def count(word):
        return sum(int(z) for z in re.findall(rf"\b(\d+)\+?{word}s?\b", p))
    girls, boys, others = count("girl"), count("boy"), count("other")
    group = re.search(r"\b(multiple[ _](?:girls|boys|people)|group|couple|crowd|duo|trio|everyone)\b", p)
    if group or girls + boys + others >= 2:
        additions = [t for t, cond in (("multiple girls", girls >= 2), ("multiple boys", boys >= 2)) if cond and t not in p]
        if additions:
            prompt = prompt + ", " + ", ".join(additions)
        negative = ", ".join(x for x in (negative, "solo") if x)
        return prompt, negative, "mehrere Personen: " + (", ".join(additions) + " ergaenzt, " if additions else "") + "'solo' ausgeschlossen"
    if re.search(r"\bsolo\b", p):
        return prompt, ", ".join(x for x in (negative, MULTI_NEGATIVE) if x), None
    # ohne Personenzahl nur eingreifen, wenn ueberhaupt eine Person vorkommt (sonst kaeme bei Landschaft/Tier eine dazu)
    person = re.search(r"\b(girls?|boys?|wom[ae]n|m[ae]n|persons?|lady|ladies|guys?|female|male|character|maid|knight|"
                       r"witch|princess|prince|warrior|idol|teen|adult|mature)\b", p)
    if girls + boys + others == 0 and not person and not args.get("character"):
        return prompt, negative, None
    hint = ("eine Person: 'solo' ergaenzt" if girls + boys + others == 1
            else "keine Personenzahl angegeben: 'solo' ergaenzt (fuer mehrere Personen z. B. 2girls angeben)")
    return ("solo, " + prompt if prompt else "solo"), ", ".join(x for x in (negative, MULTI_NEGATIVE) if x), hint


OUTFIT_ALIAS = {"standard": "default", "keins": "none", "keine": "none", "ohne": "none"}


def character_names(value):
    """'figur_a' oder mehrere: 'figur_a, figur_b' / 'figur_a + figur_b' / 'figur_a und figur_b'."""
    parts = value if isinstance(value, list) else re.split(r"\s*(?:,|\+|&|\bund\b|\band\b)\s*", str(value))
    return [t.strip() for t in parts if str(t).strip()]


def per_figure(value, pair_sep, value_sep):
    """Angaben je Figur: 'figur_a=none, figur_b=winter' bzw. 'figur_a: red hair, skirt; figur_b: pants'.
    Gibt {figurname (klein): wert} zurueck; unbekannte Figuren werden uebersprungen."""
    out = {}
    for part in str(value or "").split(pair_sep):
        name, sep, val = part.partition(value_sep)
        if not sep or not name.strip():
            continue
        try:
            out[find_character(name.strip())["name"].lower()] = val.strip()
        except RuntimeError:
            pass
    return out


GENDER_TAGS = {"female": "girl", "male": "boy", "other": "other"}   # character.json "gender" -> Danbooru (1girl, 2boys …)
COUNT_TAG = re.compile(r"^\(*\s*\d+\+?\s*(?:girl|boy|other)s?\b", re.I)
COUNT_IN_TEXT = re.compile(r"\b\d+\+?(?:girl|boy|other)s?\b", re.I)


def gender_word(f):
    """Danbooru-Wort einer Figur: girl, boy oder other (ohne Angabe: girl, wie bisher)."""
    return GENDER_TAGS.get(str(f.get("gender") or "female").strip().lower(), "girl")


def count_tags(figs):
    """Personenzahl aus dem Geschlecht der Figuren: '1boy, 1girl' bzw. '3girls, multiple girls'."""
    n = {w: sum(1 for f in figs if gender_word(f) == w) for w in ("girl", "boy", "other")}
    tags = [f"{c}{w}{'s' if c > 1 else ''}" for w, c in n.items() if c]
    tags += [f"multiple {w}s" for w, c in n.items() if c > 1 and w != "other"]
    return ", ".join(tags)


def strip_count_tags(text):
    """Personenzahl-Tags (1girl, 2boys …) aus den Angaben einer Figur entfernen: die Zahl setzt der Generator selbst."""
    return ", ".join(t.strip() for t in str(text or "").split(",") if t.strip() and not COUNT_TAG.match(t.strip()))


def can_split_characters(r, wf):
    """Getrennte Bereiche je Figur gehen bei Rezepten, deren Prompt-Knoten direkt in einen Sampler fuehrt - also nicht
    bei Rezepten mit Eingabebild (Figur kommt dort aus dem Bild) und nicht bei Animationen."""
    if r.get("input_image") or r.get("post_processing") == "animation" or "%IMAGE" in json.dumps(wf):
        return False
    return bool(_prompt_samplers(wf))


def _prompt_samplers(wf):
    """[(prompt_knoten, sampler_knoten)] fuer alle Sampler, deren positive Eingabe ein Prompt-Knoten mit %PROMPT% ist."""
    prompts = {k for k, n in wf.items() if n.get("class_type") == "CLIPTextEncode"
               and isinstance(n.get("inputs", {}).get("text"), str) and "%PROMPT%" in n["inputs"]["text"]}
    return [(n["inputs"]["positive"][0], k) for k, n in wf.items()
            if n.get("class_type") in ("KSampler", "KSamplerAdvanced")
            and isinstance(n.get("inputs", {}).get("positive"), list) and n["inputs"]["positive"][0] in prompts]


def apply_character(wf, r, args, split=False):
    """Figur(en) einsetzen: passende LoRA + Ausloesewoerter, sonst Beschreibung. Gibt (tags, info, regions) zurueck.
    outfit gilt fuer alle oder je Figur ('figur_a=none, figur_b=default'); character_details haengt Merkmale je Figur
    direkt hinter deren Ausloesewoerter ('figur_a: red hair, skirt; figur_b: black hair').
    Die Personenzahl (1boy, 2girls …) kommt aus dem Geschlecht der Figuren (character.json "gender").
    split und mehrere Figuren: jede Figur wird ein eigener Bereich mit eigenem Prompt und eigener LoRA (regions:
    [{name, text, loras}] fuer apply_regions); tags enthaelt dann nur die Personenzahl. Sonst (regions None) laufen
    alle LoRAs auf dem ganzen Bild und die Merkmale stehen in einem gemeinsamen Prompt (sie mischen sich leicht)."""
    figs = [find_character(n) for n in character_names(args["character"])]
    for f in figs:
        if r.get("nsfw") and not f.get("adult"):
            raise RuntimeError(f"Die Figur {f.get('display_name', f['name'])} ist nicht als erwachsen freigegeben und "
                               "wird in NSFW-Rezepten nicht verwendet.")
    fam = family(r)
    multiple = len(figs) > 1
    split = split and multiple
    raw_outfit = str(args.get("outfit") or "default").strip()
    outfit_of = {k: OUTFIT_ALIAS.get(v.lower(), v.lower()) for k, v in per_figure(raw_outfit, ",", "=").items()}
    outfit_all = "default" if "=" in raw_outfit else OUTFIT_ALIAS.get(raw_outfit.lower(), raw_outfit.lower())
    details = {k: strip_count_tags(v) for k, v in per_figure(args.get("character_details"), ";", ":").items()}
    tags, infos, loaded, regions = [], [], set(), []
    own_count = COUNT_IN_TEXT.search(str(args.get("prompt") or ""))
    if multiple or not own_count:   # eine Figur: nur, wenn der Prompt keine eigene Personenzahl nennt
        tags.append(count_tags(figs))
    for f in figs:
        lo = (f.get("loras") or {}).get(fam)
        part, region_loras = [], []
        if lo and lora_exists(lo["file"]):
            if split:
                region_loras.append((lo["file"], lo.get("strength", 0.9)))
            elif lo["file"] not in loaded:
                inject_lora(wf, lo["file"], lo.get("strength", 0.9))
                loaded.add(lo["file"])
            part.append(lo.get("trigger", ""))
            infos.append(f"{f.get('display_name', f['name'])} per LoRA {lo['file']} ({lo.get('strength', 0.9)})")
        elif f.get("_free"):   # freie Person: nur ihre Merkmale (character_details); bei NSFW ausdruecklich erwachsen
            if r.get("nsfw"):
                part.append("adult")
            infos.append(f"{f['display_name']} ({f['name']}): freie Person ohne LoRA, Merkmale aus character_details")
        else:
            desc = f.get("description", "")
            if multiple:
                desc = strip_count_tags(desc)
            part.append(desc)
            reason = "LoRA-Datei fehlt noch" if lo else f"keine LoRA fuer Modellfamilie '{fam}'"
            infos.append(f"{f.get('display_name', f['name'])} OHNE LoRA ({reason}), nur ueber Beschreibung - "
                         "Aehnlichkeit begrenzt. Dem Nutzer das sagen.")
        outfit = outfit_of.get(f["name"].lower(), outfit_all)
        if outfit != "none":
            outfits = f.get("outfits") or {}
            o = outfits.get(outfit)
            if o is None and outfit != "default":
                if not multiple:
                    raise RuntimeError(f"Outfit '{outfit}' gibt es bei {f['name']} nicht. Moeglich: "
                                       + ", ".join(outfits) + ", none")
                o = outfits.get("default")
            if o and args.get("_crop") in ("upper_body", "shoulders", "head"):
                drop = BELOW_WAIST if args["_crop"] == "upper_body" else HIP
                o = ", ".join(x for x in (t.strip() for t in o.split(",")) if x and not drop.search(x))
            if o:
                # "extra:french_maid_dress, white thighhighs" -> Kleidungs-LoRA einsetzen, Rest als Tags
                rest = []
                for t in (x.strip() for x in o.split(",")):
                    if t.lower().startswith("extra:"):
                        trig = apply_extra(wf, r, find_extra(t[6:]), collect=region_loras if split else None)
                        if trig:
                            rest.append(trig)
                    elif t:
                        rest.append(t)
                part.append(", ".join(rest))
        if details.get(f["name"].lower()):
            part.append(details[f["name"].lower()])
        text = ", ".join(t for t in part if t)
        if split:
            regions.append({"name": f.get("display_name", f["name"]), "key": f["name"], "text": text, "loras": region_loras,
                            "gender": gender_word(f)})
        else:
            tags.append(text)
    if multiple and not details:
        infos.append("Mehrere Figuren: Kleidung/Pose pro Figur am besten ueber character_details angeben")
    if split:
        infos.append(f"{len(figs)} Figuren getrennt (je ein Bereich von links nach rechts)")
    elif multiple:
        infos.append("Figuren in einem gemeinsamen Prompt (Rezept ohne getrennte Bereiche) - Merkmale koennen sich mischen")
    return ", ".join(t for t in tags if t), "; ".join(infos), (regions if split else None)


# Getrennte Figuren: Gewicht des gemeinsamen Prompts gegenueber dem Prompt einer Figur (1.0) in ihrem Bereich. Klein,
# damit LoRA und Merkmale der Figur dort ueberwiegen; ganz ohne ihn fehlt der Zusammenhalt der Szene.
REGION_BASE_WEIGHT = 0.3
# Die ersten Schritte legen den Bildaufbau fest (wie viele Personen, wo): bis dahin nur der gemeinsame Prompt mit der
# Personenzahl, erst danach die Bereiche der Figuren. Ohne das malte das Modell bei 4 Figuren eine einzige grosse
# Figur ueber alle Streifen, mit Merkmalen aller vier (Bild vom 08.12.2026).
REGION_START = 0.2
# Ueberlappung der Bereiche (Anteil der Streifenbreite je Seite): nebeneinander knapp, bei Beruehrung weit
REGION_OVERLAP, REGION_OVERLAP_CLOSE = 0.2, 0.5
CLOSE_TAGS = re.compile(r"\b(hug(?:ging)?|embrac\w*|cuddl\w*|kiss\w*|holding hands|hand(?:s)? on another|arms? around|"
                        r"lap pillow|on (?:another's |his |her )?lap|piggyback|princess carry|carrying|leaning on|"
                        r"head on (?:another's )?shoulder|lying on (?:another|person|top)|intertwined|snuggl\w*|"
                        r"face to face|cheek to cheek|couple|yuri|yaoi|sex|straddl\w*)\b", re.I)


def _region_count(count, gender):
    """Personenzahl im Bereich einer Figur: bei gemischtem Geschlecht ('1girl, 1boy') ihr eigenes Geschlecht verstaerken,
    das andere abschwaechen - sonst malt das Modell die Figur mit der LoRA mal als Junge, mal als Maedchen (Test
    09.12.2026: Holo ohne Ohren als Junge). Die Zahl bleibt (mit '1girl' je Bereich entstand nur eine Figur)."""
    tags = [t.strip() for t in count.split(",") if t.strip()]
    kinds = {k for t in tags for k in ("girl", "boy") if re.search(rf"{k}s?$", t)}
    if gender not in ("girl", "boy") or len(kinds) < 2:
        return count
    out = []
    for t in tags:
        if re.search(rf"{gender}s?$", t):
            out.append(f"({t}:{REGION_GENDER_OWN})")
        elif re.search(r"(girl|boy)s?$", t):
            if REGION_GENDER_OTHER:   # None/0: das andere Geschlecht kommt im Bereich gar nicht vor
                out.append(f"({t}:{REGION_GENDER_OTHER})")
        else:
            out.append(t)
    return ", ".join(out)


REGION_GENDER_OWN, REGION_GENDER_OTHER = 1.3, None


def apply_regions(wf, regions, scene, count="", layout=None, aspect=None):
    """Jede Figur als eigener Bereich: eigener Prompt (Vorlage des Rezepts mit '<Personenzahl>, <Figur>, <Szene>'), eigene
    LoRA(s) als Hook nur fuer diesen Prompt, Maske = Streifen von links nach rechts (weich, ueberlappend). Darueber der
    gemeinsame Prompt (Szene + Personenzahl) mit geringem Gewicht; die Bereiche greifen erst ab REGION_START.
    Die Personenzahl steht auch in jedem Bereich ('4girls' statt '1girl'): mit '1girl' je Bereich und vollem
    Gewicht entstand eine einzige Figur. ComfyUI-Knoten: CreateHookLoraModelOnly,
    ConditioningSetProperties (Maske, Gewicht, Hooks), ConditioningCombine; Masken aus SolidMask/FeatherMask/
    MaskComposite (ComfyUI skaliert sie auf die Bildgroesse). Gibt die Prompts der Figuren zurueck (fuers PNG)."""
    pairs = _prompt_samplers(wf)
    close = bool(CLOSE_TAGS.search(scene + " " + " ".join(g["text"] for g in regions)))
    overlap = REGION_OVERLAP_CLOSE if close else REGION_OVERLAP
    cw, ch, n = 256, 64, len(regions)   # Maskenraster; nur das Verhaeltnis zaehlt
    if layout:   # Kaesten aus dem Layout-Durchgang: Raster im Seitenverhaeltnis des Bildes
        ch = max(16, round(cw * aspect))
    ids = iter(range(1, 10_000))

    def node(class_type, **inputs):
        k = f"rg{next(ids)}"
        while k in wf:
            k = f"rg{next(ids)}"
        wf[k] = {"class_type": class_type, "inputs": inputs}
        return [k, 0]

    empty = node("SolidMask", value=0.0, width=cw, height=ch)
    later = node("ConditioningTimestepsRange", start_percent=REGION_START, end_percent=1.0)
    full = node("SolidMask", value=1.0, width=cw, height=ch)
    first = _first_pass_sampler(wf)
    texts = []
    for p in sorted({p for p, _ in pairs}):
        template = wf[p]["inputs"]["text"]
        cond = node("ConditioningSetProperties", cond_NEW=[p, 0], strength=REGION_BASE_WEIGHT,
                    set_cond_area="default", mask=full)
        plain = cond   # dieselben Bereiche ohne LoRA (fuer spaetere Durchgaenge, siehe REGION_LORAS_FIRST_PASS_ONLY)
        for i, g in enumerate(regions):
            text = ", ".join(x for x in (_region_count(count, g.get("gender")), g["text"], scene) if x)
            if p == pairs[0][0]:
                texts.append(f"{g['name']}: {text}")
            enc = node("CLIPTextEncode", text=template.replace("%PROMPT%", text), clip=wf[p]["inputs"]["clip"])
            if layout:   # Bereich = erkannter Kasten der Person (mit Rand), sonst Streifen
                bx, by, bw, bh = layout[i]
                a, b = max(0, round((bx - 0.15 * bw) * cw)), min(cw, round((bx + 1.15 * bw) * cw))
                c, d = max(0, round((by - 0.06 * bh) * ch)), min(ch, round((by + 1.06 * bh) * ch))
                fx, fy = max(1, round((b - a) * 0.1)), max(1, round((d - c) * 0.06))
                strip = node("SolidMask", value=1.0, width=max(2, b - a), height=max(2, d - c))
                strip = node("FeatherMask", mask=strip, left=fx if a > 0 else 0, top=fy if c > 0 else 0,
                             right=fx if b < cw else 0, bottom=fy if d < ch else 0)
                mask = node("MaskComposite", destination=empty, source=strip, x=a, y=c, operation="add")
            else:
                step = cw / n
                ext = step * overlap
                a, b = max(0, round(i * step - ext)), min(cw, round((i + 1) * step + ext))
                feather = min(round(2 * ext), (b - a) // 2)
                strip = node("SolidMask", value=1.0, width=b - a, height=ch)
                strip = node("FeatherMask", mask=strip, left=feather if a > 0 else 0, top=0,
                             right=feather if b < cw else 0, bottom=0)
                mask = node("MaskComposite", destination=empty, source=strip, x=a, y=0, operation="add")
            props = {"cond_NEW": enc, "strength": 1.0, "set_cond_area": "default", "mask": mask, "timesteps": later}
            plain = node("ConditioningCombine", conditioning_1=plain,
                         conditioning_2=node("ConditioningSetProperties", **props))
            hooks = None
            for file, strength in g["loras"]:
                kw = {"lora_name": file, "strength_model": float(strength)}
                if hooks:
                    kw["prev_hooks"] = hooks
                hooks = node("CreateHookLoraModelOnly", **kw)
            if hooks:
                props["hooks"] = hooks
            cond = node("ConditioningCombine", conditioning_1=cond,
                        conditioning_2=node("ConditioningSetProperties", **props))
        for q, s in pairs:
            if q == p:
                wf[s]["inputs"]["positive"] = plain if REGION_LORAS_FIRST_PASS_ONLY and first and s != first else cond
    return texts, close


# Enge Szene zu zweit (Vergleich 09./10.12.2026, Wertung des Nutzers): "Attention Couple" teilt das Bild innerhalb des
# Modells auf, dazu eine selbst gezeichnete Posenvorlage fuer das OpenPose-ControlNet; die Figuren werden nicht einzeln
# nachgemalt (das machte Geisterbilder). Die Figuren-LoRAs wirken dabei auf das ganze Bild - Attention Couple kann sie
# nicht je Bereich laden. Nur Illustrious (dort getestet; Anima kann der Knoten nicht).
PAIR_NODE_DIR = "attention-couple-ComfyUI"
POSE_MODEL = "noob-sdxl-controlnet-openpose.fp16.safetensors"
POSE_STRENGTH, POSE_END = 0.8, 0.6
KISS_TAGS = re.compile(r"\bkiss\w*\b", re.I)
CUDDLE_TAGS = re.compile(r"\b(hug\w*|embrac\w*|cuddl\w*|snuggl\w*|arms? around)\b", re.I)
# enge Szenen mit anderer Koerperhaltung: ohne Vorlage, auch wenn Kuss oder Umarmung dazukommt
NO_POSE_TAGS = re.compile(r"\b(lap pillow|on (?:another's |his |her )?lap|piggyback|princess carry|carrying|"
                          r"lying|sex|straddl\w*)\b", re.I)


def pair_pose(text):
    """Name der Posenvorlage zur Szene oder None."""
    if NO_POSE_TAGS.search(text):
        return None
    if KISS_TAGS.search(text):
        return "kiss"
    return "cuddle" if CUDDLE_TAGS.search(text) else None


def pair_available(r, wf):
    """Rezept geeignet und Knoten vorhanden? (Ohne lokales ComfyUI wird der Knoten vorausgesetzt.)"""
    if family(r) != "illustrious" or not _first_pass_sampler(wf):
        return False
    return not os.path.isdir(os.path.join(COMFY_DIR, "custom_nodes")) \
        or os.path.isfile(os.path.join(COMFY_DIR, "custom_nodes", PAIR_NODE_DIR, "__init__.py"))


def apply_pair(wf, pose):
    """Die mit apply_regions gebauten Bereiche auf Attention Couple umstellen (erster Durchgang), dazu die
    Posenvorlage. Spaetere Durchgaenge (Hires-Fix) behalten die Bereiche als Masken, ohne Figuren-LoRA - genau so
    getestet. Gibt den Namen der benutzten Vorlage zurueck (None: ohne)."""
    loras = []
    for k, n in list(wf.items()):
        if n.get("class_type") == "CreateHookLoraModelOnly":
            loras.append((n["inputs"]["lora_name"], n["inputs"]["strength_model"]))
            del wf[k]
        elif n.get("class_type") == "ConditioningTimestepsRange":
            del wf[k]
    for n in wf.values():
        if n.get("class_type") == "ConditioningSetProperties" and "mask" in n["inputs"]:
            i = n["inputs"]
            n["class_type"] = "ConditioningSetMask"
            n["inputs"] = {"conditioning": i["cond_NEW"], "mask": i["mask"], "strength": i["strength"],
                           "set_cond_area": "default"}
    sampler = wf[_first_pass_sampler(wf)]["inputs"]
    model = sampler["model"]
    for j, (file, strength) in enumerate(dict.fromkeys(loras)):
        wf[f"pl{j}"] = {"class_type": "LoraLoaderModelOnly",
                        "inputs": {"model": model, "lora_name": file, "strength_model": strength}}
        model = [f"pl{j}", 0]
    wf["pac"] = {"class_type": "Attention couple", "inputs": {
        "model": model, "positive": sampler["positive"], "negative": sampler["negative"], "mode": "Attention"}}
    sampler["model"], sampler["positive"], sampler["negative"] = ["pac", 0], ["pac", 1], ["pac", 2]
    latent = wf[sampler["latent_image"][0]]["inputs"]
    if not pose or not isinstance(latent.get("width"), int) or not isinstance(latent.get("height"), int):
        return None
    if HERE not in sys.path:   # Python laeuft mit -I, daher Pfad selbst eintragen
        sys.path.insert(0, HERE)
    import pose_templates   # erst hier: braucht Pillow
    name = store_input(pose_templates.draw_pose(pose, latent["width"], latent["height"]), f"pose_{pose}.png")
    wf["pcl"] = {"class_type": "ControlNetLoader", "inputs": {"control_net_name": POSE_MODEL}}
    wf["pci"] = {"class_type": "LoadImage", "inputs": {"image": name}}
    inputs = {"positive": sampler["positive"], "negative": sampler["negative"], "control_net": ["pcl", 0],
              "image": ["pci", 0], "strength": POSE_STRENGTH, "start_percent": 0.0, "end_percent": POSE_END}
    vae = next((k for k, n in wf.items() if n.get("class_type") == "VAELoader"), None)
    if vae:
        inputs["vae"] = [vae, 0]
    wf["pca"] = {"class_type": "ControlNetApplyAdvanced", "inputs": inputs}
    sampler["positive"], sampler["negative"] = ["pca", 0], ["pca", 1]
    return pose


USE_LAYOUT_PASS = False   # Versuch (09.12.2026): hilft bei Bands nur, wenn der Entwurf wenig Publikum hat; siehe docs/todo/comfyui-mcp.md
LAYOUT_MIN_FIGURES = 3   # Paare (Kuss, Umarmung) laufen mit Streifen und Nachmalen besser (Test 09.12.2026)
LAYOUT_TRIES = 3   # Entwuerfe (andere Seeds), bis die Personenzahl stimmt - nur ohne vorgegebenen Seed


def _layout_draft(wf, full_prompt, negative, seed, args, vals, required):
    """Entwurf nur mit dem gemeinsamen Prompt (Gewicht wie in apply_regions), ohne Bereiche und LoRAs, nur der erste
    Durchgang: wo malt das Modell die Personen? Gibt das Bild zurueck (None, wenn das Rezept sich nicht eignet)."""
    d = json.loads(json.dumps(wf))
    s = _first_pass_sampler(d)
    pairs = dict((sk, pk) for pk, sk in _prompt_samplers(d))
    if not s or s not in pairs:
        return None
    d["ly1"] = {"class_type": "SolidMask", "inputs": {"value": 1.0, "width": 64, "height": 64}}
    d["ly2"] = {"class_type": "ConditioningSetProperties", "inputs": {
        "cond_NEW": [pairs[s], 0], "strength": REGION_BASE_WEIGHT, "set_cond_area": "default", "mask": ["ly1", 0]}}
    d[s]["inputs"]["positive"] = ["ly2", 0]
    try:
        fill_workflow(d, full_prompt, negative, seed, args, vals, required)
    except KeyError:
        return None
    dec = next((n for n in d.values() if n.get("class_type") == "VAEDecode"
                and n.get("inputs", {}).get("samples") == [s, 0]), None)
    if not dec:
        return None
    vae = dec["inputs"]["vae"]
    keep = _ancestors(d, s) | _ancestors(d, vae[0])
    keep = {k: d[k] for k in keep}
    keep["ly3"] = {"class_type": "VAEDecode", "inputs": {"samples": [s, 0], "vae": vae}}
    keep["ly4"] = {"class_type": "PreviewImage", "inputs": {"images": ["ly3", 0]}}
    return _comfy_first_image(_comfy_run(keep, TIMEOUT_SEC))


def _iou(a, b):
    w = min(a["x"] + a["width"], b["x"] + b["width"]) - max(a["x"], b["x"])
    h = min(a["y"] + a["height"], b["y"] + b["height"]) - max(a["y"], b["y"])
    if w <= 0 or h <= 0:
        return 0.0
    i = w * h
    return i / (a["width"] * a["height"] + b["width"] * b["height"] - i)


def _pick_group(boxes, n, W, H):
    """Die n gemeinten Personen im Entwurf: nur ganze Personen (nicht am Bildrand abgeschnitten, mindestens 1,5-mal so
    hoch wie breit) - Zuschauerkoepfe im Vordergrund sind fast quadratisch oder abgeschnitten (Test 09.12.2026: nach
    Groesse oder Fusslinie bekamen die Zuschauer die Figuren). Gibt die n hoechsten davon zurueck, None bei zu wenigen."""
    m = 0.015
    whole = [b for b in boxes
             if b["x"] >= m * W and b["y"] >= m * H and b["x"] + b["width"] <= (1 - m) * W
             and b["y"] + b["height"] <= (1 - m) * H and b["height"] >= 1.5 * b["width"]]
    if len(whole) < n:
        return None
    return sorted(whole, key=lambda b: -b["height"] / max(1, b["width"]))[:n]


def layout_boxes(wf, count, full_prompt, negative, seed, args, vals, required, tries):
    """Layout-Durchgang: Entwurf malen, Personen erkennen, die groessten `count` von links nach rechts als Kaesten
    (Anteile 0..1: x, y, Breite, Hoehe). Stimmt die Zahl nicht, bei freiem Seed den naechsten Seed probieren.
    Gibt (kaesten|None, seed, seitenverhaeltnis, hinweis) zurueck."""
    note = ""
    for t in range(tries):
        sd = seed + t
        img = _layout_draft(wf, full_prompt, negative, sd, args, vals, required)
        if img is None:
            return None, seed, None, "Layout-Durchgang: Rezept eignet sich nicht - feste Streifen"
        W, H = img.size
        boxes = detect_persons(img)
        group = _pick_group(boxes, count, W, H)
        if group:
            top = sorted(group, key=lambda b: b["x"] + b["width"] / 2)
            return ([(b["x"] / W, b["y"] / H, b["width"] / W, b["height"] / H) for b in top], sd, H / W,
                    f"Layout-Durchgang: {len(boxes)} Personen im Entwurf (Seed {sd}, Versuch {t + 1})")
        note = f"Layout-Durchgang: nur {sum(1 for b in boxes if b['height'] >= 1.5 * b['width'])} ganze von {count} Personen im Entwurf"
    return None, seed, None, note + " - feste Streifen"


# Figuren-LoRAs je Bereich (Hooks) nur im ersten Durchgang: ComfyUI haelt je Figur eine veraenderte Kopie der Gewichte;
# im groesseren Hires-Durchgang passt das nicht mehr in den Grafikspeicher (Messung 09.12.2026: 17-58 s je Schritt).
REGION_LORAS_FIRST_PASS_ONLY = False


def _first_pass_sampler(wf):
    """Sampler, der aus dem leeren Latent malt (erster Durchgang); None, wenn es keinen gibt."""
    empty = {k for k, n in wf.items() if _is_empty_latent(n)}
    return next((k for k, n in wf.items() if n.get("class_type") in ("KSampler", "KSamplerAdvanced")
                 and isinstance(n.get("inputs", {}).get("latent_image"), list)
                 and n["inputs"]["latent_image"][0] in empty), None)


# Getrennte Figuren, Schritt 2: kleine Figuren einzeln nachmalen. Die Streifen allein reichen, wenn die Figuren gross im
# Bild sind; bei vielen kleinen Figuren (Buehne) setzt sich die LoRA dort nicht durch. Ablauf (Test 09.12.2026):
# Personen erkennen (RT-DETR, im ComfyUI-Kern), die groessten n von links nach rechts den Figuren zuordnen, je Figur
# ausschneiden, auf ~1 MP vergroessert mit ihrer LoRA neu malen und mit weicher, ovaler Maske zuruecksetzen.
DETECT_MODEL = "rt_detr_v4-x-hgnet_fp16.safetensors"
AUDIENCE_TAGS = re.compile(r"\b(crowd|audience|spectators?|fans|onlookers|people in (?:the )?background)\b", re.I)
REFINE_DENOISE = 0.8      # 0.55/0.65 aendern die Haarfarbe nicht
REFINE_MIN_SCALE = 1.15   # Figur, die nicht vergroessert werden muss, ist gross genug: bleibt wie gemalt
REFINE_MAX_SCALE = 6.0
REFINE_NEGATIVE = "multiple girls, 2girls, multiple boys, 2boys, crowd"


# Plan eines Auftrags fuer die Fortschrittsanzeige (Teil x/N und Gesamtbalken in Chat und Local AI Manager):
# jeder Werkzeug-Aufruf ist ein Auftrag, jeder Knoten mit Fortschritt (Sampler, Hochskalieren) ein Teil. Der Manager
# liest comfy_job.json, ordnet den laufenden ComfyUI-Knoten seinem Teil zu und schreibt Teil, Teile und Anteil in
# comfy_progress.json (von dort an den Chat).
JOB_FILE = os.path.join(HERE, "comfy_job.json")
PART_TYPES = ("KSampler", "KSamplerAdvanced", "SamplerCustom", "SamplerCustomAdvanced", "ImageUpscaleWithModel",
              "UltimateSDUpscale", "UltimateSDUpscaleNoUpscale")
_jobs, _jobs_lock, _job_local = {}, threading.RLock(), threading.local()


class Job:
    def __init__(self):
        self.id = uuid.uuid4().hex[:12]
        self.parts = 0      # geplante Teile insgesamt
        self.used = 0       # Teile, die schon an ComfyUI geschickt wurden
        self.later = 0      # vorgemerkt fuer spaeter (Animation nach dem Startbild, weitere Varianten)
        self.prompts = {}   # prompt_id -> {offset, nodes, subs}
        self.inputs = []    # eigene Eingabebilder in ComfyUI\input (store_input), nach dem Auftrag geloescht


def _free_target(folder, filename):
    """Zielpfad, der kein fertiges Bild ueberschreibt. ComfyUI zaehlt wieder ab _00001_, seit _cleanup_comfy seinen
    output-Ordner leert - darum die naechste freie Nummer. Belegt ist ein Name auch, wenn nur ein Zusatzformat
    (.webp, .ico, _emoji.webp ...) mit demselben Stamm da ist (das PNG wird bei Stickern geloescht)."""
    stem, ext = os.path.splitext(os.path.basename(filename))

    def taken(s):
        return any(f == s + ext or (f.startswith(s) and (f[len(s):] in SIBLING_EXTS or f[len(s):] == "_emoji.webp"))
                   for f in names)

    names = set(os.listdir(folder)) if os.path.isdir(folder) else set()
    if not taken(stem):
        return os.path.join(folder, stem + ext)
    m = re.fullmatch(r"(.*_)(\d+)(_?)", stem)
    head, n, tail, width = (m.group(1), int(m.group(2)), m.group(3), len(m.group(2))) if m else (stem + "_", 1, "", 5)
    while True:
        n += 1
        s = f"{head}{n:0{width}d}{tail}"
        if not taken(s):
            return os.path.join(folder, s + ext)


def _cleanup_comfy(prompts, inputs):
    """Nach einem Auftrag die eigenen Dateien bei ComfyUI loeschen: die Ergebnisse in output (der MCP hat sie schon in
    den Bilder-Ordner kopiert) und die Eingabebilder mcp_* in input. Was jemand selbst in ComfyUI erzeugt, bleibt.
    Nur wenn ComfyUI auf diesem PC liegt; Fehler stoeren den Auftrag nicht."""
    if not os.path.isdir(COMFY_INPUT_DIR):
        return
    out_root = os.path.realpath(os.path.join(COMFY_DIR, "output"))
    for pid in prompts:
        try:
            entry = http("GET", "/history/" + urllib.parse.quote(pid), timeout=30).get(pid) or {}
        except Exception as e:
            warn("Aufraeumen: Verlauf nicht gelesen:", e)
            continue
        for out in (entry.get("outputs") or {}).values():
            for f in out.get("images", []) + out.get("gifs", []) + out.get("pbn_files", []):
                if not isinstance(f, dict) or f.get("type") not in (None, "output") or not f.get("filename"):
                    continue
                p = os.path.realpath(os.path.join(out_root, f.get("subfolder") or "", f["filename"]))
                if p.startswith(out_root + os.sep) and os.path.isfile(p):
                    try:
                        os.remove(p)
                    except OSError as e:
                        warn("Aufraeumen: nicht geloescht:", p, e)
    for name in inputs:
        p = os.path.join(COMFY_INPUT_DIR, os.path.basename(name))
        try:
            if os.path.isfile(p):
                os.remove(p)
        except OSError as e:
            warn("Aufraeumen: nicht geloescht:", p, e)


def cleanup_stale_inputs(max_age=24 * 3600):
    """Beim Start: Reste frueherer Auftraege (abgebrochen, aeltere Version) - mcp_* in ComfyUI\\input, aelter als ein Tag."""
    if not os.path.isdir(COMFY_INPUT_DIR):
        return
    now, n = time.time(), 0
    for f in os.listdir(COMFY_INPUT_DIR):
        p = os.path.join(COMFY_INPUT_DIR, f)
        try:
            if f.startswith("mcp_") and os.path.isfile(p) and now - os.path.getmtime(p) > max_age:
                os.remove(p)
                n += 1
        except OSError:
            pass
    if n:
        log(f"aufgeraeumt: {n} alte Eingabebilder in ComfyUI\\input")


class job_scope:
    """Auftrag fuer die Dauer eines Werkzeug-Aufrufs (im ausfuehrenden Thread)."""
    def __init__(self, job):
        self.job = job

    def __enter__(self):
        _job_local.job = self.job
        with _jobs_lock:
            _jobs[self.job.id] = self.job

    def __exit__(self, *exc):
        _job_local.job = None
        with _jobs_lock:
            _jobs.pop(self.job.id, None)
            _write_jobs()
        if self.job.prompts or self.job.inputs:   # im Hintergrund: die Antwort an den Chat wartet nicht darauf
            threading.Thread(target=_cleanup_comfy, args=(list(self.job.prompts), list(self.job.inputs)),
                             daemon=True).start()


def _write_jobs():
    data = {"jobs": {j.id: {"parts": j.parts} for j in _jobs.values()},
            "prompts": {pid: dict(p, job=j.id) for j in _jobs.values() for pid, p in j.prompts.items()}}
    for _ in range(5):   # der Manager liest gerade: kurz warten
        try:
            with open(JOB_FILE + ".tmp", "w", encoding="utf-8") as fh:
                json.dump(data, fh)
            os.replace(JOB_FILE + ".tmp", JOB_FILE)
            return
        except OSError:
            time.sleep(0.05)


def _job_update(change):
    job = getattr(_job_local, "job", None)
    if job is None:
        return
    with _jobs_lock:
        change(job)
        job.parts = max(job.parts, job.used + job.later)
        _write_jobs()


def job_used():
    job = getattr(_job_local, "job", None)
    return job.used if job else 0


def job_expect(n):
    """Es folgen noch n Teile (zaehlt Vorgemerktes mit, nicht doppelt)."""
    def change(j):
        j.parts = max(j.parts, j.used + n + j.later)
    _job_update(change)


def job_reserve(n):
    """n Teile fuer spaeter vormerken; job_release(n) gibt sie frei, kurz bevor sie geplant werden."""
    def change(j):
        j.later += n
    _job_update(change)


def job_release(n):
    def change(j):
        j.later = max(0, j.later - n)
    _job_update(change)


def job_drop(n):
    """n geplante Teile fallen weg (z. B. Figur gross genug, nicht nachgemalt)."""
    def change(j):
        j.parts = max(j.used + j.later, j.parts - n)
    _job_update(change)


def job_prompt(pid, wf):
    """ComfyUI-Auftrag in den Plan: seine Teile folgen auf die bisherigen."""
    parts = _progress_parts(wf)

    def change(j):
        j.prompts[pid] = {"offset": j.used, "nodes": [k for k, _ in parts], "subs": [s for _, s in parts]}
        j.used += len(parts)
    _job_update(change)


def _progress_parts(wf):
    """Knoten mit Fortschritt in Rechenreihenfolge: [(knoten, durchlaeufe)] - Kachel-Hochskalieren rechnet jede
    Kachel als eigenen Durchlauf."""
    nodes = [k for k, n in wf.items() if isinstance(n, dict) and n.get("class_type") in PART_TYPES]
    before = {k: len(_ancestors(wf, k) & set(nodes)) for k in nodes}
    return [(k, _tile_count(wf, wf[k])) for k in sorted(nodes, key=lambda k: (before[k], k))]


def _tile_count(wf, n):
    """Kacheln von UltimateSDUpscaleNoUpscale, wenn die Bildgroesse im Workflow steht (Skalier-Knoten davor), sonst 1."""
    if n.get("class_type") != "UltimateSDUpscaleNoUpscale":
        return 1
    i = n.get("inputs", {})
    src = i.get("upscaled_image")
    size = wf.get(src[0], {}).get("inputs", {}) if isinstance(src, list) else {}
    try:
        w, h = int(float(size["width"])), int(float(size["height"]))
        tw, th = int(float(i["tile_width"])), int(float(i["tile_height"]))
    except (KeyError, TypeError, ValueError):
        return 1   # Groesse erst beim Rechnen bekannt
    return max(1, math.ceil(w / max(1, tw)) * math.ceil(h / max(1, th)))


def _comfy_run(wf, timeout):
    """Workflow ausfuehren und die Ausgaben zurueckgeben (ohne Statusanzeige, fuer Zwischenschritte)."""
    res = http("POST", "/prompt", {"prompt": wf}, timeout=timeout)
    if res.get("node_errors"):
        raise RuntimeError("Workflow-Fehler: " + json.dumps(res["node_errors"])[:800])
    pid, started = res.get("prompt_id"), time.time()
    if pid:
        job_prompt(pid, wf)
    while time.time() - started < timeout:
        time.sleep(1.5)
        e = http("GET", "/history/" + urllib.parse.quote(pid), timeout=30).get(pid)
        if e:
            st = e.get("status", {})
            if st.get("status_str") == "error":
                msgs = [x for x in st.get("messages", []) if x and x[0] == "execution_error"]
                raise RuntimeError("ComfyUI-Fehler: " + json.dumps(msgs)[:800])
            if st.get("completed") or e.get("outputs"):
                return e.get("outputs", {})
    raise RuntimeError(f"Zeitlimit {timeout}s erreicht.")


def _comfy_first_image(outputs):
    from io import BytesIO
    from PIL import Image
    for o in outputs.values():
        for f in o.get("images", []):
            q = urllib.parse.urlencode({"filename": f["filename"], "subfolder": f.get("subfolder", ""),
                                        "type": f.get("type", "output")})
            return Image.open(BytesIO(http("GET", "/view?" + q, timeout=120, raw=True))).convert("RGB")
    raise RuntimeError("ComfyUI hat kein Bild ausgegeben.")


def detect_persons(im):
    """Personen im Bild: [{x, y, width, height, score}] (Pixel des Bildes)."""
    wf = {"1": {"class_type": "LoadImage", "inputs": {"image": store_input(im, "detect.png")}},
          "2": {"class_type": "UNETLoader", "inputs": {"unet_name": DETECT_MODEL, "weight_dtype": "default"}},
          "3": {"class_type": "RTDETR_detect", "inputs": {"model": ["2", 0], "image": ["1", 0], "threshold": 0.35,
                                                          "class_name": "person", "max_detections": 40}},
          "4": {"class_type": "PreviewAny", "inputs": {"source": ["3", 0]}}}
    texts = [t for o in _comfy_run(wf, TIMEOUT_SEC).values() for t in o.get("text", [])]
    boxes = json.loads(texts[0]) if texts else []
    return boxes[0] if boxes and isinstance(boxes[0], list) else boxes


def _ancestors(wf, start):
    seen, todo = set(), [start]
    while todo:
        k = todo.pop()
        if k in seen or k not in wf:
            continue
        seen.add(k)
        todo += [v[0] for v in wf[k].get("inputs", {}).values() if isinstance(v, list) and len(v) == 2 and v[0] in wf]
    return seen


def _refine_workflow(info, args, figure, crop_name, mask_name, seed, denoise=None, count=None, negative_extra=None):
    """Nachmal-Workflow fuer eine Figur aus dem Workflow des Rezepts: nur der erste Sampler (ohne Hochskalieren),
    Eingang = Ausschnitt mit Rauschmaske statt leerem Latent. figure None: ohne Figur (nur Szene). None, wenn das
    Rezept dafuer nicht passt."""
    r = info["recipe"]
    full = load_wf(r, info["fname"])
    empty = next((k for k, n in full.items() if _is_empty_latent(n)), None)
    s = next((k for k, n in full.items() if n.get("class_type") == "KSampler"
              and n.get("inputs", {}).get("latent_image") == [empty, 0]), None)
    dec = next((n for n in full.values() if n.get("class_type") == "VAEDecode"
                and n.get("inputs", {}).get("samples") == [s, 0]), None) if s else None
    if not (s and dec):
        return None, ""
    vae = dec["inputs"]["vae"]
    keep = (_ancestors(full, s) | _ancestors(full, vae[0])) - {empty}
    wf = {k: json.loads(json.dumps(full[k])) for k in keep}
    for lo in info["style_loras"]:
        inject_lora(wf, lo["file"], lo.get("strength", 0.8), lo.get("target") if lo.get("target") in wf else None)
    if args.get("extras"):
        apply_extras(wf, r, args)
    ftags = ""
    if figure:
        a = {"character": figure, "outfit": args.get("outfit"), "character_details": args.get("character_details"), "prompt": ""}
        ftags, _, _ = apply_character(wf, r, a, split=False)
    prompt = ", ".join(x for x in (count or "solo", ftags, info["scene"]) if x)   # count: z. B. "1girl, 1boy" statt "solo"
    negative = ", ".join([t.strip() for t in info["negative"].split(",") if t.strip() and t.strip() != "solo"]
                         + [REFINE_NEGATIVE if negative_extra is None else negative_extra])
    wf["rf1"] = {"class_type": "LoadImage", "inputs": {"image": crop_name}}
    wf["rf2"] = {"class_type": "LoadImage", "inputs": {"image": mask_name}}
    wf["rf3"] = {"class_type": "ImageToMask", "inputs": {"image": ["rf2", 0], "channel": "red"}}
    wf["rf4"] = {"class_type": "VAEEncode", "inputs": {"pixels": ["rf1", 0], "vae": vae}}
    wf["rf5"] = {"class_type": "SetLatentNoiseMask", "inputs": {"samples": ["rf4", 0], "mask": ["rf3", 0]}}
    wf["rf6"] = {"class_type": "VAEDecode", "inputs": {"samples": [s, 0], "vae": vae}}
    wf["rf7"] = {"class_type": "PreviewImage", "inputs": {"images": ["rf6", 0]}}
    wf[s]["inputs"]["latent_image"] = ["rf5", 0]
    wf[s]["inputs"]["denoise"] = REFINE_DENOISE if denoise is None else denoise
    try:
        fill_workflow(wf, prompt, negative, seed, args, {})
    except KeyError:   # Zahl-Platzhalter (z. B. Zielgroesse) im ersten Teil: dieses Rezept nicht nachmalen
        return None, ""
    return wf, prompt


def refine_characters(path, args):
    """Kleine Figuren im fertigen Bild (PNG, wird ersetzt) einzeln nachmalen. Nur wenn mindestens so viele Personen
    erkannt werden wie Figuren - sonst (eng beieinander, als eine Person erkannt) bleibt das Bild der Streifen."""
    def hint(text):
        args["_hints"] = args.get("_hints", []) + ["Nachmalen: " + text]

    if not _exists(DETECT_MODEL, ("diffusion_models", "unet")):
        return hint(f"Erkennungsmodell {DETECT_MODEL} fehlt (models\\diffusion_models) - Bild der Streifen")
    done, big = [], []
    try:
        _refine_characters(path, args, hint, done, big)
    finally:   # Fortschritt: geplante Nachmal-Teile, die nicht gerechnet wurden, fallen weg (grosse schon vorher)
        job_drop(len(args["_refine"]["figures"]) - len(done) - len(big))


def _refine_characters(path, args, hint, done, big):
    from PIL import Image, ImageDraw, ImageFilter, PngImagePlugin
    info = args["_refine"]
    figures = info["figures"]
    src = Image.open(path)
    meta = {k: v for k, v in src.info.items() if isinstance(v, str)}
    img = src.convert("RGB")
    W, H = img.size
    boxes = detect_persons(img)
    lay = info.get("layout")
    if lay:   # Kaesten aus dem Layout-Durchgang; die Erkennung im fertigen Bild passt sie nur an (sonst bleibt der Kasten)
        chosen = []
        for fx, fy, fw, fh in lay:
            lb = {"x": fx * W, "y": fy * H, "width": fw * W, "height": fh * H}
            best = max(boxes, key=lambda b: _iou(b, lb), default=None)
            chosen.append(best if best and _iou(best, lb) >= 0.3 else lb)
    else:
        if len(boxes) < len(figures):
            return hint(f"nur {len(boxes)} von {len(figures)} Personen erkannt (eng beieinander?) - Bild der Streifen")
        chosen = sorted(sorted(boxes, key=lambda b: b["width"] * b["height"], reverse=True)[:len(figures)],
                        key=lambda b: b["x"] + b["width"] / 2)
    target = 1024 * 1024 * float(info["recipe"].get("megapixel") or 1)
    for i, (b, fig) in enumerate(zip(chosen, figures)):
        x, y, w, h = b["x"], b["y"], b["width"], b["height"]
        x0, x1 = int(max(0, x - 0.3 * w)), int(min(W, x + 1.3 * w))
        y0, y1 = int(max(0, y - 0.12 * h)), int(min(H, y + 1.12 * h))
        scale = min(REFINE_MAX_SCALE, math.sqrt(target / max(1, (x1 - x0) * (y1 - y0))))
        # Beruehrung in der Szene (Umarmung, Kuss): auch grosse Figuren nachmalen - die Streifen ueberlappen dort weit,
        # beide LoRAs wirken auf beide Koepfe (Test 09.12.2026: Holo ging in Nijikas Haarfarbe unter)
        if scale < (0 if info.get("close") else REFINE_MIN_SCALE):
            big.append(fig)
            job_drop(1)
            continue
        tw, th = max(512, int((x1 - x0) * scale) // 8 * 8), max(512, int((y1 - y0) * scale) // 8 * 8)
        sx, sy = tw / (x1 - x0), th / (y1 - y0)
        crop = img.crop((x0, y0, x1, y1)).resize((tw, th), Image.LANCZOS)
        mask = Image.new("L", (tw, th), 0)
        ImageDraw.Draw(mask).ellipse([(x - x0 - 0.12 * w) * sx, (y - y0 - 0.12 * h) * sy,
                                      (x + w - x0 + 0.12 * w) * sx, (y + h - y0 + 0.12 * h) * sy], fill=255)
        # Nachbarperson (beruehren/ueberlappen sich die Kaesten): die Maske endet in der Mitte zwischen beiden, sonst
        # malt die Figur (mit "solo") den Rand der anderen Person um und beide wachsen ineinander (Test 09.12.2026)
        for j, nb in enumerate(chosen):
            if j == i:
                continue
            ny0, ny1 = nb["y"], nb["y"] + nb["height"]
            if min(y + h, ny1) - max(y, ny0) < 0.3 * min(h, nb["height"]):
                continue   # nicht auf gleicher Hoehe
            if nb["x"] + nb["width"] / 2 > x + w / 2:
                cut = (x + w + nb["x"]) / 2
                ImageDraw.Draw(mask).rectangle([min(tw, max(0, (cut - x0) * sx)), 0, tw, th], fill=0)
            else:
                cut = (nb["x"] + nb["width"] + x) / 2
                ImageDraw.Draw(mask).rectangle([0, 0, min(tw, max(0, (cut - x0) * sx)), th], fill=0)
        mask = mask.filter(ImageFilter.GaussianBlur(max(6, tw // 20)))   # weich: sonst sichtbare Kanten
        wf, _ = _refine_workflow(info, args, fig, store_input(crop, "refine.png"),
                                 store_input(mask.convert("RGB"), "refine_mask.png"), info["seed"] + 1 + i)
        if wf is None:
            return hint(f"Rezept {info['recipe']['name']} laesst sich nicht nachmalen - Bild der Streifen")
        res = _comfy_first_image(_comfy_run(wf, TIMEOUT_SEC)).resize((x1 - x0, y1 - y0), Image.LANCZOS)
        img.paste(res, (x0, y0), mask.resize(res.size, Image.LANCZOS))
        done.append(fig)
    if done:
        png = PngImagePlugin.PngInfo()
        for k, v in meta.items():
            if k == "lokalki":
                try:
                    v = json.dumps(dict(json.loads(v), refined=done), ensure_ascii=False)
                except ValueError:
                    pass
            png.add_text(k, v)
        img.save(path, "PNG", pnginfo=png)
        hint(f"{len(done)} Figur(en) einzeln nachgemalt")
    if big:
        hint(f"{len(big)} Figur(en) gross genug, nicht nachgemalt")


# Gesichter und Haende nachmalen (wie ADetailer): erkennen mit YOLOv8 (Bingsu/adetailer, Paket ultralytics, auf der CPU,
# damit der Grafikspeicher ComfyUI bleibt), Ausschnitt auf ~1 MP vergroessert mit dem ersten Sampler des Rezepts neu
# malen, mit weicher Maske zuruecksetzen. Jedes Gesicht bekommt seine Figur (LoRA + Merkmale), sonst gehen Augen- und
# Haarfarbe verloren. Zuordnung ueber die Haarfarbe (gemessen gegen die Tags der Figur), die Position im Bild zaehlt
# nur wenig: das Modell haelt die Streifen der Figuren nicht genau ein und malt mitunter weitere Personen (Tests 09.12.2026).
FACE_MODELS = {"face": "face_yolov8s.pt", "hand": "hand_yolov8s.pt"}   # models/ultralytics/bbox
FACE_CONF = {"face": 0.35, "hand": 0.45}
FACE_DENOISE = {"face": 0.5, "hand": 0.45}
FACE_TAGS = {"face": "face focus, detailed eyes", "hand": "detailed hand, five fingers"}
FACE_PAD = {"face": 2.0, "hand": 2.2}   # Ausschnitt = Rahmen mal Faktor (Umgebung fuer den Zusammenhang)
FACE_MATCH_MAX = 160                    # mehr Gesichter als Figuren: bei groesserem Farbabstand Haar <-> Figur
                                        # gehoert das Gesicht zu keiner Figur (grau/weiss liegen bei 147)
HAIR_RGB = {"red": (200, 40, 45), "pink": (240, 150, 180), "orange": (240, 140, 50), "yellow": (240, 210, 90),
            "green": (80, 170, 80), "aqua": (80, 200, 200), "blue": (60, 90, 200), "purple": (140, 80, 180),
            "white": (235, 235, 240), "grey": (150, 150, 155), "black": (30, 30, 35), "brown": (120, 75, 45)}
COLOR_WORD = {"blonde": "yellow", "blond": "yellow", "golden": "yellow", "silver": "white", "platinum": "white",
              "gray": "grey", "violet": "purple", "lavender": "purple", "teal": "aqua", "cyan": "aqua",
              "crimson": "red", "scarlet": "red", "amber": "orange"}
COLOR_TAG = re.compile(r"\b(" + "|".join(list(HAIR_RGB) + list(COLOR_WORD)) + r")\s+(hair|eyes)\b", re.I)
_face_detectors = {}


def _face_detector(kind):
    """YOLO-Modell (einmal geladen); None, wenn ultralytics oder die Modelldatei fehlt."""
    if kind not in _face_detectors:
        path = os.path.join(COMFY_DIR, "models", "ultralytics", "bbox", FACE_MODELS[kind])
        det = None
        if os.path.isfile(path):
            try:
                from ultralytics import YOLO
                det = YOLO(path)
            except Exception as e:   # Paket fehlt oder passt nicht
                warn("Gesichter/Haende: ultralytics nicht nutzbar:", e)
        _face_detectors[kind] = det
    return _face_detectors[kind]


def _color_name(rgb):
    """Farbwort aus Farbton, Saettigung, Helligkeit (Anime-Farben)."""
    h, s, v = colorsys.rgb_to_hsv(*(c / 255 for c in rgb))
    h *= 360
    if v < 0.22:
        return "black"
    if s < 0.18:
        return "white" if v > 0.75 else "grey"
    if h < 15 or h >= 340:
        return "pink" if s < 0.5 and v > 0.7 else "red"
    if h < 30:
        return "brown" if v < 0.6 else ("orange" if s > 0.6 else "pink" if h < 22 else "brown")
    if h < 70:
        return "yellow" if v > 0.55 else "brown"
    return "green" if h < 165 else "aqua" if h < 195 else "blue" if h < 255 else "purple" if h < 290 else "pink"


def _face_colors(img, box):
    """(Haarfarbe, Augenfarbe) eines Gesichts: Haar = haeufigstes Farbwort im oberen Rand des Rahmens, Augen = die
    buntesten Pixel im Augenband (0,3-0,55 der Hoehe) ohne Haar und Haut. Trefferquote im Test ~3/4 - darum nur fuer
    die Zuordnung und den Vergleich vorher/nachher, nie als Vorgabe im Prompt."""
    x0, y0, x1, y1 = box
    w, h = x1 - x0, y1 - y0

    def px(a, b, side):
        return list(img.crop((int(x0 + side * w), int(y0 + a * h), int(x1 - side * w), int(y0 + b * h))).getdata())

    names = [_color_name(p) for p in px(0.0, 0.15, 0.1)]
    hair = max(set(names), key=names.count) if names else None

    def skin(p):
        hh, s, v = colorsys.rgb_to_hsv(*(c / 255 for c in p))
        return (hh < 0.11 or hh > 0.94) and s < 0.45 and v > 0.7

    eye = [p for p in px(0.3, 0.55, 0.1) if _color_name(p) != hair and not skin(p)]
    eye = sorted(eye, key=lambda p: colorsys.rgb_to_hsv(*(c / 255 for c in p))[1] * max(p) / 255, reverse=True)
    eye = eye[:max(20, len(eye) // 12)]
    eyes = _color_name(tuple(sorted(p[c] for p in eye)[len(eye) // 2] for c in range(3))) if eye else None
    return hair, eyes


def _tag_colors(text):
    """{'hair': farbe, 'eyes': farbe} aus Tags wie 'blonde hair, green eyes' (erste Angabe zaehlt)."""
    out = {}
    for c, what in COLOR_TAG.findall(text or ""):
        c = COLOR_WORD.get(c.lower(), c.lower())
        out.setdefault(what.lower(), c)
    return out


def _assign_faces(faces, hairs, figures, width):
    """Figur je Gesicht {index: figur}: beste Gesamtzuordnung ueber den Farbabstand Haar (gemessen) <-> Haar-Tag der
    Figur, die Position (Streifen von links nach rechts) als kleiner Zuschlag. Gesichter ohne passende Figur fehlen."""
    if not figures or not faces:
        return {}
    want = [_tag_colors(f["text"]).get("hair") for f in figures]

    def color_cost(i, j):
        if not want[j] or not hairs[i]:
            return 60   # unbekannt: neutral, die Position entscheidet
        return math.dist(HAIR_RGB[hairs[i]], HAIR_RGB[want[j]])

    best, cost = {}, float("inf")
    n = min(len(figures), len(faces))
    for perm in itertools.permutations(range(len(faces)), n):
        c = sum(color_cost(i, j) + 40 * abs((faces[i][0] + faces[i][2]) / 2 / width - (j + 0.5) / len(figures))
                for j, i in enumerate(perm))
        if c < cost:
            cost, best = c, {i: j for j, i in enumerate(perm)}
    if len(faces) <= len(figures):   # keine zusaetzliche Person im Bild: jedes Gesicht gehoert zu einer Figur
        return {i: figures[j] for i, j in best.items()}
    return {i: figures[j] for i, j in best.items() if color_cost(i, j) <= FACE_MATCH_MAX}


def _without_colors(text):
    """Szene ohne Haar-/Augenfarben (die gehoeren zu den Figuren, nicht zu jedem Gesicht)."""
    return ", ".join(p for p in (x.strip() for x in str(text or "").split(",")) if p and not re.search(r"\b(eyes|hair)\b", p))


def fix_faces(path, args):
    """Gesichter (abschaltbar: face_fix) und Haende im fertigen Bild (PNG, wird ersetzt) einzeln nachmalen."""
    from PIL import Image, ImageDraw, ImageFilter, PngImagePlugin
    info = args["_faces"]
    kinds = [k for k in ("face", "hand") if k == "hand" or _on(args.get("face_fix", True))]
    if not kinds or not any(_face_detector(k) for k in kinds):
        if kinds and _face_detector("face") is None:
            args["_hints"] = args.get("_hints", []) + [
                "Gesichter/Haende nicht nachgemalt: ultralytics oder models\\ultralytics\\bbox\\face_yolov8s.pt fehlt"]
        return
    if _refine_workflow(info, args, None, "x.png", "x.png", 0)[0] is None:
        return   # Rezept ohne ersten Malschritt aus leerem Latent (z. B. mit Eingabebild): nichts zu tun
    src = Image.open(path)
    meta = {k: v for k, v in src.info.items() if isinstance(v, str)}
    img = src.convert("RGB")
    W, H = img.size
    found = {}
    for k in ("face", "hand"):
        det = _face_detector(k)
        res = det(img, conf=FACE_CONF[k], device="cpu", verbose=False)[0] if det else None
        found[k] = sorted((b.xyxy[0].tolist() for b in res.boxes), key=lambda b: b[0]) if res is not None else []
    faces = found["face"]
    colors = [_face_colors(img, b) for b in faces]
    fmap = _assign_faces(faces, [c[0] for c in colors], info["figures"], W)
    target = 1024 * 1024 * float(info["recipe"].get("megapixel") or 1)
    scene = _without_colors(info["scene"])

    def crop_box(b, k):
        cx, cy, side = (b[0] + b[2]) / 2, (b[1] + b[3]) / 2, max(b[2] - b[0], b[3] - b[1]) * FACE_PAD[k]
        box = (int(max(0, cx - side / 2)), int(max(0, cy - side / 2)), int(min(W, cx + side / 2)), int(min(H, cy + side / 2)))
        return box, math.sqrt(target / max(1, (box[2] - box[0]) * (box[3] - box[1])))

    work = []   # (art, Rahmen, Figur, Gesichtsindex)
    for k in kinds:
        for i, b in enumerate(found[k]):
            if crop_box(b, k)[1] < 1.0:
                continue   # schon gross genug (Ausschnitt ueber 1 MP): Nachmalen braechte nichts
            if k == "face":
                fig = fmap.get(i)
            else:   # Hand: Figur des naechsten Gesichts
                near = min(range(len(faces)), key=lambda j: abs((faces[j][0] + faces[j][2]) / 2 - (b[0] + b[2]) / 2), default=None)
                fig = fmap.get(near)
            work.append((k, b, fig, i))
    if not work:
        return
    job_expect(len(work))
    done = {"face": 0, "hand": 0}
    kept = 0
    for n, (k, b, fig, i) in enumerate(work):
        (X0, Y0, X1, Y1), scale = crop_box(b, k)
        scale = min(4.0, scale)
        tw, th = max(512, int((X1 - X0) * scale) // 8 * 8), max(512, int((Y1 - Y0) * scale) // 8 * 8)
        sx, sy = tw / (X1 - X0), th / (Y1 - Y0)
        old = img.crop((X0, Y0, X1, Y1))
        mask = Image.new("L", (tw, th), 0)
        pad = 0.15 * (b[2] - b[0])
        ImageDraw.Draw(mask).ellipse([(b[0] - X0 - pad) * sx, (b[1] - Y0 - pad) * sy,
                                      (b[2] - X0 + pad) * sx, (b[3] - Y0 + pad) * sy], fill=255)
        mask = mask.filter(ImageFilter.GaussianBlur(max(6, tw // 24)))
        part = dict(info, scene=", ".join(x for x in (FACE_TAGS[k], scene) if x))
        wf, _ = _refine_workflow(part, args, fig["key"] if fig else None,
                                 store_input(old.resize((tw, th), Image.LANCZOS), "face.png"),
                                 store_input(mask.convert("RGB"), "face_mask.png"), info["seed"] + 101 + n, FACE_DENOISE[k])
        res = _comfy_first_image(_comfy_run(wf, TIMEOUT_SEC)).resize((X1 - X0, Y1 - Y0), Image.LANCZOS)
        img.paste(res, (X0, Y0), mask.resize(res.size, Image.LANCZOS))
        if k == "face" and fig:   # Sicherheitsnetz: Augenfarbe der Figur stimmte vorher, jetzt nicht mehr -> altes Gesicht
            want = _tag_colors(fig["text"]).get("eyes")
            if want and colors[i][1] == want and _face_colors(img, b)[1] != want:
                img.paste(old, (X0, Y0))
                kept += 1
                continue
        done[k] += 1
    png = PngImagePlugin.PngInfo()
    for key, v in meta.items():
        if key == "lokalki":
            try:
                v = json.dumps(dict(json.loads(v), faces_fixed=done["face"], hands_fixed=done["hand"]), ensure_ascii=False)
            except ValueError:
                pass
        png.add_text(key, v)
    img.save(path, "PNG", pnginfo=png)
    text = (f"{done['face']} Gesicht(er), " if "face" in kinds else "") + f"{done['hand']} Hand/Haende nachgemalt"
    if info["figures"] and done["face"]:
        text += f" ({len(fmap)} den Figuren zugeordnet)"
    if kept:
        text += f"; {kept} Gesicht(er) unveraendert gelassen (Augenfarbe der Figur waere verloren gegangen)"
    args["_hints"] = args.get("_hints", []) + [text]


CHARACTER_IMAGES = ("reference.png", "reference.jpg", "reference.webp")
PREVIEW_IMAGES = ("preview.jpg", "preview.png", "preview.webp")
_preview_failed = {}   # Ordner -> Zeitpunkt des letzten Fehlschlags (nicht bei jedem Aufruf erneut bei Civitai fragen)
_preview_warned = set()   # Ordner, deren Fehlschlag schon als Warnung im Protokoll steht


def card_sources(x):
    """Civitai-Links (_source) aller LoRAs einer Figur bzw. eines Extras."""
    return [str(lo.get("_source") or "") for lo in (x.get("loras") or {}).values() if "civitai.com/models/" in str(lo.get("_source") or "")]


def _civitai_get(url, timeout=20):
    headers = {"User-Agent": "comfy-mcp"}
    if os.environ.get("CIVITAI_TOKEN"):
        headers["Authorization"] = "Bearer " + os.environ["CIVITAI_TOKEN"]
    with urllib.request.urlopen(urllib.request.Request(url, headers=headers), timeout=timeout) as resp:
        return resp.read(), resp.headers.get("Content-Type", "")


NSFW_LEVELS = {"none": 1, "soft": 2, "mature": 4, "x": 8}


def civitai_preview(folder, sources):
    """Vorschaubild aus dem Ordner (preview.*) oder einmalig von Civitai holen: das zahmste Bild der verlinkten
    Modellversion. Gibt (Pfad, nsfwLevel) zurueck oder (None, 0). nsfwLevel wie bei Civitai: 1 jugendfrei, 2 leicht,
    4 freizuegig, 8+ explizit. Gespeichert als preview.<endung> + preview.json (bleibt privat wie die Figur)."""
    meta_path = os.path.join(folder, "preview.json")
    for n in PREVIEW_IMAGES:
        p = os.path.join(folder, n)
        if os.path.isfile(p):
            meta = _load_json(meta_path, {}) if os.path.isfile(meta_path) else {}
            return p, int((meta or {}).get("nsfwLevel") or 1)
    if not sources or time.time() - _preview_failed.get(folder, 0) < 3600:
        return None, 0
    for src in sources:
        m = re.search(r"civitai\.com/models/(\d+)", src)
        v = re.search(r"modelVersionId=(\d+)", src)
        if not m:
            continue
        try:
            if v:
                data = json.loads(_civitai_get(f"https://civitai.com/api/v1/model-versions/{v.group(1)}")[0])
                images = data.get("images") or []
            else:
                data = json.loads(_civitai_get(f"https://civitai.com/api/v1/models/{m.group(1)}")[0])
                images = ((data.get("modelVersions") or [{}])[0] or {}).get("images") or []

            def level(i):
                lv = i.get("nsfwLevel")
                if isinstance(lv, int):
                    return lv
                return NSFW_LEVELS.get(str(i.get("nsfw") or lv or "none").lower(), 1)
            images = [i for i in images if i.get("url") and i.get("type", "image") == "image"]
            if not images:
                continue
            pick = min(images, key=level)
            # kleine Fassung statt Original (Civitai liefert per /width=450/ verkleinert)
            body, ctype = _civitai_get(re.sub(r"/original=true/", "/width=450/", pick["url"]), timeout=30)
            ext = ".png" if "png" in ctype else ".webp" if "webp" in ctype else ".jpg"
            path = os.path.join(folder, "preview" + ext)
            with open(path, "wb") as fh:
                fh.write(body)
            with open(meta_path, "w", encoding="utf-8") as fh:
                json.dump({"nsfwLevel": level(pick), "source": src, "image": pick["url"]}, fh, indent=1)
            return path, level(pick)
        except Exception as e:  # Netz, Civitai, kaputte Antwort: spaeter noch einmal
            if folder in _preview_warned:   # je Figur nur einmal melden (Neuversuch stuendlich, siehe oben)
                log(f"Civitai-Vorschau fuer {os.path.basename(folder)} wieder nicht geladen: {e}")
            else:
                _preview_warned.add(folder)
                warn(f"Civitai-Vorschau fuer {os.path.basename(folder)} nicht geladen: {e}")
    _preview_failed[folder] = time.time()
    return None, 0


def character_image(name):
    """Bild einer Figur: reference.png im Figurenordner, sonst Vorschau von Civitai. Gibt (Pfad, nsfwLevel) oder (None, 0)."""
    f = load_characters().get(str(name).strip().lower())
    if not f:
        return None, 0
    for n in CHARACTER_IMAGES:
        p = os.path.join(f["_folder"], n)
        if os.path.isfile(p):
            return p, 1
    return civitai_preview(f["_folder"], card_sources(f))


def extra_image(name):
    """Vorschau eines Extras (von Civitai, zwischengespeichert im Extra-Ordner). Gibt (Pfad, nsfwLevel) oder (None, 0)."""
    x = load_extras().get(str(name).strip().lower())
    if not x:
        return None, 0
    return civitai_preview(x["_folder"], card_sources(x))


def has_card_image(x, own=()):
    return (any(os.path.isfile(os.path.join(x["_folder"], n)) for n in own + PREVIEW_IMAGES)
            or bool(card_sources(x)))


def local_cards():
    """Private Zusatzkarten (cards.local.json): Kategorien im Format von Chat/ui/cards/catalog.json. NSFW-Karten
    stehen nur hier - so kommen sie weder ins Repo noch in die veroeffentlichte exe des Chats."""
    try:
        data = _load_json(os.path.join(HERE, "cards.local.json"), {}) or {}
    except RuntimeError as e:   # kaputtes JSON: Chat zeigt dann nur die Karten aus dem Repo
        warn(e)
        return []
    cats = data.get("categories") if isinstance(data, dict) else None
    return cats if isinstance(cats, list) else []


def character_cards():
    """Figuren fuer die Karten im Bilder-Reiter des Chats: Name, Anzeigename, Outfits, NSFW-tauglich, Bild vorhanden."""
    cards = []
    for f in load_characters().values():
        cards.append({"name": f["name"], "display_name": f.get("display_name") or f["name"],
                      "outfits": [o for o in (f.get("outfits") or {}) if o != "default"],
                      "adult": bool(f.get("adult")), "families": lora_families(f),
                      "image": has_card_image(f, CHARACTER_IMAGES)})
    return cards


def extra_cards():
    """Extras (Zusatz-LoRAs) fuer die Karten im Bilder-Reiter des Chats: Name, Anzeigename, Art, Beschreibung, Bild."""
    return [{"name": x["name"], "display_name": x.get("display_name") or x["name"],
             "kind": EXTRA_KINDS.get(x.get("kind", ""), x.get("kind", "")), "description": x.get("description", ""),
             "families": lora_families(x), "tags_only": bool(x.get("tags")) and not x.get("loras"),
             "image": has_card_image(x)} for x in load_extras().values()]


def lora_families(x):
    """Modellfamilien, fuer die eine Figur bzw. ein Extra eine vorhandene LoRA-Datei hat."""
    return sorted(fam for fam, lo in (x.get("loras") or {}).items() if lo.get("file") and lora_exists(lo["file"]))


def list_characters(args):
    chars = load_characters()
    if not chars:
        return [{"type": "text", "text": f"Keine Figuren in {CHARACTER_DIR}"}]
    lines = []
    for f in chars.values():
        parts = []
        for fam, lo in (f.get("loras") or {}).items():
            parts.append(f"{fam}: {'bereit' if lora_exists(lo['file']) else 'Datei fehlt (' + lo['file'] + ')'}")
        lines.append(f"- {f['name']} ({f.get('display_name', '')}), Aliase: {', '.join(f.get('aliases', [])) or '-'}; "
                      f"LoRAs: {'; '.join(parts) or 'keine'}; Outfits: {', '.join(f.get('outfits') or {}) or '-'}; "
                      f"NSFW: {'ja' if f.get('adult') else 'nein'}")
    lines.append("Mit LoRA passt eine Figur zu allen Rezepten dieser Modellfamilie (anima-*, illustrious-*, ...). "
                  "Andere Rezepte bekommen nur die Beschreibung.")
    return [{"type": "text", "text": "\n".join(lines)}]


# ---------------------------------------------------------------- Workflow fuellen

# Bildausschnitt fuer Sticker-Rezepte: (Tags fuer anima/illustrious, Text fuer Flux)
CROPS = {
    "full_body": ("full body", "full body, the whole character visible from head to toe"),
    "upper_body": ("upper body", "upper body only, from the waist up"),
    "shoulders": ("portrait, head and shoulders", "head and shoulders only, cropped at the shoulders"),
    "head": ("face, close-up", "close-up of the head and face only"),
}
# deutsche Namen bleiben gueltig
CROP_ALIAS = {"ganzkoerper": "full_body", "ganz": "full_body", "full body": "full_body", "koerper": "full_body",
              "oberkoerper": "upper_body", "oberkörper": "upper_body", "upper body": "upper_body", "taille": "upper_body",
              "schulter": "shoulders", "schultern": "shoulders", "shoulder": "shoulders", "brust": "shoulders",
              "portrait": "shoulders", "portraet": "shoulders", "emoji": "shoulders", "büste": "shoulders",
              "buste": "shoulders", "kopf": "head", "gesicht": "head", "face": "head", "close-up": "head"}
# Kleidung unterhalb der Taille: faellt bei engem Ausschnitt aus dem Outfit (sonst malt das Modell
# Schuhe/Hose irgendwohin, z. B. als zweite kleine Figur vor dem Bild)
BELOW_WAIST = re.compile(r"\b(footwear|boots?|shoes?|sandals?|socks?|kneehighs?|thighhighs?|pantyhose|legwear|"
                         r"leggings|pants|trousers|shorts|skirt|jeans|loafers|sneakers)\b", re.I)
# bei Kopf/Schultern zusaetzlich alles an der Huefte
HIP = re.compile(BELOW_WAIST.pattern[:-3] + r"|sash|belt|pouch|bag|holster)\b", re.I)
# Hintergrundfarbe zum Freistellen (Chroma-Key): eine Farbe, die in der Figur nicht vorkommt
BACKGROUNDS = {"green": ("green background", "bright green"), "blue": ("blue background", "bright blue")}

NUM_PH = re.compile(r"^%(TARGET_W|TARGET_H|EDIT_W|EDIT_H|STRENGTH|LENGTH)(?::([0-9.]+))?%$")
PBN_KEYS = ("colors", "detail", "palette", "title", "paper", "orientation", "lines")
# deutsche Werte fuer den Malen-nach-Zahlen-Knoten bleiben gueltig (der Knoten selbst kennt nur die englischen)
PBN_VALUE_ALIAS = {"detail": {"sehr-fein": "very_fine", "fein": "fine", "mittel": "medium", "grob": "coarse"},
                   "palette": {"keine": "none"}}
MODEL_LOADERS = ("UNETLoader", "CheckpointLoaderSimple")


def _is_empty_latent(node):
    ct = node.get("class_type", "") if isinstance(node, dict) else ""
    return ct.startswith("Empty") and "Latent" in ct


def apply_size_args(wf, width, height):
    """width/height nur auf leere Latents anwenden (nicht auf Skalier-Knoten)."""
    if not (width and height):
        return
    for node in wf.values():
        ok = _is_empty_latent(node) or node.get("class_type") == "Flux2Scheduler"
        inputs = node.get("inputs", {}) if ok else {}
        if isinstance(inputs.get("width"), int) and isinstance(inputs.get("height"), int):
            inputs["width"], inputs["height"] = int(width), int(height)


def fill_workflow(wf, prompt, negative, seed, extra, vals, prompt_required=True):
    found_prompt = False
    for node in wf.values():
        inputs = node.get("inputs", {}) if isinstance(node, dict) else {}
        if node.get("class_type") == "PaintByNumbers":
            for k in PBN_KEYS:
                if extra.get(k) not in (None, ""):
                    v = str(extra[k]).strip()
                    inputs[k] = int(v) if k == "colors" else PBN_VALUE_ALIAS.get(k, {}).get(v.lower(), v)
        for key, val in list(inputs.items()):
            if isinstance(val, str):
                m = NUM_PH.match(val)
                if m:
                    ph, default = m.group(1), m.group(2)
                    if ph == "STRENGTH":
                        s = extra.get("strength")
                        inputs[key] = min(0.9, max(0.05, float(s))) if s not in (None, "") else float(default or 0.3)
                    else:
                        inputs[key] = int(vals[ph])
                    continue
                if val in ("%IMAGE%", "%IMAGE2%"):
                    inputs[key] = vals[val.strip("%")]
                    continue
                if "%PROMPT%" in val:
                    val = val.replace("%PROMPT%", prompt)
                    found_prompt = True
                if "%NEGATIVE%" in val:
                    val = val.replace("%NEGATIVE%", negative or "")
                if "%DESCRIPTION%" in val:
                    val = val.replace("%DESCRIPTION%", (extra.get("description") or "").strip())
                for ph in ("CROP", "BACKGROUND"):
                    val = val.replace(f"%{ph}%", extra.get("_" + ph.lower() + "_value") or "")
                val = re.sub(r",(\s*,)+", ",", val)
                inputs[key] = re.sub(r"(,\s*)+$", "", val.strip())
            if key in ("seed", "noise_seed") and isinstance(val, int):
                inputs[key] = seed
    if prompt_required and not found_prompt:
        raise RuntimeError("Im Workflow fehlt der Platzhalter %PROMPT%.")
    return wf


def inject_lora(wf, filename, strength, target=None):
    """LoraLoaderModelOnly hinter den (ersten) Modell-Lader haengen."""
    if any(n.get("class_type") in ("LoraLoaderModelOnly", "LoraLoader") and n.get("inputs", {}).get("lora_name") == filename
           for n in wf.values()):
        return   # schon geladen (z. B. als Stil und als Extra)
    src = target or next((k for k, n in wf.items() if n.get("class_type") in MODEL_LOADERS), None)
    if not src:
        raise RuntimeError("Im Workflow gibt es keinen Modell-Lader fuer die LoRA.")
    new_id = f"lora{len([k for k in wf if k.startswith('lora')]) + 1}"
    for n in wf.values():
        for k, v in n.get("inputs", {}).items():
            if v == [src, 0]:
                n["inputs"][k] = [new_id, 0]
    wf[new_id] = {"class_type": "LoraLoaderModelOnly",
                  "inputs": {"model": [src, 0], "lora_name": filename, "strength_model": float(strength)}}


# ---------------------------------------------------------------- Groessen / Eingabebild

def _r16(x):
    return max(64, int(round(x / 16.0)) * 16)


def _scale_long(w, h, long_side):
    f = long_side / float(max(w, h))
    return _r16(w * f), _r16(h * f)


def _scale_mp(w, h, mp):
    f = min(1.0, math.sqrt(mp * 1_000_000 / float(w * h)))
    return _r16(w * f), _r16(h * f)


def _parse_size(v):
    """4096, '4096', '4k', '3K' -> lange Seite in Pixeln."""
    if v in (None, ""):
        return None
    s = str(v).strip().lower().replace("px", "")
    try:
        return int(float(s[:-1]) * 1024) if s.endswith("k") else int(float(s))
    except ValueError:
        raise RuntimeError(f"target_size '{v}' nicht verstanden (z. B. 4096 oder 4k).")


# Geschickte Eingabebilder (POST /upload, Links, Base64): nur Zwischenablage fuer Werkzeuge, nicht im Bilder-Ordner
# (der zeigt nur Erzeugtes). Nach einem Tag weg; der Chat laedt einen Anhang erst hoch, wenn ein Werkzeug ihn braucht.
UPLOAD_DIR = os.path.join(tempfile.gettempdir(), "local_ai_mcp_uploads")
OLD_UPLOAD_DIR = "_uploads"   # frueher im Bilder-Ordner; wird nicht mehr aufgelistet
UPLOAD_MAX_AGE = 24 * 3600
MAX_UPLOAD = 50 * 1024 * 1024


def cleanup_stale_uploads():
    """Geschickte Eingabebilder, aelter als UPLOAD_MAX_AGE, loeschen."""
    if not os.path.isdir(UPLOAD_DIR):
        return
    now = time.time()
    for f in os.listdir(UPLOAD_DIR):
        p = os.path.join(UPLOAD_DIR, f)
        try:
            if os.path.isfile(p) and now - os.path.getmtime(p) > UPLOAD_MAX_AGE:
                os.remove(p)
        except OSError:
            pass


def save_upload(data, name):
    """Hochgeladenes/geschicktes Bild in UPLOAD_DIR ablegen; gibt den Dateinamen zurueck."""
    if not data:
        raise RuntimeError("Leeres Bild.")
    if len(data) > MAX_UPLOAD:
        raise RuntimeError(f"Bild zu gross (hoechstens {MAX_UPLOAD // 1024 // 1024} MB).")
    base = re.sub(r"[^A-Za-z0-9._-]+", "_", os.path.basename(name or ""))[-60:].lstrip("._") or "image.png"
    if "." not in base:
        base += ".png"
    filename = f"{uuid.uuid4().hex[:8]}_{base}"
    os.makedirs(UPLOAD_DIR, exist_ok=True)
    cleanup_stale_uploads()
    with open(os.path.join(UPLOAD_DIR, filename), "wb") as f:
        f.write(data)
    return filename


FRAME_SIZE = 768   # laengste Seite der Einzelbilder (wie im Chat)


def _frame_png(im):
    """Ein Einzelbild verkleinert als PNG-Bytes."""
    from io import BytesIO
    im = im.convert("RGBA") if im.mode in ("P", "LA", "RGBA") else im.convert("RGB")
    im.thumbnail((FRAME_SIZE, FRAME_SIZE))
    buf = BytesIO()
    im.save(buf, "PNG")
    return buf.getvalue()


def split_frames(data, name, count=12):
    """Animation (GIF, WebP, MP4, WebM) in count gleichmaessig verteilte Einzelbilder zerlegen - fuer den Chat, wenn sein
    eingebauter Browser das nicht kann (z. B. unter Linux). GIF/WebP mit Pillow, Videos mit ffmpeg.
    Ergebnis: {"frames": [{"data": <PNG base64>, "t": <Sekunden>}], "duration": <Sekunden oder None>}."""
    from io import BytesIO
    from PIL import Image
    count = max(1, min(int(count or 12), 48))
    ext = os.path.splitext(name or "")[1].lower()
    frames, duration = [], None
    if ext in (".mp4", ".webm") or data[4:8] == b"ftyp" or data[:4] == b"\x1a\x45\xdf\xa3":
        import subprocess
        if HERE not in sys.path:
            sys.path.insert(0, HERE)
        import animation_export as ae
        ff = ae.find_ffmpeg(_path(S.get("ffmpeg"), r"..\Tools\ffmpeg\bin\ffmpeg.exe"))
        if not ff:
            raise RuntimeError("ffmpeg fehlt")
        probe = os.path.join(os.path.dirname(ff), "ffprobe" + (".exe" if ff.lower().endswith(".exe") else ""))
        no_window = getattr(subprocess, "CREATE_NO_WINDOW", 0)
        with tempfile.TemporaryDirectory() as tmp:
            src = os.path.join(tmp, "in" + (ext if ext in (".mp4", ".webm") else ".mp4"))
            with open(src, "wb") as f:
                f.write(data)
            if os.path.isfile(probe):
                r = subprocess.run([probe, "-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", src],
                                   capture_output=True, text=True, creationflags=no_window)
                try:
                    duration = float(r.stdout.strip())
                except ValueError:
                    duration = None
            if not duration or duration <= 0:
                raise RuntimeError("Laenge des Videos unbekannt")
            # Bild k bei (k + 0,5) * Laenge/count - je Bild an die Stelle spulen (genau, auch beim letzten Bild)
            step = duration / count
            vf = f"scale=w=min({FRAME_SIZE}\\,iw):h=min({FRAME_SIZE}\\,ih):force_original_aspect_ratio=decrease"
            for k in range(count):
                t = (k + 0.5) * step
                r = subprocess.run([ff, "-loglevel", "error", "-ss", f"{t:.3f}", "-i", src, "-frames:v", "1", "-vf", vf,
                                    "-f", "image2pipe", "-c:v", "png", "-"], capture_output=True, creationflags=no_window)
                if r.returncode == 0 and r.stdout:
                    frames.append({"data": base64.b64encode(r.stdout).decode("ascii"), "t": round(t, 2)})
    else:
        with Image.open(BytesIO(data)) as im:
            n = getattr(im, "n_frames", 1)
            starts, t = [], 0.0
            for i in range(n):   # Startzeit jedes Bildes aus den Bilddauern
                im.seek(i)
                starts.append(t)
                t += (im.info.get("duration") or 100) / 1000
            duration = round(t, 2)
            k = min(n, count)
            picks = sorted({0 if k == 1 else round(i * (n - 1) / (k - 1)) for i in range(k)})
            for i in picks:
                im.seek(i)
                frames.append({"data": base64.b64encode(_frame_png(im.copy())).decode("ascii"), "t": round(starts[i], 2)})
    if not frames:
        raise RuntimeError("keine Einzelbilder")
    return {"frames": frames, "duration": duration}


def resolve_image(value):
    """Eingabebild als Pfad auf diesem PC. Erlaubt: Pfad, 'upload:<name>' (POST /upload),
    http(s)-Link, Data-URL (data:image/png;base64,...) oder reines Base64."""
    v = str(value or "").strip().strip('"')
    if not v:
        return v
    if v.lower().startswith("upload:"):
        p = os.path.join(UPLOAD_DIR, os.path.basename(v[7:].strip()))
        if not os.path.isfile(p):   # aeltere Chats: Upload noch im frueheren Ordner
            p = os.path.join(OUTPUT_DIR, OLD_UPLOAD_DIR, os.path.basename(v[7:].strip()))
        if not os.path.isfile(p):
            # die KI schreibt oft upload:<Dateiname> fuer ein fertiges Bild - dann aus dem Bilder-Ordner nehmen
            q = os.path.join(OUTPUT_DIR, os.path.basename(v[7:].strip()))
            if not os.path.isfile(q):
                raise RuntimeError(f"Hochgeladenes Bild nicht gefunden: {v}. Fertige Bilder: absoluter Pfad aus "
                                   "'Gespeichert:' oder nur der Dateiname.")
            p = q
        return p
    if re.match(r"(?i)https?://", v):
        req = urllib.request.Request(v, headers={"User-Agent": "comfy-mcp"})
        try:
            with urllib.request.urlopen(req, timeout=60) as resp:
                data = resp.read(MAX_UPLOAD + 1)
        except (urllib.error.URLError, OSError) as e:
            raise RuntimeError(f"Bild-Link nicht geladen ({v}): {e}")
        name = os.path.basename(urllib.parse.urlparse(v).path) or "link.png"
        return os.path.join(UPLOAD_DIR, save_upload(data, name))
    ext, b64 = None, None
    if v.lower().startswith("data:"):
        header, _, b64 = v.partition(",")
        m = re.search(r"image/(\w+)", header)
        ext = m.group(1) if m else "png"
    elif len(v) > 256 and re.fullmatch(r"[A-Za-z0-9+/=\s]+", v):
        b64, ext = v, "png"
    if b64 is not None:
        try:
            data = base64.b64decode(re.sub(r"\s+", "", b64), validate=True)
        except ValueError:
            raise RuntimeError("Bild als Base64 nicht lesbar.")
        return os.path.join(UPLOAD_DIR, save_upload(data, "image." + ext.replace("jpeg", "jpg")))
    # nur ein Dateiname (oder ein Pfad, den es hier nicht gibt): fertiges Bild im Bilder-Ordner
    if not os.path.isfile(v) and os.path.isfile(os.path.join(OUTPUT_DIR, os.path.basename(v.replace("\\", "/")))):
        return os.path.join(OUTPUT_DIR, os.path.basename(v.replace("\\", "/")))
    return v


def prepare_image(path):
    """Bild einlesen (Drehung aus EXIF, Transparenz -> weiss), als PNG nach ComfyUI\\input legen."""
    path = (path or "").strip().strip('"')
    if not path or not os.path.isfile(path):
        raise RuntimeError(f"Bild nicht gefunden: {path or '(kein Pfad angegeben, Parameter image)'}")
    from PIL import Image, ImageOps
    Image.MAX_IMAGE_PIXELS = 400_000_000
    im = ImageOps.exif_transpose(Image.open(path))
    if im.mode in ("RGBA", "LA") or (im.mode == "P" and "transparency" in im.info):
        im = im.convert("RGBA")
        bg = Image.new("RGB", im.size, (255, 255, 255))
        bg.paste(im, mask=im.split()[3])
        im = bg
    else:
        im = im.convert("RGB")
    return store_input(im, path), im.size


def store_input(im, path):
    """Bild als PNG nach ComfyUI\\input legen (MCP auf einem anderen Rechner: hochladen); gibt den Dateinamen zurueck."""
    from io import BytesIO
    base = re.sub(r"[^A-Za-z0-9_-]+", "_", os.path.splitext(os.path.basename(path))[0])[:40]
    name = f"mcp_{uuid.uuid4().hex[:8]}_{base}.png"
    if os.path.isdir(COMFY_INPUT_DIR):
        im.save(os.path.join(COMFY_INPUT_DIR, name), "PNG", compress_level=1)
        job = getattr(_job_local, "job", None)
        if job is not None:   # nach dem Auftrag wieder weg (_cleanup_comfy)
            job.inputs.append(name)
    else:  # MCP laeuft nicht neben ComfyUI: hochladen
        buf = BytesIO()
        im.save(buf, "PNG", compress_level=1)
        b = uuid.uuid4().hex
        data = (f'--{b}\r\nContent-Disposition: form-data; name="image"; filename="{name}"\r\n'
                f'Content-Type: image/png\r\n\r\n').encode() + buf.getvalue() + \
               (f'\r\n--{b}\r\nContent-Disposition: form-data; name="overwrite"\r\n\r\ntrue\r\n'
                f'--{b}--\r\n').encode()
        res = http("POST", "/upload/image", data=data, ctype="multipart/form-data; boundary=" + b,
                   timeout=TIMEOUT_SEC)
        name = res.get("name", name)
    return name


def _skip_upscalers(wf):
    """Hochskalierer entfernen und seinen Eingang direkt weiterreichen."""
    for nid in [k for k, n in wf.items() if n.get("class_type") == "ImageUpscaleWithModel"]:
        node = wf.pop(nid)
        src, loader = node["inputs"].get("image"), node["inputs"].get("upscale_model")
        for other in wf.values():
            for k, v in other.get("inputs", {}).items():
                if isinstance(v, list) and len(v) == 2 and v[0] == nid:
                    other["inputs"][k] = src
        if isinstance(loader, list):
            used = any(isinstance(v, list) and v and v[0] == loader[0]
                       for o in wf.values() for v in o.get("inputs", {}).values())
            if not used:
                wf.pop(loader[0], None)


def plan_sizes(wf, args, edit_mp=None, target_min=1024, size_from="image"):
    text = json.dumps(wf)
    edit_mp = edit_mp or EDIT_MP
    vals, info = {}, []
    if "%IMAGE%" in text:
        name, (bw, bh) = prepare_image(args.get("image"))
        vals["IMAGE"] = name
        info.append(f"Eingabe {bw}x{bh}")
        if "%IMAGE2%" in text:
            if not args.get("image2"):
                raise RuntimeError("Dieses Rezept braucht ein zweites Bild (Parameter image2 = absoluter Pfad).")
            vals["IMAGE2"], (b2w, b2h) = prepare_image(args.get("image2"))
            info.append(f"Bild 2 {b2w}x{b2h}")
    else:
        lat = next((n["inputs"] for n in wf.values() if _is_empty_latent(n)
                    and isinstance(n.get("inputs", {}).get("width"), int)), None)
        bw, bh = (lat["width"], lat["height"]) if lat else (1024, 1024)
        if "%TARGET_W%" not in text:
            info.append(f"Groesse {bw}x{bh}")
    src_w, src_h = bw, bh
    if "%EDIT_W%" in text:
        src_w, src_h = _scale_mp(bw, bh, edit_mp)
        vals["EDIT_W"], vals["EDIT_H"] = src_w, src_h
        info.append(f"Bearbeitung {src_w}x{src_h}")
    if size_from == "latent":  # Ausgabegroesse kommt vom leeren Latent (z. B. Referenz-Rezepte)
        lat = next((n["inputs"] for n in wf.values() if _is_empty_latent(n)
                    and isinstance(n.get("inputs", {}).get("width"), int)), None)
        if lat:
            bw, bh = src_w, src_h = lat["width"], lat["height"]
            info.append(f"Groesse {bw}x{bh}")
    for n in wf.values():
        if n.get("class_type") == "ImageScaleBy":
            f = float(n["inputs"].get("scale_by", 1))
            src_w, src_h = int(src_w * f), int(src_h * f)
    if "%TARGET_W%" not in text and "%IMAGE%" not in text and (src_w, src_h) != (bw, bh):
        info.append(f"Ausgabe {src_w}x{src_h} (Hires-Fix)")   # z. B. Stufe normal mit Hires-Fix
    if "%TARGET_W%" in text:
        target = _parse_size(args.get("target_size"))
        if not target:
            target = max(2048, max(bw, bh)) if "%IMAGE%" in text else 4096
        target = min(MAX_SIDE, max(target_min, target))
        vals["TARGET_W"], vals["TARGET_H"] = _scale_long(bw, bh, target)
        info.append(f"Ausgabe {vals['TARGET_W']}x{vals['TARGET_H']}")
        if target / float(max(src_w, src_h)) <= 1.05:
            _skip_upscalers(wf)
    return vals, info


MODEL_DIRS = {"UNETLoader": ("unet_name", ("diffusion_models", "unet")),
              "CheckpointLoaderSimple": ("ckpt_name", ("checkpoints",)),
              "CLIPLoader": ("clip_name", ("text_encoders", "clip")),
              "VAELoader": ("vae_name", ("vae",)),
              "UpscaleModelLoader": ("model_name", ("upscale_models",)),
              "ControlNetLoader": ("control_net_name", ("controlnet",)),
              "LoraLoaderModelOnly": ("lora_name", ("loras",)),
              "LoraLoader": ("lora_name", ("loras",)),
              "CreateHookLoraModelOnly": ("lora_name", ("loras",)),   # LoRA nur im Bereich einer Figur
              "LoadBackgroundRemovalModel": ("bg_removal_name", ("background_removal",)),
              "LoadToonOutModel": ("model_name", ("background_removal",)),
              "FrameInterpolationModelLoader": ("model_name", ("frame_interpolation",))}
CUSTOM_NODES = {"ApplyTiledDiffusion": "ComfyUI-MooshieTiledDiffusion",
                "UltimateSDUpscaleNoUpscale": "ComfyUI_UltimateSDUpscale",
                "PaintByNumbers": "comfyui-paint-by-numbers", "MalenNachZahlen": "comfyui-paint-by-numbers",
                "LoadToonOutModel": "comfyui-toonout", "WanVideoNAG": "ComfyUI-KJNodes"}


def load_model_list():
    """Download-Quellen der Modelldateien: models.json (Repo) + models.local.json (privat, z. B. eigene Rezepte)."""
    entries = dict((_load_json(os.path.join(HERE, "models.json"), {}) or {}).get("files", {}))
    if os.path.isdir(RECIPE_DIR):   # eigenstaendige Rezepte bringen ihre Download-Quellen in recipe.json mit
        for d in os.listdir(RECIPE_DIR):
            try:
                rec = _load_json(os.path.join(RECIPE_DIR, d, "recipe.json"), {}) or {}
            except RuntimeError:
                continue
            for k, v in (rec.get("downloads") or {}).items():
                entries.setdefault(k, v)
    entries.update((_load_json(os.path.join(HERE, "models.local.json"), {}) or {}).get("files", {}))
    return entries


def required_files(wf):
    """(Dateiname, Ordner unter models, moegliche Ordner) aller Modelldateien eines Workflows."""
    result = []
    for n in wf.values():
        ct = n.get("class_type")
        if ct in MODEL_DIRS:
            key, dirs = MODEL_DIRS[ct]
            fname = n.get("inputs", {}).get(key)
            if isinstance(fname, str) and not fname.startswith("%"):
                result.append((fname, dirs[0], dirs))
    return result


def _exists(fname, dirs):
    models = os.path.join(COMFY_DIR, "models")
    return any(os.path.isfile(os.path.join(models, d, fname.replace("\\", os.sep))) for d in dirs)


def missing_files(wf):
    if not os.path.isdir(os.path.join(COMFY_DIR, "models")):
        return []
    sources = load_model_list()
    missing = []
    for fname, folder, dirs in required_files(wf):
        if not _exists(fname, dirs):
            hint = "; laden: Local AI Manager -> Bilder & Rezepte" if os.path.basename(fname) in sources else ""
            missing.append(f"{fname} (gehoert nach models\\{folder}{hint})")
    for n in wf.values():
        ct = n.get("class_type")
        if ct in CUSTOM_NODES and not os.path.isdir(os.path.join(COMFY_DIR, "custom_nodes", CUSTOM_NODES[ct])):
            missing.append(f"Zusatz-Node {CUSTOM_NODES[ct]} (gehoert nach custom_nodes)")
    return sorted(set(missing))


def _wf_file(r, args):
    """Workflow-Datei waehlen; workflow_when = {"param=wert": "datei.json" | "!Fehlertext"}."""
    for cond, target in (r.get("workflow_when") or {}).items():
        p, _, v = cond.partition("=")
        if str(args.get(p, "")).strip().lower() == v.strip().lower():
            if target.startswith("!"):
                raise RuntimeError(target[1:])
            return target
    return r.get("workflow", "workflow.json")


def load_wf(r, fname):
    path = os.path.join(r["_folder"], fname)
    wf = _load_json(path)
    if wf is None:
        raise RuntimeError(f"Workflow {path} fehlt.")
    if "nodes" in wf and "links" in wf:
        raise RuntimeError(f"{path} ist im normalen Format. In ComfyUI mit 'Export (API)' speichern.")
    # eigene Sampler-Werte aus recipes.local.json (nur vorhandene, feste Werte - keine Platzhalter)
    for kid, values in ((r.get("_nodes") or {}).get(fname) or {}).items():
        node = wf.get(kid)
        if not isinstance(node, dict):
            continue
        for k, v in values.items():
            prev = node.get("inputs", {}).get(k)
            if k in SAMPLER_FIELDS and prev is not None and not (isinstance(prev, str) and prev.startswith("%")):
                node["inputs"][k] = v
    return wf


SAMPLER_FIELDS = ("steps", "cfg", "sampler_name", "scheduler", "denoise")
MODEL_EXTENSIONS = (".safetensors", ".ckpt", ".pt", ".pth", ".bin", ".gguf", ".sft", ".onnx")


def catalog():
    """Fuer den Local AI Manager (Aufruf --catalog): Rezepte samt Modelldateien und Sampler-Werten,
    alle Modelldateien unter models (mit Nutzung und Quelle) und die Figuren."""
    models = os.path.join(COMFY_DIR, "models")
    sources = load_model_list()
    local = load_recipes_local()
    files = {}

    def entry(folder, rel):
        rel = rel.replace("\\", "/")
        key = folder + "/" + rel
        e = files.get(key)
        if e is None:
            path = os.path.join(models, folder, rel.replace("/", os.sep))
            q = sources.get(os.path.basename(rel), {})
            e = files[key] = {"folder": folder, "file": rel, "path": path, "exists": os.path.isfile(path),
                              "size": os.path.getsize(path) if os.path.isfile(path) else q.get("size", 0),
                              "url": q.get("url"), "page": q.get("page"), "license": q.get("license"),
                              "sha256": q.get("sha256"), "recipes": [], "characters": [], "extras": []}
        return e

    # alles, was auf der Platte liegt
    if os.path.isdir(models):
        for root, _, names in os.walk(models):
            rel_folder = os.path.relpath(root, models)
            if rel_folder == ".":
                continue
            parts = rel_folder.replace("\\", "/").split("/")
            for n in names:
                if n.lower().endswith(MODEL_EXTENSIONS):
                    entry(parts[0], "/".join(parts[1:] + [n]))
    # Dateien, die der Bild-MCP selbst braucht (in keinem Rezept): im Manager nicht als ungenutzt zeigen
    entry("diffusion_models", DETECT_MODEL)["purpose"] = "Bild-MCP: Figuren nachmalen (Personenerkennung)"
    for kind, fname in FACE_MODELS.items():
        entry("ultralytics", "bbox/" + fname)["purpose"] = \
            "Bild-MCP: " + ("Gesichter" if kind == "face" else "Haende") + " nachmalen (Erkennung, braucht Paket ultralytics)"
    entry("controlnet", POSE_MODEL)["purpose"] = "Bild-MCP: Posenvorlage fuer Kuss/Umarmung zu zweit (Illustrious)"

    recipes = []
    for r in sorted(load_recipes().values(), key=lambda x: (x.get("area", ""), x["name"])):
        if r.get("status") == "planned" and not r.get("_disabled"):
            continue
        raw = _load_json(os.path.join(r["_folder"], "recipe.json"), {}) or {}
        wfs = [r.get("workflow", "workflow.json")] + [w for w in (r.get("workflow_when") or {}).values() if not w.startswith("!")]
        needed, sampler, missing_nodes = [], [], []
        for w in dict.fromkeys(wfs):
            try:
                wf = _load_json(os.path.join(r["_folder"], w))
            except RuntimeError:
                continue
            if not isinstance(wf, dict):
                continue
            for fname, folder, dirs in required_files(wf):
                rel = fname.replace("\\", "/")
                dir_found = next((d for d in dirs if os.path.isfile(os.path.join(models, d, rel.replace("/", os.sep)))), dirs[0])
                e = entry(dir_found, rel)
                if r["name"] not in e["recipes"]:
                    e["recipes"].append(r["name"])
                k = dir_found + "/" + rel
                if k not in needed:
                    needed.append(k)
            for ct, folder in CUSTOM_NODES.items():
                if any(n.get("class_type") == ct for n in wf.values()) and not os.path.isdir(os.path.join(COMFY_DIR, "custom_nodes", folder)):
                    missing_nodes.append(folder)
            for kid, n in sorted(wf.items(), key=lambda x: str(x[0])):
                inp = n.get("inputs", {}) if isinstance(n, dict) else {}
                values = {k: inp[k] for k in SAMPLER_FIELDS
                          if k in inp and isinstance(inp[k], (int, float, str)) and not (isinstance(inp[k], str) and inp[k].startswith("%"))}
                if values:
                    title = (n.get("_meta") or {}).get("title") or n.get("class_type")
                    sampler.append({"workflow": w, "id": str(kid), "type": n.get("class_type"), "title": title, "values": values,
                                    "local": ((local.get(r["name"]) or {}).get("nodes") or {}).get(w, {}).get(str(kid), {})})
        # Dateien fuer Schalter des Rezepts (z. B. Animation: Interpolation, Anime-LoRA) - der Manager laedt sie mit
        for fname in r.get("optional_files") or []:
            folder = (sources.get(fname) or {}).get("folder")
            if not folder:
                continue
            e = entry(folder, fname)
            if r["name"] not in e["recipes"]:
                e["recipes"].append(r["name"])
            if folder + "/" + fname not in needed:
                needed.append(folder + "/" + fname)
        recipes.append({
            "name": r["name"], "folder": r["_folder"], "area": r.get("area"), "title": r.get("title", ""),
            "usage": r.get("usage", ""), "prompt_hint": r.get("prompt_hint", ""),
            "title_en": r.get("title_en", ""), "usage_en": r.get("usage_en", ""),   # Anzeige im Manager (englische Oberflaeche)
            "prompt_hint_recipe": raw.get("prompt_hint", ""), "model": r.get("model"),
            "family": family(r), "tier": r.get("tier"), "status": raw.get("status", ""), "nsfw": bool(r.get("nsfw")),
            "default_recipe": bool(raw.get("default")), "default": bool(r.get("default")), "disabled": bool(r.get("_disabled")),
            "input_image": bool(r.get("input_image")), "styles": sorted((r.get("styles") or {}).keys()),
            "own_styles": r.get("_own_styles") or [], "default_style": r.get("default_style") or "",
            "default_style_recipe": raw.get("default_style") or "",
            "own": bool(raw.get("_own")),
            "files": needed, "missing_nodes": sorted(set(missing_nodes)), "sampler": sampler})

    characters = []
    for f in sorted(load_characters().values(), key=lambda x: x["name"]):
        loras = {}
        for fam, l in (f.get("loras") or {}).items():
            if not isinstance(l, dict) or not l.get("file"):
                continue
            e = entry("loras", l["file"])
            if f["name"] not in e["characters"]:
                e["characters"].append(f["name"])
            loras[fam] = dict(l, exists=e["exists"], key="loras/" + e["file"])
            if l.get("_source") and not e.get("page"):
                e["page"] = l["_source"]
        ref = next((os.path.join(f["_folder"], n) for n in ("reference.png", "reference.jpg", "reference.webp")
                    if os.path.isfile(os.path.join(f["_folder"], n))), None)
        characters.append({"name": f["name"], "folder": f["_folder"], "display_name": f.get("display_name", f["name"]),
                           "loras": loras, "reference": ref})

    extras = []
    for x in sorted(load_extras().values(), key=lambda x: x["name"]):
        loras = {}
        for fam, l in (x.get("loras") or {}).items():
            if not isinstance(l, dict) or not l.get("file"):
                continue
            e = entry("loras", l["file"])
            if x["name"] not in e["extras"]:
                e["extras"].append(x["name"])
            if l.get("_source") and not e.get("page"):
                e["page"] = l["_source"]
            loras[fam] = dict(l, exists=e["exists"], key="loras/" + e["file"])
        extras.append({"name": x["name"], "folder": x["_folder"], "display_name": x.get("display_name", x["name"]),
                       "kind": x.get("kind", "other"), "loras": loras})

    areas = {k: (v.get("description") or "") for k, v in load_areas().items()}
    return {"models_folder": models, "comfy_present": os.path.isdir(models), "areas": areas,
            "recipes": recipes, "files": files, "characters": characters, "extras": extras,
            "extra_kinds": EXTRA_KINDS}


# ---------------------------------------------------------------- Erzeugen

def _chat_image(data, max_side=1200):
    """Grosse Bilder fuer den Chat verkleinern; das Original bleibt auf der Platte."""
    if len(data) < 1_500_000:
        return data
    try:
        from io import BytesIO
        from PIL import Image
        im = Image.open(BytesIO(data))
        meta = _png_text(im)   # Erzeugungsdaten behalten: der Chat gibt sie der KI mit, wenn das Bild angehaengt wird
        im.thumbnail((max_side, max_side), Image.LANCZOS)
        buf = BytesIO()
        im.save(buf, "PNG", pnginfo=meta)
        return buf.getvalue()
    except Exception:
        return data


def _styles(r, style_text):
    """Stil-Tabelle anwenden. Gibt (tags, negativ, loras, namen) zurueck."""
    if not style_text:
        return "", "", [], []
    table = r.get("styles") or {}
    forbidden = {s.lower() for s in r.get("forbidden_styles", [])}
    tags, neg, loras, names = [], [], [], []
    for s in [x.strip().lower() for x in re.split(r"[+,/]", str(style_text)) if x.strip()]:
        if s in forbidden:
            raise RuntimeError(f"Stil '{s}' ist in Rezept {r['name']} nicht erlaubt.")
        e = table.get(s)
        if e is None:
            raise RuntimeError(f"Stil '{s}' gibt es in {r['name']} nicht. Moeglich: {', '.join(table) or 'keine'}")
        names.append(s)
        if e.get("tags"):
            tags.append(e["tags"])
        if e.get("negative"):
            neg.append(e["negative"])
        if e.get("lora"):
            loras.append(e["lora"])
        if e.get("extra"):   # Stil aus einer Extra-LoRA (Datei passend zur Familie des Rezepts)
            x = find_extra(e["extra"])
            lo = (x.get("loras") or {}).get(family(r))
            if not (lo and lora_exists(lo["file"])):
                raise RuntimeError(f"Stil '{s}' braucht die LoRA {x['name']} fuer die Familie {family(r)} - Datei fehlt.")
            loras.append({"file": lo["file"], "strength": e.get("strength", lo.get("strength", 0.8))})
            if lo.get("trigger"):
                tags.append(lo["trigger"])
    return ", ".join(tags), ", ".join(neg), loras, names


NSFW_BLOCK = re.compile(
    r"\b(child|children|kid|kids|"
    r"toddler|baby|infant|preteen|"
    r"loli|lolis|lolicon|shota|shotas|shotacon|"
    r"teen|teens|teenage|teenager|underage|aged\s*down|"
    r"young\s*boy|young\s*girl|little\s*girl|little\s*boy|elementary\s*school|kindergarten|kinder|"
    r"minderjaehrig|minderjährig)\b",
    re.I)


def nsfw_guard(text):
    """NSFW nur mit erwachsenen Figuren: Begriffe, die auf Minderjaehrige hindeuten, werden abgelehnt."""
    m = NSFW_BLOCK.search(text or "")
    if m:
        raise RuntimeError(f"NSFW-Anfrage abgelehnt: '{m.group(0)}' deutet auf eine minderjaehrige Person hin. "
                           "NSFW-Rezepte zeigen nur Erwachsene.")


def _hue(rgb):
    """Farbton in Grad (0-360) fuer ein Feld aus RGB-Werten (letzte Achse = Kanal)."""
    import numpy as np
    r, g, b = rgb[..., 0], rgb[..., 1], rgb[..., 2]
    mx, mn = rgb.max(-1), rgb.min(-1)
    d = np.maximum(mx - mn, 1e-6)
    h = np.where(mx == r, ((g - b) / d) % 6, np.where(mx == g, (b - r) / d + 2, (r - g) / d + 4))
    return h * 60.0


def _chroma_cutout(im, strands=False):
    """Hintergrund (vom Rezept als kraeftiges Gruen/Blau angefordert) restlos entfernen - auch zwischen
    Haarstraehnen und dort, wo die Hintergrund-KI ihn stehen laesst. Die Farbe wird gemessen: Malt das Modell
    statt Gruen ein Grau-Oliv, wird nur entfernt, was zusammenhaengend an den Hintergrund grenzt
    (sonst wuerden graue Linien und Schatten der Figur mit verschwinden)."""
    import numpy as np
    from PIL import Image, ImageFilter
    a = np.asarray(im.convert("RGBA")).astype(np.float32)
    rgb, alpha = a[..., :3], a[..., 3]
    outside = alpha < 25
    sample = rgb[outside] if outside.sum() > 500 else np.concatenate([rgb[0], rgb[-1], rgb[:, 0], rgb[:, -1]])
    bg = np.median(sample, axis=0)
    dist = np.sqrt(((rgb - bg) ** 2).sum(-1))
    spread = float(np.percentile(np.sqrt(((sample - bg) ** 2).sum(-1)), 95))   # Verlauf/Rauschen im Hintergrund
    # Farbe des Hintergrunds als Richtung im Farbraum (Abweichung vom Grau gleicher Helligkeit) - so ist egal, ob das
    # Modell Gruen, Mint, Tuerkis oder Blau malt
    chroma = rgb - rgb.mean(-1, keepdims=True)
    bg_chroma = bg - bg.mean()
    bg_strength = float(np.sqrt((bg_chroma ** 2).sum()))
    if bg_strength > 25:
        # farbiger Hintergrund. Die Farbe kommt in der Figur nicht vor (Gruen nur ohne "green" im Prompt). Entscheidend
        # sind Farbton und Farbanteil im Verhaeltnis zur Helligkeit, nicht die Helligkeit: so verschwinden auch
        # abgedunkelte Reste zwischen Haarstraehnen. Der Winkel zur Hintergrundfarbe schuetzt aehnliche Farben der
        # Figur (z. B. Lila bei Blau).
        u = bg_chroma / bg_strength
        proj = (chroma * u).sum(-1)                                   # Anteil der Hintergrundfarbe
        perp = np.sqrt(np.maximum((chroma ** 2).sum(-1) - proj ** 2, 0))
        angle = np.degrees(np.arctan2(perp, proj))                    # 0 = genau der Farbton des Hintergrunds
        # Toleranz im Farbton: normalerweise 35 Grad. Hat die Figur selbst aehnliche Farben (Gelb bei gelblichem Gruen -
        # sonst wuerden Augen und Kleidung grau), wird sie so eng, dass diese Farben erhalten bleiben.
        figure = (alpha > 250) & (np.sqrt((chroma ** 2).sum(-1)) > 60)
        # Gezaehlt wird nur das Innere der Figur: Der Rand (bei Animationen die um 2 px erweiterte ToonOut-Maske) ist
        # noch Hintergrund und wuerde die Toleranz sonst faelschlich verengen - dann bleiben gruene Raender stehen
        try:
            from scipy import ndimage
            core = ndimage.distance_transform_edt(alpha > 250) > 4
        except ImportError:
            core = np.asarray(Image.fromarray(((alpha > 250) * 255).astype(np.uint8)).filter(ImageFilter.MinFilter(9))) > 0
        similar = angle[figure & core & (angle > 7) & (angle < 35)]
        limit = 35.0
        if similar.size > 0.01 * max(int((alpha > 250).sum()), 1):
            limit = float(np.clip(np.percentile(similar, 2) - 1, 8, 35))
        near_hue = np.clip((limit - angle) / (limit * 3 / 7), 0, 1)
        # Kleine Flaechen solcher Farben (Augen, Schmuck, Saeume) zaehlen fuer die Regel oben zu wenig. Geschuetzt wird
        # jede zusammenhaengende Flaeche, die ein Stueck weit innerhalb der Figur liegt (Hintergrundreste und
        # Mischfarben sitzen am Rand); dort zaehlt nur der genaue Farbton des Hintergrunds.
        protect = np.zeros(alpha.shape, bool)
        try:
            from scipy import ndimage
            sim = figure & (angle > 7) & (angle < 35)
            if sim.any():
                inner = ndimage.distance_transform_edt(alpha > 250) > max(8, max(alpha.shape) // 80)
                parts, count = ndimage.label(sim)
                seeds = np.bincount(parts[sim & inner], minlength=count + 1)
                # Taschen aus Hintergrund, die die Freistell-KI zur Figur zaehlt, liegen fast im Farbton des
                # Hintergrunds; echte Figurfarben weichen im Mittel deutlich ab
                hue = ndimage.median(angle, parts, np.arange(1, count + 1))
                # Eine solche Tasche grenzt an Pixel in reiner Hintergrundfarbe (genauer Farbton, volle Saettigung),
                # ein echtes Detail der Figur nicht - auch wenn die Mischpixel am Rand der Tasche den Mittelwert heben
                rel0 = proj / np.maximum(rgb.max(-1), 1.0) / (bg_strength / max(float(bg.max()), 1.0))
                pure = ndimage.binary_dilation((alpha > 250) & (angle < 7) & (rel0 > 0.8), iterations=2)
                size = np.bincount(parts[sim], minlength=count + 1)
                touch = np.bincount(parts[sim & pure], minlength=count + 1)
                keep = np.nonzero((seeds[1:] >= 12) & (np.asarray(hue) >= 15) & (touch[1:] < 0.25 * size[1:]))[0] + 1
                if keep.size:
                    protect = ndimage.binary_dilation(np.isin(parts, keep), iterations=2) & (alpha > 250)
                    near_hue = np.where(protect, np.clip((7.0 - angle) / 3.0, 0, 1), near_hue)
        except ImportError:
            pass
        rel = proj / np.maximum(rgb.max(-1), 1.0)
        rel_bg = bg_strength / max(float(bg.max()), 1.0)
        key = np.clip((rel / rel_bg - 0.55) / 0.35, 0, 1) * near_hue
        key = np.where(proj > 8, key, 0)
        new = np.minimum(alpha, (1 - key) * 255)
        # Farbstich weg: den Anteil der Hintergrundfarbe abziehen (der Pixel wird dabei neutral, nicht oliv) - bei
        # Pixeln im Farbton des Hintergrunds ueberall, in einem Streifen am Rand abgestuft nach dem Winkel
        try:
            from scipy import ndimage
            band = ndimage.distance_transform_edt(new >= 250) <= max(8, max(new.shape) // 80)
        except ImportError:
            band = np.asarray(Image.fromarray(((new < 250) * 255).astype(np.uint8)).filter(ImageFilter.MaxFilter(9))) > 0
        edge = np.clip((70.0 - angle) / 30.0, 0, 1) if limit >= 35 else near_hue
        edge = np.where(protect, near_hue, edge)
        weight = np.maximum(near_hue, np.where(band, edge, 0))
        amount = np.maximum(proj, 0) * weight
        rgb = rgb - amount[..., None] * u
        # Randpixel tragen die Mischfarbe aus Figur und Hintergrund. Halbtransparente und stark verfaerbte Pixel am
        # Rand bekommen den Farbton des naechsten sauberen Pixels der Figur, behalten aber ihre Helligkeit (so bleibt
        # z. B. die dunkle Konturlinie dunkel); die Deckkraft bleibt.
        try:
            from scipy import ndimage
            # Nur bei Animationen (strands=True): Duenne Straehnen, die das Videomodell ueber den Hintergrund malt, sind
            # deckend, aber eine Mischfarbe (Braun + Gruen = Oliv). Im Randstreifen zaehlt daher als verfaerbt, was
            # deutlich mehr Hintergrundfarbe
            # traegt als die Figur im Inneren gleich daneben - so bleiben z. B. blonde Haare blond. Nicht in
            # geschuetzten Flaechen und nicht, wenn die Figur selbst aehnliche Farben hat (enge Toleranz).
            tinted = np.zeros(new.shape, bool)
            inside = (new >= 250) & ~band
            if strands and limit >= 35 and inside.any():
                ry, rx = ndimage.distance_transform_edt(~inside, return_distances=False, return_indices=True)
                tinted = band & (new > 0) & (proj - proj[ry, rx] > 15) & (proj > 0) & ~protect
            clean = (new >= 250) & (amount <= 6) & ~tinted
            if clean.any():
                fix = (new < 250) | (band & (amount > 6)) | tinted
                iy, ix = ndimage.distance_transform_edt(~clean, return_distances=False, return_indices=True)
                src = rgb[iy[fix], ix[fix]]
                light = rgb[fix].mean(-1, keepdims=True)
                rgb[fix] = np.clip(src - src.mean(-1, keepdims=True) + light, 0, 255)
        except ImportError:
            pass
    else:
        # gedeckte Farbe: nur zusammenhaengende Flaechen nahe der Hintergrundfarbe, die an "aussen" grenzen
        new = alpha.copy()
        try:
            from scipy import ndimage
            near = dist < float(np.clip(spread + 10, 18, 40))
            near = ndimage.binary_opening(near, iterations=2)            # duenne Linien/Kanten der Figur bleiben
            parts, n = ndimage.label(near | outside)
            size = np.bincount(parts.ravel())
            # weg: alles, was mit "aussen" zusammenhaengt, und eingeschlossene Hintergrund-Inseln (z. B. zwischen
            # Haarstraehnen), sofern sie gross genug sind, um kein Detail der Figur zu sein
            keep = np.unique(parts[outside])
            islands = np.nonzero(size >= max(300, parts.size // 4000))[0]
            drop = np.isin(parts, np.union1d(keep, islands)) & (parts > 0)
            soft = np.asarray(Image.fromarray((~drop * 255).astype(np.uint8)).filter(ImageFilter.GaussianBlur(0.8)),
                               dtype=np.float32)
            new = np.minimum(alpha, np.where(drop, 0, soft))
        except ImportError:
            pass
    return Image.fromarray(np.dstack([rgb, new]).clip(0, 255).astype(np.uint8), "RGBA")


BORDER_ALIAS = {"none": "none", "kein": "none", "keiner": "none", "ohne": "none", "white": "white", "weiss": "white",
                "weiß": "white", "black": "black", "schwarz": "black"}
BORDER_COLORS = {"white": (255, 255, 255), "black": (0, 0, 0)}


def _png_text(im):
    """Text-Bloecke eines PNG (ComfyUI: prompt/workflow, Bild-MCP: lokalki) zum Weiterschreiben beim Speichern."""
    from PIL import PngImagePlugin
    info = PngImagePlugin.PngInfo()
    for k, v in (getattr(im, "text", None) or {}).items():
        info.add_text(k, v)
    return info


def _add_parameters(paths):
    """Text-Eintrag "parameters" (A1111-Format: Prompt, Modell, Seed ...) in fertige PNGs, damit auch andere Programme
    sehen, wie das Bild erzeugt wurde. Fehler hier halten das Bild nicht auf."""
    if HERE not in sys.path:   # Python laeuft mit -I, daher Pfad selbst eintragen
        sys.path.insert(0, HERE)
    import png_parameters
    for p in paths:
        try:
            if os.path.isfile(p):
                png_parameters.add_parameters(p)
        except Exception as e:
            warn("parameters nicht geschrieben:", os.path.basename(p), e)


def _sticker_border(im, color):
    """Gleichmaessig breite Kontur hinter der freigestellten Figur (2,5 % der laengeren Figurseite, Kante geglaettet).
    Das Bild waechst dafuer um die Randbreite."""
    import numpy as np
    from PIL import Image
    from scipy import ndimage
    bbox = im.getchannel("A").getbbox()
    if not bbox:
        return im
    width = max(4, round(0.025 * max(bbox[2] - bbox[0], bbox[3] - bbox[1])))
    pad = width + 2
    alpha = np.pad(np.asarray(im.getchannel("A")), pad)
    dist = ndimage.distance_transform_edt(alpha < 128)
    ring = np.clip(width + 0.5 - dist, 0, 1)
    layer = np.zeros(alpha.shape + (4,), np.uint8)
    layer[..., :3] = color
    layer[..., 3] = (ring * 255).astype(np.uint8)
    out = Image.fromarray(layer, "RGBA")
    figure = Image.new("RGBA", out.size, (0, 0, 0, 0))
    figure.paste(im, (pad, pad))
    out.alpha_composite(figure)
    return out


STICKER_FORMATS = ("png", "webp", "emoji")       # erstes = Standard
ANIMATION_FORMATS = ("webp", "webm", "gif")
META_PREFIX = "lokalki:"


def _one_format(value, allowed):
    """Genau ein Ausgabeformat; bei mehreren Angaben zaehlt die erste gueltige."""
    for x in str(value or "").lower().split(","):
        if x.strip() in allowed:
            return x.strip()
    return allowed[0]


def _meta_tag(im):
    """Angaben "lokalki" eines PNG als Textmarke fuer Formate ohne PNG-Textbloecke."""
    text = (getattr(im, "text", None) or {}).get("lokalki")
    return META_PREFIX + base64.b64encode(text.encode("utf-8")).decode("ascii") + "!" if text else None


def _meta_exif(tag):
    from PIL import Image
    exif = Image.Exif()
    exif[0x010E] = tag   # ImageDescription
    return exif.tobytes()


def _read_meta_tag(path):
    """Textmarke aus WebP (EXIF), WEBM (Kommentar) oder GIF (Kommentar) lesen; None wenn keine da ist."""
    from PIL import Image
    if path.lower().endswith(".gif"):
        with Image.open(path) as im:
            data = im.info.get("comment") or b""
    else:
        with open(path, "rb") as f:
            data = f.read()
    m = re.search(META_PREFIX.encode() + rb"([A-Za-z0-9+/=]+)!", data)   # "!" = Ende (WEBM haengt direkt Daten an)
    try:
        return json.loads(base64.b64decode(m.group(1)).decode("utf-8")) if m else None
    except ValueError:
        return None


def post_process(r, args, pngs):
    """Sticker: genau eine Ausgabedatei (output = png, webp oder emoji). Icons: zusaetzliche Formate (z. B. 'png,ico')."""
    kind = r.get("post_processing")
    if not kind or not pngs:
        return []
    if kind == "animation":
        return finish_animation(r, args, pngs)
    from PIL import Image
    wanted = [x.strip().lower() for x in str(args.get("output") or r.get("default_output", "png,webp")).split(",")]
    if kind == "sticker":
        wanted = [_one_format(args.get("output"), STICKER_FORMATS)]
    new = []
    border = BORDER_ALIAS.get(str(args.get("border") or "none").strip().lower(), "none") if kind == "sticker" else "none"
    for p in pngs:
        src = Image.open(p)
        meta = _png_text(src)   # Prompt/Seed (lokalki) und Workflow von ComfyUI bleiben im PNG
        im = src.convert("RGBA")
        if r.get("cutout") == "chroma":
            im = _chroma_cutout(im)
        if border != "none":
            im = _sticker_border(im, BORDER_COLORS[border])
        bbox = im.getchannel("A").getbbox()
        if r.get("cutout") == "chroma" or border != "none":
            (im.crop(bbox) if bbox else im).save(p, pnginfo=meta)   # auch das PNG ohne Hintergrundreste
        if bbox:
            im = im.crop(bbox)
        base = os.path.splitext(p)[0]
        extra = {}
        if kind == "sticker":   # Prompt/Seed auch in WebP mitschreiben ("Prompt anzeigen")
            tag = _meta_tag(src)
            if tag:
                extra["exif"] = _meta_exif(tag)
            if wanted != ["png"]:
                args.setdefault("_drop_png", []).append(p)   # erst nach der Chat-Vorschau loeschen
        if "webp" in wanted:
            w = im.copy()
            if kind == "sticker" and r.get("tier") != "high":
                w.thumbnail((512, 512), Image.LANCZOS)   # Messenger: eine Seite 512 px
                if max(w.size) < 512:
                    f = 512 / max(w.size)
                    w = w.resize((round(w.width * f), round(w.height * f)), Image.LANCZOS)
            w.save(base + ".webp", "WEBP", quality=90, method=4, **extra)
            new.append(base + ".webp")
        if "emoji" in wanted:   # Telegram-Emoji: 100 x 100 px, transparent
            q = Image.new("RGBA", (100, 100), (0, 0, 0, 0))
            e = im.copy()
            e.thumbnail((100, 100), Image.LANCZOS)
            q.alpha_composite(e, ((100 - e.width) // 2, (100 - e.height) // 2))
            q.save(base + "_emoji.webp", "WEBP", lossless=True, **extra)
            new.append(base + "_emoji.webp")
        if "ico" in wanted:
            q = Image.new("RGBA", (max(im.size),) * 2, (0, 0, 0, 0))
            q.alpha_composite(im, ((q.width - im.width) // 2, (q.height - im.height) // 2))
            q.resize((256, 256), Image.LANCZOS).save(base + ".ico", sizes=[(16, 16), (24, 24), (32, 32), (48, 48),
                                                                         (64, 64), (128, 128), (256, 256)])
            new.append(base + ".ico")
    return new


def _run_variants(area, r, args):
    """Sticker-Set: dasselbe Rezept je Variante (Gefuehl/Pose) einmal ausfuehren."""
    entries = args["variants"]
    if isinstance(entries, str):
        entries = [v.strip() for v in re.split(r"[,;\n]", entries) if v.strip()]
    if not entries:
        raise RuntimeError("variants ist leer.")
    if len(entries) > 16:
        raise RuntimeError("Hoechstens 16 Varianten pro Aufruf.")
    texts, images, errors = [], [], []
    before, per = job_used(), 0
    for i, v in enumerate(entries):
        # Fortschritt: nach der ersten Variante ist bekannt, wie viele Teile eine Variante hat - die uebrigen vormerken
        if i == 1:
            per = job_used() - before
            job_reserve(per * (len(entries) - 1))
        if i >= 1:
            job_release(per)
        a = dict(args, recipe=r["name"], variants=None,
                 prompt=f"Expression/pose: {v}. " + (args.get("prompt") or "").strip())
        try:
            res = run_recipe(area, a)
            texts.append(f"== {v} ==\n" + res[0]["text"])
            images += res[1:2]
        except RuntimeError as e:
            errors.append(f"{v}: {e}")
    header = f"Sticker-Set: {len(entries) - len(errors)} von {len(entries)} fertig."
    if errors:
        header += "\nFehler: " + " | ".join(errors)
    return [{"type": "text", "text": header + "\n\n" + "\n\n".join(texts)}] + images[:6]


# Eingaben, die im PNG (Text-Block "lokalki") landen - zum Nachlesen und Uebernehmen im Chat
META_KEYS = ("prompt", "negative", "style", "format", "width", "height", "target_size", "cm", "crop", "border",
             "strength", "character", "outfit", "character_details", "extras", "output", "variants",
             "motion", "image_recipe", "duration", "smooth", "anime_style", "mouth_closed", "face_fix")

# Bildausschnitt-Tags im Prompt -> Parameter crop (Sticker-Rezepte setzen den Ausschnitt selbst)
FRAMING_TAGS = {"full body": "full_body", "upper body": "upper_body", "cowboy shot": "upper_body",
                "portrait": "shoulders", "head and shoulders": "shoulders", "close-up": "head", "face focus": "head"}
# Ausschnitt-Tags ohne passenden crop: bleiben im Prompt, dann setzt das Rezept keinen Standard-Ausschnitt dazu
FRAMING_OTHER = {"lower body", "feet out of frame", "head out of frame"}


def _bare_tag(t):
    """Tag ohne Gewichtung: '(portrait:1.2)' -> 'portrait'."""
    return re.sub(r"^\(+|(:[0-9.]+)?\)+$", "", t.strip()).strip().lower()


def _sticker_prompt(r, prompt, args):
    """Sticker/Icons: Hintergrund und Ausschnitt bestimmt das Rezept. Widersprechende Tags im Prompt (z. B. aus den
    Prompt-Karten 'transparent background', 'portrait') wuerden die Freistellung bzw. den Ausschnitt stoeren:
    Hintergrund-Tags fallen weg, ein Ausschnitt-Tag wird zum Parameter crop (sofern crop nicht gesetzt ist)."""
    cutout = r.get("cutout") or r.get("post_processing") in ("sticker", "icon")
    if not prompt or not (cutout or r.get("crop")) or r.get("prompt_type") == "text":
        return prompt
    parts, dropped, framing = [], [], None
    for p in [x.strip() for x in prompt.split(",")]:
        bare = _bare_tag(p)   # Gewichtung (tag:1.2) ignorieren
        if cutout and "background" in bare and len(bare.split()) <= 4:
            dropped.append(bare)
            continue
        if r.get("crop") and bare in FRAMING_TAGS:
            framing = framing or FRAMING_TAGS[bare]
            dropped.append(bare)
            continue
        if r.get("crop") and bare in FRAMING_OTHER:
            args["_framing_in_prompt"] = bare
        if p:
            parts.append(p)
    if framing and not args.get("crop"):
        args["crop"] = framing
    if dropped:
        args["_hints"] = args.get("_hints", []) + [
            "aus dem Prompt genommen (Hintergrund/Ausschnitt bestimmt das Sticker-Rezept): " + ", ".join(dropped)
            + (f"; Ausschnitt = {args['crop']}" if framing and args.get("crop") == framing else "")]
    return ", ".join(parts)


def run_recipe(area, args):
    recipes = load_recipes()
    hint = {}
    r = resolve(recipes, area, args.get("recipe"), hint)
    if recipe_hook(r, "run"):   # eigenstaendiges Rezept mit eigenem Ablauf
        return recipe_hook(r, "run")(recipe_api, r, args)
    if r.get("variants") and args.get("variants"):
        return _run_variants(area, r, args)
    if r.get("post_processing") == "animation":
        raise RuntimeError(f"Rezept {r['name']} gehoert zum Werkzeug animation_sticker.")
    if hint.get("target_size") and not args.get("target_size"):
        args["target_size"] = hint["target_size"]
    if r.get("nsfw") and (args.get("image") or args.get("image2")):
        raise RuntimeError("NSFW-Rezepte nehmen kein Eingabebild an.")
    prompt = (args.get("prompt") or "").strip()
    if r.get("nsfw"):
        nsfw_guard(prompt + " " + str(args.get("style") or "") + " " + str(args.get("character_details") or ""))
    if args.get("cm") and not args.get("target_size"):  # Druckgroesse in cm bei 300 dpi
        args["target_size"] = int(round(float(args["cm"]) / 2.54 * 300))
    if r.get("input_image") and not args.get("image") and args.get("character"):
        f0 = find_character(character_names(args["character"])[0])  # Referenzbild der (ersten) Figur
        ref = f0.get("reference_image")
        ref = ref and os.path.join(f0["_folder"], ref)
        if ref and os.path.isfile(ref):
            args["image"] = ref
    required = r.get("prompt_required", True)
    if required and not prompt:
        raise RuntimeError(f"Rezept {r['name']} braucht einen Prompt.")
    if r.get("input_image") and not args.get("image"):
        raise RuntimeError(f"Rezept {r['name']} braucht ein Eingabebild (Parameter image = Pfad oder upload:<name>).")

    prompt = _sticker_prompt(r, prompt, args)
    fname = _wf_file(r, args)
    wf = load_wf(r, fname)
    crop = None
    if r.get("crop"):
        a = str(args.get("crop") or r.get("default_crop") or "full_body").strip().lower()
        crop = CROP_ALIAS.get(a, a)
        if crop not in CROPS:
            raise RuntimeError(f"Ausschnitt '{a}' unbekannt. Moeglich: {', '.join(CROPS)}")
        if not args.get("crop"):
            # Standard-Ausschnitt nur, wenn nichts dagegen spricht: ein anderer Ausschnitt-Tag im Prompt oder der Tag
            # des Standards im Negativ-Prompt (z. B. 'full body' ausgeschlossen) - sonst widerspraechen sich die Texte
            negs = {_bare_tag(t) for t in str(args.get("negative") or "").split(",")}
            excluded = negs & {_bare_tag(t) for t in CROPS[crop][0].split(",")}
            reason = args.get("_framing_in_prompt") or (f"'{', '.join(sorted(excluded))}' im Negativ-Prompt" if excluded else None)
            if reason:
                args["_hints"] = args.get("_hints", []) + [f"kein Standard-Ausschnitt ({crop}) gesetzt: {reason}"]
                crop = None
        if crop:
            args["_crop"] = crop
            args["_crop_value"] = CROPS[crop][1 if r.get("prompt_type") == "text" else 0]
    tags, sneg, loras, style_names = _styles(r, args.get("style") or r.get("default_style"))
    char_info, ftags, regions = "", "", None
    if args.get("character"):
        ftags, char_info, regions = apply_character(wf, r, args, split=can_split_characters(r, wf))
    for lo in loras:
        inject_lora(wf, lo["file"], lo.get("strength", 0.8), lo.get("target"))
    for lo in (args.get("loras") or []):  # spaeter: Charakter-LoRAs
        inject_lora(wf, lo["file"], lo.get("strength", 0.8))
    if args.get("extras"):
        etags, enames = apply_extras(wf, r, args)
        tags = ", ".join(x for x in (tags, etags) if x)
        style_names = style_names + [f"extra {n}" for n in enames]
    missing = missing_files(wf)
    if missing:
        raise RuntimeError(f"Rezept {r['name']}: es fehlt noch: " + "; ".join(missing))

    fmt = str(args.get("format") or "").strip().lower()
    fmt = FORMAT_ALIAS.get(fmt, fmt)
    w, h = args.get("width"), args.get("height")
    if fmt and not (w and h):
        if fmt not in FORMATS:
            raise RuntimeError(f"Format '{args.get('format')}' unbekannt. Moeglich: {', '.join(FORMATS)}")
        w, h = FORMATS[fmt]
        if r.get("megapixel"):  # Modelle mit hoeherer Grundaufloesung (z. B. Krea 2: 2 MP)
            f = math.sqrt(float(r["megapixel"]) * 1_000_000 / (w * h))
            w, h = _r16(w * f), _r16(h * f)
    apply_size_args(wf, w, h)
    timeout = HIRES_TIMEOUT if "%TARGET_W%" in json.dumps(wf) else TIMEOUT_SEC
    vals, size_info = plan_sizes(wf, args, r.get("edit_megapixel"), int(r.get("target_min", 1024)),
                                 r.get("size_from", "image"))
    seed = int(args["seed"]) if args.get("seed") not in (None, "") else random.randint(0, 2**48)
    scene = ", ".join(x for x in (tags, prompt) if x)   # alles ausser den Figuren
    full_prompt = ", ".join(x for x in (ftags, scene) if x)
    negative = ", ".join(x for x in (args.get("negative") or "", sneg) if x)
    if crop and crop != "full_body" and r.get("prompt_type") != "text":
        negative = ", ".join(x for x in (negative, "full body, chibi inset, reference sheet") if x)
    full_prompt, negative, count_hint = _person_count(r, wf, full_prompt, negative, args)
    if count_hint:
        args["_hints"] = args.get("_hints", []) + ["Personenzahl – " + count_hint]
    region_texts, pair = [], None   # pair = (Posenvorlage oder None,) bei enger Szene zu zweit
    if regions:   # vor fill_workflow: die Prompts der Figuren nutzen die Vorlage des Rezepts (%PROMPT%, %CROP% …)
        # Publikum, das das Modell von sich aus malt, bekaeme die LoRAs der Bereiche ab (Test 09.12.2026)
        if not AUDIENCE_TAGS.search(full_prompt):
            negative = ", ".join(x for x in (negative, "crowd, audience") if x)        # danach: kleine Figuren einzeln nachmalen (refine_characters, nach dem Abholen des Bildes)
        # Layout-Durchgang: erst ohne Bereiche malen und die Personen erkennen, dann je Figur den erkannten Kasten als
        # Bereich statt fester Streifen (Test 09.12.2026: Streifen teilen das Bild in Haelften, Personen stehen aber
        # irgendwo - Merkmale der Figuren mischten sich, Haelften ohne Person bekamen LoRAs)
        layout, aspect, layout_note = None, None, ""
        if USE_LAYOUT_PASS and len(regions) >= LAYOUT_MIN_FIGURES and _exists(DETECT_MODEL, ("diffusion_models", "unet")):
            try:
                layout, seed, aspect, layout_note = layout_boxes(
                    wf, len(regions), full_prompt, negative, seed, args, vals, required,
                    1 if args.get("seed") not in (None, "") else LAYOUT_TRIES)
            except Exception as e:   # Entwurf oder Erkennung gescheitert: wie bisher mit Streifen weitermachen
                warn("Layout-Durchgang:", e)
                layout_note = "Layout-Durchgang gescheitert - feste Streifen"
        region_texts, close = apply_regions(wf, regions, scene, ftags, layout, aspect)
        if close and len(regions) == 2 and pair_available(r, wf):
            pose = pair_pose(scene + " " + " ".join(g["text"] for g in regions))
            if pose and not _exists(POSE_MODEL, ("controlnet",)) and os.path.isdir(os.path.join(COMFY_DIR, "models")):
                args["_hints"] = args.get("_hints", []) + [
                    f"ohne Posenvorlage: {POSE_MODEL} fehlt (models\\controlnet; laden: Local AI Manager)"]
                pose = None
            pair = (pose,)
        else:
            args["_hints"] = args.get("_hints", []) + [layout_note] * bool(layout_note) + [
                f"{len(regions)} Figuren getrennt, Bereiche "
                + ("nach den erkannten Personen" if layout else "von links nach rechts")
                + (" (Beruehrung in der Szene)" if close else "")
                + " - dauert laenger (je Figur mit LoRA ein eigener Rechengang)"]
            args["_refine"] = {"recipe": r, "fname": fname, "figures": [g["key"] for g in regions], "scene": scene,
                               "negative": negative, "seed": seed, "style_loras": loras, "close": close,
                               "layout": layout}
    # Gesichter/Haende nachmalen (fix_faces): Figuren mit ihren Merkmalen (Haarfarbe zum Zuordnen, Augenfarbe zum Pruefen)
    if r.get("post_processing") != "icon":
        fig_names = character_names(args["character"]) if args.get("character") else []
        figs = [{"key": g["key"], "text": g["text"]} for g in regions] if regions else \
            [{"key": find_character(fig_names[0])["name"], "text": ftags}] if len(fig_names) == 1 else []
        args["_faces"] = {"recipe": r, "fname": fname, "figures": figs, "scene": scene,
                          "negative": negative, "seed": seed, "style_loras": loras}
    if r.get("cutout") == "chroma":   # Hintergrundfarbe, die in der Figur nicht vorkommt
        color = "blue" if re.search(r"\bgreen\b|gruen|grün", full_prompt, re.I) else "green"
        args["_background_value"] = BACKGROUNDS[color][1 if r.get("prompt_type") == "text" else 0]
    fill_workflow(wf, full_prompt, negative, seed, args, vals, required)
    if pair:   # nach fill_workflow: die Posenvorlage braucht die Bildgroesse
        pose = apply_pair(wf, pair[0])
        args["_hints"] = args.get("_hints", []) + [
            "Enge Szene zu zweit: Attention Couple" + (f", Posenvorlage '{pose}'" if pose else " ohne Posenvorlage")
            + " (Figuren-LoRAs wirken auf das ganze Bild)"]
    # Eingaben fuers PNG (Text-Block "lokalki"): Rechtsklick "Prompt anzeigen" im Chat, auch fuer alte Bilder lesbar
    areas = load_areas()
    area = r.get("area") or area   # Werkzeug des Rezepts (der Aufruf kann aus einem anderen Bereich kommen)
    args["_meta"] = {"version": 1, "tool": (areas.get(area) or {}).get("tool", "image_" + str(area)), "recipe": r["name"],
                     "seed": seed, "full_prompt": full_prompt, "full_negative": negative,
                     **({"full_regions": region_texts} if region_texts else {}),
                     **{k: args[k] for k in META_KEYS if args.get(k) not in (None, "")}}

    models = sorted({n["inputs"].get(MODEL_DIRS[n["class_type"]][0]) for n in wf.values()
                     if n.get("class_type") in ("UNETLoader", "CheckpointLoaderSimple", "ControlNetLoader", "UpscaleModelLoader")})
    lora_list = [f"{n['inputs']['lora_name']} ({n['inputs'].get('strength_model')})" for n in wf.values()
                 if n.get("class_type") in ("LoraLoaderModelOnly", "LoraLoader")]
    lora_list += [f"{n['inputs']['lora_name']} ({n['inputs'].get('strength_model')}, nur Bereich der Figur)"
                  for n in wf.values() if n.get("class_type") == "CreateHookLoraModelOnly"]
    started = time.time()
    stat = {"recipe": r["name"], "area": r.get("area") or area, "variant": fname, "models": models,
            "loras": lora_list, "style": " + ".join(style_names) or "ohne", "character": char_info or "keine",
            "size": ", ".join(size_info), "seed": seed, "start": started}
    write_status(state="running", **stat)
    try:
        return _run_recipe_send(r, args, wf, fname, timeout, started, stat, models, lora_list, style_names,
                                  char_info, size_info, seed)
    except Exception as e:
        write_status(state="error", end=time.time(), error=str(e)[:300], **stat)
        raise


# ---------------------------------------------------------------- Rezepte als Workflows fuer die Oberflaeche von ComfyUI

WORKFLOW_DIR = os.path.join(COMFY_DIR, "user", "default", "workflows", "Local AI")
NODE_CACHE = os.path.join(HERE, "object_info.cache.json")   # Knoten-Beschreibungen (nicht im Repo)
_workflow_lock = threading.Lock()
_node_info_fresh = False


def _comfy_loaded():
    """Laeuft ComfyUI schon? Fragt llama-swap (/running) bzw. ComfyUI direkt - laedt ComfyUI dabei nie."""
    try:
        if ROUTE == "direct":
            http("GET", "/system_stats", timeout=3)
            return True
        req = urllib.request.Request(SWAP_URL + "/running", headers={"Authorization": "Bearer " + KEY} if KEY else {})
        with urllib.request.urlopen(req, timeout=3) as resp:
            running = json.loads(resp.read().decode("utf-8")).get("running") or []
        return any(str(m.get("model", "")).startswith("comfyui") and m.get("state") == "ready" for m in running)
    except Exception:
        return False


# ---------------------------------------------------------------- Platz im Grafikspeicher (Kapazitaets-Router)
# Der Local AI Manager laesst llama-swap mehrere Modelle zugleich im VRAM halten (Entscheidung des Nutzers 19.12.2026);
# ComfyUI bleibt dabei geladen. Vor einem Bildauftrag: reicht der Platz nicht, die Textmodelle auf der Grafikkarte
# (metadata gpu_mb) entladen - erst, wenn sie gerade keine Anfrage beantworten (llama-swap bricht sie sonst ab).

MODEL_EXT = (".safetensors", ".sft", ".ckpt", ".pt", ".pth", ".bin", ".gguf")
_model_sizes = {}


def _swap_get(path, timeout=5):
    req = urllib.request.Request(SWAP_URL + path, headers={"Authorization": "Bearer " + KEY} if KEY else {})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def _workflow_need_mb(wf):
    """Bedarf eines Workflows: Groesse aller Modelldateien darin plus 1,5 GB zum Rechnen; None = unbekannt."""
    names = {v for n in wf.values() if isinstance(n, dict) for v in (n.get("inputs") or {}).values()
             if isinstance(v, str) and v.lower().endswith(MODEL_EXT)}
    if not names:
        return 1500
    root = os.path.join(COMFY_DIR, "models")
    if not os.path.isdir(root):
        return None
    if any(os.path.basename(x.replace("\\", "/")) not in _model_sizes for x in names):
        for d, _, files in os.walk(root, followlinks=True):
            for f in files:
                try:
                    _model_sizes[f] = os.path.getsize(os.path.join(d, f))
                except OSError:
                    pass
    total = 0
    for x in names:
        size = _model_sizes.get(os.path.basename(x.replace("\\", "/")))
        if size is None:
            return None
        total += size
    return total // (1 << 20) + 1500


def _inflight(model_id):
    """Laufende Anfragen an ein Modell laut llama-swap (/api/events, erste Momentaufnahme "inflight")."""
    req = urllib.request.Request(SWAP_URL + "/api/events", headers={"Authorization": "Bearer " + KEY} if KEY else {})
    with urllib.request.urlopen(req, timeout=5) as resp:
        for _ in range(200):
            line = resp.readline().decode("utf-8", "replace")
            if not line:
                break
            if not line.startswith("data:"):
                continue
            ev = json.loads(line[5:])
            if ev.get("type") == "inflight":
                data = json.loads(ev.get("data") or "{}")
                return sum(1 for r in data.get("requests") or [] if r.get("model") == model_id)
    return 0


def _gpu_free_mb():
    """Freier VRAM der ganzen Karte plus das, was ComfyUI selbst reserviert hat (das steht seinem Auftrag zur Verfuegung).
    ComfyUIs "vram_free" taugt dafuer nicht: unter Windows sieht es die Textmodelle nicht."""
    dev = (http("GET", "/system_stats", timeout=60).get("devices") or [{}])[0]
    try:
        out = subprocess.run(["nvidia-smi", "--query-gpu=memory.free", "--format=csv,noheader,nounits"],
                             capture_output=True, text=True, timeout=10, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        return int(out.stdout.split()[0]) + (dev.get("torch_vram_total", 0) >> 20)
    except (OSError, ValueError, IndexError, subprocess.SubprocessError):
        return dev.get("vram_free", 0) >> 20


RAM_RESERVE_MB = 4096


def _ram_free_mb():
    """Freier Arbeitsspeicher in MB; 0 = unbekannt."""
    try:
        if os.name == "nt":
            import ctypes

            class Status(ctypes.Structure):
                _fields_ = [("length", ctypes.c_ulong), ("load", ctypes.c_ulong)] + [
                    (n, ctypes.c_ulonglong) for n in ("total", "avail", "page", "avail_page", "virt", "avail_virt", "ext")]

            s = Status()
            s.length = ctypes.sizeof(s)
            ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(s))
            return s.avail >> 20
        with open("/proc/meminfo", encoding="ascii") as f:
            return next(int(line.split()[1]) >> 10 for line in f if line.startswith("MemAvailable:"))
    except (OSError, ValueError, StopIteration):
        return 0


def _fits_beside(need):
    """Textmodell trotz vollem VRAM geladen lassen? Ja, wenn der freie RAM fuer die Modelldateien des Auftrags plus
    Reserve reicht: ComfyUI lagert dann in den RAM aus, das ist schneller als entladen und neu laden (Entscheidung des
    Nutzers 19.12.2026 nach Messung)."""
    return need is not None and _ram_free_mb() >= need - 1500 + RAM_RESERVE_MB


def _make_room(wf):
    if ROUTE == "direct":
        return
    try:
        listed = _swap_get("/v1/models").get("data") or []
        gpu = {}
        for m in listed:
            meta = m.get("meta") or {}
            mb = (meta.get("llamaswap") or meta).get("gpu_mb")
            if mb:
                gpu[m.get("id")] = int(mb)
        if not gpu:
            return   # Gruppen-Betrieb: llama-swap tauscht beim Laden von ComfyUI selbst
        running = [m.get("model") for m in _swap_get("/running").get("running") or []
                   if m.get("model") in gpu and m.get("state") in ("ready", "starting")]
        if not running:
            return
        need = _workflow_need_mb(wf)
        free = _gpu_free_mb()
        if need is not None and free < need and _fits_beside(need):
            log(f"Grafikspeicher: {', '.join(running)} bleibt geladen, ComfyUI lagert in den RAM aus (frei {_ram_free_mb()} MB)")
            return
        for mid in sorted(running, key=lambda i: -gpu[i]):
            if need is not None and free >= need:
                return
            waited = False
            while _inflight(mid):
                if not waited:
                    log(f"Grafikspeicher: warte, bis {mid} seine Antwort fertig hat")
                    waited = True
                time.sleep(2)
            log(f"Grafikspeicher: entlade {mid} ({gpu[mid]} MB) fuer den Bildauftrag (Bedarf {need or '?'} MB, frei {free} MB)")
            req = urllib.request.Request(SWAP_URL + "/api/models/unload/" + urllib.parse.quote(mid, safe=""), data=b"",
                                         method="POST", headers={"Authorization": "Bearer " + KEY} if KEY else {})
            urllib.request.urlopen(req, timeout=60).read()
            for _ in range(20):   # bis der Speicher wirklich frei ist
                time.sleep(0.5)
                now = _gpu_free_mb()
                if now >= free + gpu[mid] * 0.8:
                    break
            free = now
    except Exception as e:   # im Zweifel den Auftrag trotzdem senden (ComfyUI lagert notfalls selbst aus)
        warn("Platz im Grafikspeicher nicht geprueft:", e)


def export_workflows(refresh=False):
    """Rezepte als Workflows in die Workflow-Liste von ComfyUI (Ordner "Local AI", siehe comfy_workflows.py).
    Beim Start des Bild-MCP und einmal nach dem ersten Bild (dann laeuft ComfyUI und liefert aktuelle Knoten-Beschreibungen).
    Ohne gemerkte Beschreibungen und ohne laufendes ComfyUI: nichts tun (ComfyUI wird dafuer nicht geladen)."""
    global _node_info_fresh
    if not os.path.isdir(COMFY_DIR):   # z. B. Notebook ohne eigenes ComfyUI
        return
    with _workflow_lock:
        try:
            if HERE not in sys.path:   # Python laeuft mit -I, daher Pfad selbst eintragen
                sys.path.insert(0, HERE)
            import comfy_workflows as cw
            items = []
            for name, r in load_recipes().items():
                if r.get("_disabled"):
                    continue
                for fn in sorted(f for f in os.listdir(r["_folder"]) if f.startswith("workflow") and f.endswith(".json")):
                    items.append((name if fn == "workflow.json" else name + "-" + fn[len("workflow_"):-len(".json")], r, load_wf(r, fn)))
            classes = {n.get("class_type") for _, _, wf in items for n in wf.values()}
            info = _load_json(NODE_CACHE, {}) or {}
            if (refresh or not classes <= set(info)) and _comfy_loaded():
                info = cw.slim_info(http("GET", "/object_info", timeout=120), classes)
                with open(NODE_CACHE + ".tmp", "w", encoding="utf-8") as f:
                    json.dump(info, f, ensure_ascii=False)
                os.replace(NODE_CACHE + ".tmp", NODE_CACHE)
                _node_info_fresh = True
            if not info:
                return
            written, same, removed = cw.write_all(WORKFLOW_DIR, items, info)
            if written or removed:
                log(f"ComfyUI-Workflows ('Local AI'): {written} geschrieben, {same} unveraendert, {removed} entfernt")
        except Exception as e:   # die Workflows sind eine Zugabe: Fehler hier halten den Bild-MCP nicht auf
            warn("ComfyUI-Workflows nicht geschrieben:", e)


def _export_workflows_later(refresh=False):
    threading.Thread(target=export_workflows, args=(refresh,), daemon=True).start()


def _apply_detail_daemon(wf, amount):
    """Rezept-Feld "detail_daemon": jeden KSampler durch SamplerCustom + Detail Daemon ersetzen (mehr Details, gleiche Zeit).
    Erst kurz vor dem Senden: Seed, Prompt und Figuren-Bereiche sind dann schon gesetzt. Ohne die Node bleibt alles wie es ist."""
    try:
        if "DetailDaemonSamplerNode" not in http("GET", "/object_info/DetailDaemonSamplerNode", timeout=30):
            return
    except Exception:
        return
    for k in [k for k, v in wf.items() if v.get("class_type") == "KSampler"]:
        i = wf[k]["inputs"]
        wf[k + "dd1"] = {"class_type": "KSamplerSelect", "inputs": {"sampler_name": i["sampler_name"]}}
        wf[k + "dd2"] = {"class_type": "DetailDaemonSamplerNode", "inputs": {
            "sampler": [k + "dd1", 0], "detail_amount": amount, "start": 0.2, "end": 0.8, "bias": 0.5, "exponent": 1.0,
            "start_offset": 0.0, "end_offset": 0.0, "fade": 0.0, "smooth": True, "cfg_scale_override": 0}}
        wf[k + "dd3"] = {"class_type": "BasicScheduler", "inputs": {"model": i["model"], "scheduler": i["scheduler"],
                                                                    "steps": i["steps"], "denoise": i["denoise"]}}
        wf[k] = {"class_type": "SamplerCustom", "inputs": {
            "model": i["model"], "add_noise": True, "noise_seed": i["seed"], "cfg": i["cfg"], "positive": i["positive"],
            "negative": i["negative"], "sampler": [k + "dd2", 0], "sigmas": [k + "dd3", 0], "latent_image": i["latent_image"]}}


def _run_recipe_send(r, args, wf, fname, timeout, started, stat, models, lora_list, style_names,
                       char_info, size_info, seed):
    log(f"sende Auftrag (Rezept {r['name']}, {fname}) ... ComfyUI wird ggf. erst gestartet")
    if r.get("detail_daemon"):
        _apply_detail_daemon(wf, float(r["detail_daemon"]))
    anim = r.get("post_processing") == "animation"
    # Fortschritt: Teile dieses Workflows, dazu je Figur ein Nachmal-Teil (faellt weg, wenn die Figur gross genug ist)
    refine = len(args["_refine"]["figures"]) if args.get("_refine") and not anim \
        and _exists(DETECT_MODEL, ("diffusion_models", "unet")) else 0
    job_expect(len(_progress_parts(wf)) + refine)
    # ohne client_id: ComfyUI meldet den Fortschritt dann an alle (z. B. an das Tray-Programm)
    res = http("POST", "/prompt", {"prompt": wf, "extra_data": {"extra_pnginfo": {"lokalki": args.get("_meta") or {}}}},
               timeout=timeout)
    if res.get("node_errors"):
        raise RuntimeError("Workflow-Fehler: " + json.dumps(res["node_errors"])[:800])
    pid = res.get("prompt_id")
    if not pid:
        raise RuntimeError("ComfyUI hat keine prompt_id geliefert: " + json.dumps(res)[:500])
    job_prompt(pid, wf)

    entry = None
    while time.time() - started < timeout:
        time.sleep(2)
        hist = http("GET", "/history/" + urllib.parse.quote(pid), timeout=30)
        entry = hist.get(pid)
        if entry:
            status = entry.get("status", {})
            if status.get("status_str") == "error":
                msgs = [m for m in status.get("messages", []) if m and m[0] == "execution_error"]
                raise RuntimeError("ComfyUI-Fehler: " + json.dumps(msgs)[:800])
            if status.get("completed") or entry.get("outputs"):
                break
    else:
        raise RuntimeError(f"Zeitlimit {timeout}s erreicht, Bild nicht fertig.")

    # Animation: die Einzelbilder nur zwischenspeichern - in den Bilder-Ordner kommen die fertigen Sticker
    out_dir = tempfile.mkdtemp(prefix="lokalki_frames_") if anim else _save_dir(args)
    os.makedirs(out_dir, exist_ok=True)
    saved, images, infos = [], [], []
    for out in entry.get("outputs", {}).values():
        infos += [t for t in out.get("pbn_info", []) if isinstance(t, str)]
        files = out.get("pbn_files", []) + [i for i in out.get("images", []) if i.get("type") in (None, "output")]
        for f in files:
            q = urllib.parse.urlencode({"filename": f["filename"], "subfolder": f.get("subfolder", ""),
                                        "type": f.get("type", "output")})
            try:
                data = http("GET", "/view?" + q, timeout=120, raw=True)
            except RuntimeError as e:
                warn("Datei nicht geladen:", f["filename"], e)
                continue
            target = _free_target(out_dir, f["filename"])
            with open(target, "wb") as fh:
                fh.write(data)
            saved.append(target)
            if f in out.get("images", []):
                images.append(target)
    if not saved:
        raise RuntimeError("Fertig, aber ComfyUI hat kein Bild ausgegeben (fehlt ein SaveImage-Knoten?).")

    try:
        if args.get("_refine") and not anim:
            for p in [x for x in images if x.lower().endswith(".png")]:
                refine_characters(p, args)
        if args.get("_faces") and not anim:
            for p in [x for x in images if x.lower().endswith(".png")]:
                fix_faces(p, args)
        extra = post_process(r, args, [p for p in saved if p.lower().endswith(".png")])
        if recipe_hook(r, "post_process"):   # Zusatzausgaben eines eigenstaendigen Rezepts
            extra += list(recipe_hook(r, "post_process")(recipe_api, r, args, saved + extra) or [])
    finally:
        if anim:
            shutil.rmtree(out_dir, ignore_errors=True)
    if not anim:
        _add_parameters([p for p in dict.fromkeys(saved + extra) if p.lower().endswith(".png")])
    content = []
    if anim:
        # in den Chat das animierte WebP (weiche Kanten), sonst das GIF
        saved = extra
        preview = args.pop("_preview", None)   # (Mime, Bytes) - auch bei WEBM ein bewegtes Bild fuer den Chat
        if preview:
            content = [{"type": "image", "mimeType": preview[0], "data": base64.b64encode(preview[1]).decode("ascii")}]
    else:
        saved += extra
        for target in images:   # erst nach der Nachbearbeitung lesen: der Chat bekommt das freigestellte Bild
            with open(target, "rb") as fh:
                content.append({"type": "image", "mimeType": "image/png",
                                "data": base64.b64encode(_chat_image(fh.read())).decode("ascii")})
        for p in args.pop("_drop_png", []):   # anderes Format gewaehlt: nur diese Datei bleibt
            os.remove(p)
            saved.remove(p)
    args["_saved"] = saved   # fuer Aufrufer im Bild-MCP (Startbild einer Animation)
    write_status(state="done", end=time.time(), files=saved, **stat)
    if not _node_info_fresh:   # ComfyUI laeuft gerade: Knoten-Beschreibungen auffrischen, Workflows nachziehen
        _export_workflows_later(refresh=True)
    lines = [f"Fertig nach {int(time.time() - started)}s.",
             f"Rezept: {r['name']}" + (f" (Variante {fname})" if fname != r.get("workflow", "workflow.json") else ""),
             "Modell: " + ", ".join(models),
             "LoRAs: " + (", ".join(lora_list) or "keine"),
             "Stil: " + (" + ".join(style_names) or "ohne"),
             "Figur: " + (char_info or "keine"),
             "Groesse: " + ", ".join(size_info),
             f"Seed: {seed}"]
    if infos:
        lines.append("Malen nach Zahlen: " + " | ".join(infos))
    if args.get("_start_info"):
        lines.append("Startbild: " + args["_start_info"])
    if args.get("_animation_hints"):
        lines.append("Animation: " + " | ".join(args["_animation_hints"]))
    if args.get("_hints"):
        lines.append("Hinweis: " + " | ".join(args["_hints"]))
    lines.append("Gespeichert:\n" + "\n".join(saved))
    lines.append("Bitte dem Nutzer Rezept, Modell, LoRAs, Figur, Stil, Groesse und Seed nennen.")
    return [{"type": "text", "text": "\n".join(lines)}] + content


# ---------------------------------------------------------------- Malen nach Zahlen (vorhandenes Bild)

def image_to_pbn(args):
    path = (args.get("image") or "").strip().strip('"')
    if not path or not os.path.isfile(path):
        raise RuntimeError(f"Bild nicht gefunden: {path}")
    if not os.path.isfile(os.path.join(PBN_DIR, "paint_by_numbers.py")):
        raise RuntimeError(f"paint_by_numbers.py nicht gefunden in {PBN_DIR}")
    if PBN_DIR not in sys.path:  # Python laeuft mit -I, daher Pfad selbst eintragen
        sys.path.insert(0, PBN_DIR)
    import paint_by_numbers as pbn
    pal = args.get("palette")
    if pal in ("keine", "none", ""):
        pal = None
    if pal and not os.path.isfile(pal):
        pal = os.path.join(PBN_DIR, "palettes", pal if pal.endswith(".json") else pal + ".json")
    res = pbn.convert(path, args.get("save_to"), int(args.get("colors") or 20), args.get("detail") or "fine",
                      pal, args.get("title"), args.get("paper") or "A4", args.get("orientation") or "auto",
                      args.get("lines") or "on")
    f = res["files"]
    text = (f"Rezept: tool-paint_by_numbers\nMalen nach Zahlen fertig: {res['regions']} Flaechen, "
            f"{res['colors']} Farben.\nOrdner: {res['folder']}\nDrucken: {f['pdf']}\nPalette: "
            + ", ".join(f"{r['nr']}={r['name']} {r['hex']}" for r in res["palette"]))
    content = [{"type": "text", "text": text}]
    for k in ("template", "preview", "palette"):
        with open(f[k], "rb") as fh:
            content.append({"type": "image", "mimeType": "image/png",
                            "data": base64.b64encode(_chat_image(fh.read())).decode("ascii")})
    return content


# ---------------------------------------------------------------- Animierte Sticker (Werkzeug animation_sticker)

ANIM_SIZE = 640       # Wan rechnet 640 x 640 (ca. 0,4 MP, wie 480p)
ANIM_FILL = 0.72      # Anteil der Figur an der Bildseite: Rand fuer Arme und Haare, die sich bewegen
ANIM_FPS = 16         # Wan 2.2
SMOOTH_FPS = 30       # mit Interpolation (doppelt so viele Bilder); Telegram erlaubt hoechstens 30
ANIM_MAX_SEC = 3.0    # Telegram-Videosticker: hoechstens 3 s
RIFE_FILE = "rife_v4.26.safetensors"
# Hintergrund des Startbilds: kraeftige Farbe, die in der Figur nicht vorkommt (zum Freistellen jedes Bildes)
CHROMA_COLORS = {"green": ((0, 200, 60), "bright green"), "blue": ((0, 90, 255), "bright blue")}
ON_VALUES = {"on", "an", "ein", "ja", "yes", "true", "1"}
# Eingaben, die das Sticker-Rezept fuer das Startbild bekommt
START_KEYS = ("prompt", "negative", "style", "character", "outfit", "character_details", "extras", "crop", "seed")


def _on(value):
    return str(value if value is not None else "").strip().lower() in ON_VALUES


def _figure_color(im):
    """Hintergrund fuers Startbild: 'green', ausser die Figur hat selbst kraeftiges Gruen (dann 'blue')."""
    import numpy as np
    a = np.asarray(im.convert("RGBA")).astype(np.float32)
    fig = a[a[..., 3] > 200][:, :3]
    if fig.size == 0:
        return "green"
    mx, mn = fig.max(-1), fig.min(-1)
    vivid = ((mx - mn) / np.maximum(mx, 1.0) > 0.3) & (mx > 60)
    hue = _hue(fig)
    green = float((vivid & (hue > 75) & (hue < 165)).mean())
    blue = float((vivid & (hue > 190) & (hue < 250)).mean())
    return "blue" if green > 0.02 and green > blue else "green"


def animation_start(path, prompt=""):
    """Startbild (= Endbild) fuer Wan: die Figur mit Rand mittig auf einfarbigem Hintergrund, 640 x 640.
    Freigestellte Bilder (PNG mit Transparenz) kommen auf Gruen bzw. Blau - so laesst sich jedes Bild der Animation
    sauber freistellen. Gibt (Name in ComfyUI\\input, Farbe oder None, Hinweis oder None) zurueck."""
    import numpy as np
    from PIL import Image, ImageOps
    path = (path or "").strip().strip('"')
    if not path or not os.path.isfile(path):
        raise RuntimeError(f"Bild nicht gefunden: {path or '(kein Pfad)'}")
    src = ImageOps.exif_transpose(Image.open(path))
    has_alpha = src.mode in ("RGBA", "LA") or (src.mode == "P" and "transparency" in src.info)
    im = src.convert("RGBA")
    cut = has_alpha and im.getchannel("A").getextrema()[0] < 128 and im.getchannel("A").getbbox() is not None
    hint = None
    if cut:
        im = im.crop(im.getchannel("A").getbbox())
        color = "blue" if re.search(r"\bgreen\b|gruen|grün", prompt or "", re.I) else _figure_color(im)
        rgb = CHROMA_COLORS[color][0]
        fill = ANIM_FILL
    else:
        # ohne Transparenz: Rand in der Farbe der Bildkante; freigestellt wird nur per ToonOut
        a = np.asarray(im.convert("RGB"))
        edge = np.concatenate([a[0], a[-1], a[:, 0], a[:, -1]])
        rgb = tuple(int(x) for x in np.median(edge, axis=0))
        color, fill = None, 0.9
        hint = ("Eingabebild ohne Transparenz: der Hintergrund wird nur per ToonOut entfernt - sauberer wird es mit "
                "einem freigestellten Sticker (PNG mit Transparenz)")
    k = ANIM_SIZE * fill / max(im.size)
    im = im.resize((max(1, round(im.width * k)), max(1, round(im.height * k))), Image.LANCZOS)
    canvas = Image.new("RGBA", (ANIM_SIZE, ANIM_SIZE), rgb + (255,))
    canvas.alpha_composite(im, ((ANIM_SIZE - im.width) // 2, (ANIM_SIZE - im.height) // 2))
    return store_input(canvas.convert("RGB"), path), color, hint


def _add_interpolation(wf):
    """Zwischenbilder per RIFE (doppelte Bildrate) direkt hinter dem Dekodieren einfuegen."""
    dec = next((k for k, n in wf.items() if n.get("class_type") == "VAEDecode"), None)
    if not dec:
        raise RuntimeError("Im Workflow fehlt VAEDecode fuer die Interpolation.")
    for n in wf.values():
        for k, v in n.get("inputs", {}).items():
            if v == [dec, 0]:
                n["inputs"][k] = ["interp2", 0]
    wf["interp1"] = {"class_type": "FrameInterpolationModelLoader", "inputs": {"model_name": RIFE_FILE}}
    wf["interp2"] = {"class_type": "FrameInterpolate",
                     "inputs": {"interp_model": ["interp1", 0], "images": [dec, 0], "multiplier": 2}}


def _add_nag(wf, text, nag):
    """NAG (WanVideoNAG aus KJNodes) vor jeden Sampler: nur so wirkt ein Negativ-Prompt bei cfg 1.0 (Lightning-LoRA).
    NAGuidance von ComfyUI selbst wirkt bei Wan nicht (im Code geprueft 14.12.2026)."""
    clip = next((n["inputs"]["clip"] for n in wf.values() if n.get("class_type") == "CLIPTextEncode"), None)
    samplers = [n for n in wf.values() if n.get("class_type") == "KSamplerAdvanced"]
    if not clip or not samplers:
        raise RuntimeError("Im Workflow fehlt CLIPTextEncode oder KSamplerAdvanced fuer NAG.")
    wf["nag_text"] = {"class_type": "CLIPTextEncode", "inputs": {"text": text, "clip": clip}}
    for i, n in enumerate(samplers):
        wf[f"nag{i}"] = {"class_type": "WanVideoNAG", "inputs": {
            "model": n["inputs"]["model"], "conditioning": ["nag_text", 0], "nag_scale": float(nag.get("scale", 6.0)),
            "nag_alpha": float(nag.get("alpha", 0.35)), "nag_tau": float(nag.get("tau", 3.0))}}
        n["inputs"]["model"] = [f"nag{i}", 0]


def _frame_count(duration, smooth):
    """(Bilder ohne das doppelte Endbild, Bildrate). Wan braucht 4n+1 Bilder; mit Interpolation werden es doppelt so
    viele bei 30 Bilder/s (Telegram: hoechstens 30 Bilder/s und 3 s)."""
    try:
        d = float(duration) if duration not in (None, "") else 2.0
    except (TypeError, ValueError):
        raise RuntimeError(f"Dauer '{duration}' nicht verstanden (Sekunden, 1 bis 3).")
    d = min(ANIM_MAX_SEC, max(1.0, d))
    if smooth:
        return int(min(44, max(16, round(d * SMOOTH_FPS / 2 / 4) * 4))), SMOOTH_FPS
    return int(min(48, max(16, round(d * ANIM_FPS / 4) * 4))), ANIM_FPS


MOUTH_NEGATIVE = ("talking, speaking, mouth movement, lip movement, jaw movement, chewing, open mouth, "
                  "smiling with open mouth, laughing")


def run_animation(area, args):
    """Animierter Sticker: Startbild (Eingabebild oder neu per Sticker-Rezept), dann Wan/AniSora mit gleichem erstem
    und letztem Bild (nahtlose Schleife), ToonOut + Chroma-Keying je Bild, Ausgabe WEBM/WebP/GIF."""
    recipes = load_recipes()
    r = resolve(recipes, area, args.get("recipe"), {})
    if r.get("post_processing") != "animation":
        raise RuntimeError(f"Rezept {r['name']} ist kein Animations-Rezept.")
    motion = (args.get("motion") or "").strip().rstrip(". ")   # der Workflow setzt den Punkt selbst
    if not motion:
        raise RuntimeError("Bitte die Bewegung beschreiben (Parameter motion, Englisch), z. B. 'She waves her hand "
                           "happily and winks, then returns to the starting pose.'")
    smooth, anime = _on(args.get("smooth")), _on(args.get("anime_style"))
    fname = r.get("workflow", "workflow.json")
    wf = load_wf(r, fname)
    prompt, hints = motion, []
    if anime:
        cfg = r.get("anime_style")
        if cfg:
            for lo in cfg.get("loras") or []:
                inject_lora(wf, lo["file"], lo.get("strength", 1.0), lo.get("target"))
            prompt = f"{cfg['trigger']}. {motion}" if cfg.get("trigger") else motion
        else:
            hints.append(f"anime_style gibt es bei {r['name']} nicht (das Modell ist schon auf Anime trainiert) - ignoriert")
    # Mund zu (Strategie des Nutzers 14.12.2026): Negativ-Begriffe und cfg > 1 in der High-Noise-Stufe, sonst wirkt der
    # Negativ-Prompt nicht (cfg 1.0 rechnet ihn nicht). Werte im Rezept unter "mouth_closed".
    negative = ""
    if _on(args.get("mouth_closed")):
        mc = r.get("mouth_closed") or {}
        negative = mc.get("negative", MOUTH_NEGATIVE)
        prompt = f"{prompt}. {mc.get('prompt', 'Her mouth stays closed')}"
        high = [n for n in wf.values() if n.get("class_type") == "KSamplerAdvanced" and n["inputs"].get("start_at_step") == 0]
        nag = mc.get("nag")
        if nag:
            _add_nag(wf, negative, nag)
        # cfg > 1 verfaerbt mit der Lightning-LoRA die Bilder (belegt 14.12.2026: magenta bei 3.5) - Standard 1.0
        high_cfg = float(mc.get("high_cfg", 1.0))
        for n in high:
            n["inputs"]["cfg"] = high_cfg
        hints.append(f"Mund zu: Negativ-Prompt '{negative}'"
                     + (f", NAG (Staerke {nag.get('scale', 6.0)})" if nag else "")
                     + (f", cfg {high_cfg} in der ersten Stufe" if high_cfg != 1.0 else ""))
    if smooth:
        _add_interpolation(wf)
    missing = missing_files(wf)   # vor dem Startbild pruefen: sonst waere das umsonst erzeugt
    if missing:
        raise RuntimeError(f"Rezept {r['name']}: es fehlt noch: " + "; ".join(missing))
    if args.get("image"):
        # Fehler statt Erzeugung (Entscheidung des Nutzers 14.12.2026): sonst wird z. B. eine Vorlage-Animation animiert
        ignored = [k for k in START_KEYS + ("image_recipe",) if k != "seed" and args.get(k) not in (None, "")]
        if ignored:
            raise RuntimeError("image ist das Startbild, das so animiert wird, wie es ist - " + ", ".join(ignored)
                               + " gelten nur ohne image. Entweder image weglassen (dann erzeugt das Werkzeug das "
                               "Startbild aus prompt, character, style ...) oder diese Parameter weglassen.")
        try:
            from PIL import Image
            with Image.open(resolve_image(args["image"])) as im:
                frames = getattr(im, "n_frames", 1)
        except (OSError, RuntimeError):
            frames = 1
        if frames > 1:
            raise RuntimeError("image ist eine Animation. Das Startbild muss ein Standbild sein (z. B. ein Sticker der "
                               "Figur). Eine Vorlage-Animation nur ansehen und ihre Bewegung in motion beschreiben.")
    unique, fps = _frame_count(args.get("duration"), smooth)

    started = time.time()
    anim_parts = len(_progress_parts(wf))   # Fortschritt: die Animation folgt nach dem Startbild
    job_reserve(anim_parts)
    if args.get("image"):
        start = args["image"]
        start_info = "Eingabebild " + start
    else:
        if not (args.get("prompt") or "").strip():
            raise RuntimeError("Ohne Eingabebild (image) braucht es einen Prompt fuer das Startbild (Parameter prompt).")
        sub = {k: args[k] for k in START_KEYS if args.get(k) not in (None, "")}
        sub["recipe"] = args.get("image_recipe") or None
        sub["output"] = "png"
        res = run_recipe((load_areas().get(area) or {}).get("image_area", "sticker"), sub)
        start = next((p for p in sub.get("_saved", []) if p.lower().endswith(".png")), None)
        if not start:
            raise RuntimeError("Das Startbild wurde nicht erzeugt.")
        got = dict(re.findall(r"^(Rezept|Seed|LoRAs|Figur): (.*)$", res[0]["text"], re.M))
        start_info = (f"neu erzeugt mit {got.get('Rezept', '?')}, Seed {got.get('Seed', '?')}, Figur {got.get('Figur', 'keine')}, "
                      f"LoRAs {got.get('LoRAs', 'keine')}: {start}")
    name, color, hint = animation_start(start, args.get("prompt") or "")
    if hint:
        hints.append(hint)
    seed = int(args["seed"]) if args.get("seed") not in (None, "") else random.randint(0, 2**48)
    args["_background_value"] = CHROMA_COLORS[color][1] if color else "single-colored"
    fill_workflow(wf, prompt, negative, seed, args, {"IMAGE": name, "LENGTH": unique + 1})
    args["_anim"] = {"fps": fps, "chroma": bool(color)}
    args["_start_info"] = start_info
    args["_hints"] = args.get("_hints", []) + hints
    areas = load_areas()
    args["_meta"] = {"version": 1, "tool": (areas.get(area) or {}).get("tool", "animation_" + str(area)),
                     "recipe": r["name"], "seed": seed, "full_prompt": prompt, "start_image": start,
                     **{k: args[k] for k in META_KEYS if args.get(k) not in (None, "")}}

    models = sorted({n["inputs"].get(MODEL_DIRS[n["class_type"]][0]) for n in wf.values()
                     if n.get("class_type") in ("UNETLoader", "CheckpointLoaderSimple")})
    lora_list = [f"{n['inputs']['lora_name']} ({n['inputs'].get('strength_model')})" for n in wf.values()
                 if n.get("class_type") in ("LoraLoaderModelOnly", "LoraLoader")]
    size_info = [f"Berechnung {ANIM_SIZE}x{ANIM_SIZE}", f"{unique} Bilder" + (" x2 (RIFE)" if smooth else ""),
                 f"{fps} Bilder/s", "Sticker 512x512"]
    char_info = f"im Startbild: {args['character']}" if args.get("character") and not args.get("image") else ""
    stat = {"recipe": r["name"], "area": area, "variant": fname, "models": models, "loras": lora_list,
            "style": "ohne", "character": char_info or "keine", "size": ", ".join(size_info), "seed": seed,
            "start": started}
    write_status(state="running", **stat)
    job_release(anim_parts)
    try:
        return _run_recipe_send(r, args, wf, fname, HIRES_TIMEOUT, started, stat, models, lora_list, [],
                                char_info, size_info, seed)
    except Exception as e:
        write_status(state="error", end=time.time(), error=str(e)[:300], **stat)
        raise


def finish_animation(r, args, pngs):
    """Einzelbilder von ComfyUI (mit ToonOut-Maske) -> freigestellt -> eine Datei (WebP, WEBM oder GIF) im Bilder-Ordner."""
    if HERE not in sys.path:   # Python laeuft mit -I, daher Pfad selbst eintragen
        sys.path.insert(0, HERE)
    import animation_export as ae
    from PIL import Image, ImageFilter
    info = args.get("_anim") or {}
    pngs = sorted(pngs)
    if len(pngs) > 2:
        pngs = pngs[:-1]   # letztes Bild = erstes (Schleife), sonst stockt sie an der Naht
    tag = None
    frames = []
    for p in pngs:
        im = Image.open(p)
        if tag is None:
            tag = _meta_tag(im)   # Prompt/Seed (lokalki) fuer die fertige Datei
        im = im.convert("RGBA")
        if info.get("chroma"):
            # ToonOut grenzt die Figur grob ab (2 px erweitert), das Chroma-Keying macht Kanten und Luecken zwischen
            # Haarstraehnen sauber und nimmt den Farbstich des Hintergrunds weg
            im.putalpha(im.getchannel("A").filter(ImageFilter.MaxFilter(5)))
            im = _chroma_cutout(im, strands=True)
        frames.append(im)
    wanted = _one_format(args.get("output") or r.get("default_output"), ANIMATION_FORMATS)
    base = r["name"] + time.strftime("_%Y%m%d-%H%M%S")
    target, notes, args["_preview"] = ae.export(
        frames, info.get("fps", ANIM_FPS), wanted, _save_dir(args), base,
        ffmpeg=_path(S.get("ffmpeg"), r"..\Tools\ffmpeg\bin\ffmpeg.exe"), tag=tag)
    args["_animation_hints"] = notes
    return [target]


# ---------------------------------------------------------------- Rezeptliste

def list_recipes(args):
    recipes = load_recipes()
    area = (args.get("area") or "").strip().lower()
    lines = []
    for r in sorted(recipes.values(), key=lambda x: (x.get("area", ""), x["name"])):
        if area and r.get("area") != area:
            continue
        try:
            missing = missing_files(load_wf(r, r.get("workflow", "workflow.json")))
        except RuntimeError as e:
            missing = [str(e)]
        status = "bereit" if not missing else "fehlt: " + "; ".join(missing)
        if r.get("_disabled"):
            status = "ausgeschaltet (Local AI Manager)"
        elif r.get("status") == "planned":
            status = "geplant"
        lines.append(f"- {r['name']} [{r.get('area')}] {r.get('title', '')} -> {status}")
    return [{"type": "text", "text": "\n".join(lines) or "Keine Rezepte gefunden."}]


# ---------------------------------------------------------------- MCP-Werkzeuge

BASE_PROPS = {
    "prompt": {"type": "string", "description": "Bildbeschreibung bzw. Anweisung (Englisch)"},
    "recipe": {"type": "string", "description": "Voller Rezeptname oder Namensteile (z. B. 'illustrious', "
                                                "'anima high', '4k'). Leer = Standard des Bereichs"},
    "style": {"type": "string", "description": "Stil(e) aus der Stil-Tabelle, mehrere mit + (z. B. 'chibi+kemonomimi')"},
    "format": {"type": "string", "description": "square, portrait, landscape, 16:9, 9:16 oder 21:9"},
    "negative": {"type": "string", "description": "Was nicht im Bild sein soll"},
    "width": {"type": "integer", "description": "Breite in Pixeln (statt format)"},
    "height": {"type": "integer", "description": "Hoehe in Pixeln (statt format)"},
    "seed": {"type": "integer", "description": "Fester Seed fuer reproduzierbare Bilder"},
    "save_to": {"type": "string", "description": "Optionaler Zielordner (absoluter Pfad)"},
}
OPT_PROPS = {
    "target_size": {"type": "integer", "description": "Nur Stufe high: lange Bildseite in Pixeln (2048-8192, Standard 4096)"},
    "image": {"type": "string", "description": "Eingabebild: absoluter Pfad auf dem PC mit ComfyUI (z. B. aus 'Gespeichert:'), ODER nur der Dateiname eines fertigen Bildes, ODER 'upload:<name>' "
                                              "(vorher per POST /upload geschickt, z. B. vom Notebook), ODER "
                                              "http(s)-Link, ODER Data-URL/Base64. Liegt das Bild auf einem anderen "
                                              "Rechner, erst hochladen: curl -H \"Authorization: Bearer $env:LLAMA_SWAP_KEY\" "
                                              "--data-binary \"@datei.png\" \"<MCP-Adresse ohne /mcp>/upload?name=datei.png\" "
                                              "-> Antwort enthaelt den Wert fuer image"},
    "strength": {"type": "number", "description": "Wie stark veraendert/nachgeschliffen wird (0.15-0.6)"},
    "description": {"type": "string", "description": "Anima-Tags des Ergebnisses fuer den Nachschliff"},
    "colors": {"type": "integer", "description": "Malen nach Zahlen: Anzahl Farben (12 einfach, 20 Standard, 30 sehr detailreich)"},
    "detail": {"type": "string", "enum": ["coarse", "medium", "fine", "very_fine"], "description": "Malen nach Zahlen: Detailstufe"},
    "palette": {"type": "string", "description": "Malen nach Zahlen: eigene Farbpalette, z. B. acrylic-24-example"},
    "title": {"type": "string", "description": "Malen nach Zahlen: Titel auf den Druckseiten"},
    "paper": {"type": "string", "enum": ["A5", "A4", "A3"], "description": "Malen nach Zahlen: Papierformat (Standard A4)"},
    "orientation": {"type": "string", "enum": ["auto", "portrait", "landscape"], "description": "Malen nach Zahlen: hoch (portrait), quer (landscape) oder wie das Bild (auto)"},
    "lines": {"type": "string", "enum": ["on", "off"], "description": "Malen nach Zahlen: dunkle Linien des Originals mitdrucken (Standard on)"},
    "image2": {"type": "string", "description": "Zweites Bild (Mehrfach-Referenz), Angabe wie bei image"},
    "output": {"type": "string", "description": "Zusatzformate, kommagetrennt: png, ico"},
    "crop": {"type": "string", "enum": ["full_body", "upper_body", "shoulders", "head"],
             "description": "Bildausschnitt: full_body (Standard), upper_body (ab Taille), shoulders "
                            "(Kopf und Schultern, z. B. Emoji-Sticker/Profilbild), head (nur Gesicht). Den Ausschnitt "
                            "hier setzen und im Prompt nicht widersprechen. Ohne crop gilt ein Ausschnitt-Tag im Prompt "
                            "(portrait, upper body ...); steht 'full body' im Negativ-Prompt, setzt das Rezept keinen."},
    "border": {"type": "string", "enum": ["none", "white", "black"],
               "description": "Sticker: Kontur um die freigestellte Figur - none (Standard, sauber transparent), "
                              "white (weisser Rand wie bei gestanzten Aufklebern), black"},
    "cm": {"type": "number", "description": "Druckgroesse der langen Seite in cm (300 dpi), z. B. 8"},
    "variants": {"type": "string", "description": "Sticker-Set: Gefuehle/Posen kommagetrennt, z. B. 'happy, sad, "
                                                   "angry, thumbs up' (je Variante ein Sticker, max. 16)"},
}


STICKER_OUTPUT = {"type": "string", "enum": ["png", "webp", "emoji"],
                  "description": "Genau ein Format: png (volle Aufloesung, Standard), webp (512 px, normaler Sticker fuer "
                                 "Telegram/WhatsApp, auch wenn der Nutzer 'Emoji' sagt), emoji (100x100 px) NUR, wenn "
                                 "ausdruecklich ein Telegram-Emoji-Set bzw. Premium-Emoji verlangt wird."}


def recipe_ready(r):
    """Alle Modelldateien und Zusatzknoten des Standard-Workflows vorhanden?"""
    try:
        return not missing_files(load_wf(r, r.get("workflow", "workflow.json")))
    except RuntimeError:
        return False


def _default_first(rs):
    return sorted(rs, key=lambda r: (not r.get("default"), _TIER_ORDER.get(r.get("tier"), 3), r["name"]))


def animation_tool(key, b, recipes, tools):
    """Werkzeug fuer animierte Sticker: Bewegung (motion) + Startbild - entweder image oder neu per Sticker-Rezept
    (dessen Parameter prompt, character, style, crop ... werden durchgereicht, damit die Prompt-Karten im Chat gelten)."""
    ready = _default_first([r for r in recipes.values()
                            if r.get("area") == key and r.get("status") != "planned" and recipe_ready(r)])
    if not ready:
        return None
    img_area = b.get("image_area", "sticker")
    img_tool = next((t for t in tools if t.get("_area") == img_area), None)
    starts = _default_first([r for r in recipes.values() if r.get("area") == img_area and r.get("status") != "planned"
                             and r.get("post_processing") == "sticker" and not r.get("variants")
                             and not r.get("input_image") and recipe_ready(r)])
    lines = [b.get("description", ""), "",
             "Rezepte (Parameter recipe = voller Name oder Namensteile; * = Standard, wenn nichts passt):"]
    for r in ready:
        lines.append(f"- {r['name']}{'*' if r.get('default') else ''}: {r.get('usage', '')}")
    lines.append("Bewegung (Parameter motion, Pflicht): " + (ready[0].get("motion_hint") or "Englisch, nur die Bewegung."))
    props = {
        "recipe": BASE_PROPS["recipe"],
        "motion": {"type": "string", "description": "Bewegung auf Englisch, nur die Bewegung mit Ablauf, z. B. 'She "
                                                    "waves her hand happily and winks, then returns to the starting pose.'"},
        "image": dict(OPT_PROPS["image"], description="Startbild, das animiert wird (am besten ein freigestellter "
                                                       "Sticker, PNG mit Transparenz). " + OPT_PROPS["image"]["description"]),
        "duration": {"type": "number", "description": "Laenge der Schleife in Sekunden, 1 bis 3 (Standard 2; Telegram: hoechstens 3)"},
        "smooth": {"type": "string", "enum": ["off", "on"],
                   "description": "off = 16 Bilder/s wie von Wan (Standard, anime-typisch, kleine Dateien); "
                                  "on = Zwischenbilder per RIFE, ca. 30 Bilder/s (fluessiger, groessere Dateien)"},
        "output": {"type": "string", "enum": list(ANIMATION_FORMATS),
                   "description": "Genau ein Format: webp (animiert, WhatsApp; Standard), webm (Telegram-Videosticker), gif"},
        "mouth_closed": {"type": "string", "enum": ["off", "on"],
                         "description": "on = der Mund soll die ganze Schleife geschlossen bleiben (Negativ-Prompt gegen Sprechen/Lachen, Negativ-Prompt). "
                                        "Setzen, wenn der Nutzer das will; den Mund dann in motion nicht erwaehnen."},
        "seed": BASE_PROPS["seed"],
        "save_to": BASE_PROPS["save_to"],
    }
    if any(r.get("anime_style") for r in ready):
        props["anime_style"] = {"type": "string", "enum": ["off", "on"],
                                "description": "Anime-LoRA fuer traditionelle Anime-Bewegung (nur Wan, Standard off). "
                                               "on, wenn die Bewegung zu realistisch/3D wirkt."}
    if starts and img_tool:
        default = starts[0]["name"]
        sp = img_tool["inputSchema"]["properties"]
        props["prompt"] = {"type": "string", "description": "Nur ohne image: Startbild wie beim Werkzeug "
                                                            f"{img_tool['name']} beschreiben (Tags, Englisch)"}
        props["negative"] = dict(BASE_PROPS["negative"], description="Nur ohne image: was nicht im Startbild sein soll")
        props["image_recipe"] = {"type": "string", "enum": [r["name"] for r in starts],
                                 "description": f"Nur ohne image: Sticker-Rezept fuer das Startbild. Standard: {default}"}
        for k in ("character", "outfit", "character_details", "style", "extras", "crop"):
            if k in sp:
                props[k] = sp[k]
        lines.append(f"Startbild: Mit image wird dieses Bild animiert. Ohne image erzeugt zuerst das Sticker-Rezept "
                     f"image_recipe (Standard {default}) das Startbild aus prompt, character, style, crop usw. - "
                     "Prompt-Regeln dafuer:\n  " + starts[0].get('prompt_hint', '').strip().replace("\n", "\n  "))
        styles = sorted((starts[0].get("styles") or {}).keys())
        if styles and "style" in props:
            lines.append("Stile (Parameter style): " + ", ".join(styles))   # Wortlaut liest der Chat aus
        else:
            props.pop("style", None)
    lines.append(b.get("selection", "Nennt der Nutzer ein Rezept, genau das nehmen."))
    lines.append("Dauert inkl. Laden ca. 3-10 Minuten, beim ersten Mal laenger (zwei Modelle mit je ca. 15 GB). "
                 "Waehrend der Erzeugung keine weiteren Anfragen.")
    lines.append("Danach dem Nutzer Rezept, Modell, LoRAs, Seed, Startbild und die Dateien (WEBM, WebP, GIF) nennen.")
    return {"name": b.get("tool", "animation_" + key), "_area": key, "description": "\n".join(lines),
            "inputSchema": {"type": "object", "properties": props, "required": ["motion"]}}


def build_tools():
    recipes = load_recipes()
    areas = load_areas()
    tools = []
    for key, b in areas.items():
        if b.get("kind") == "animation":   # baut animation_tool, sobald die Bild-Werkzeuge stehen
            continue
        ready = [r for r in recipes.values() if r.get("area") == key and r.get("status") != "planned"
                 and not recipe_hook(r, "tool") and recipe_ready(r)]
        if not ready:
            continue
        ready.sort(key=lambda r: (not r.get("default"), r["name"]))
        lines = [b.get("description", ""), "",
                 "Rezepte (Parameter recipe = voller Name oder Namensteile; * = Standard, wenn nichts passt):"]
        hints, styles, props = {}, set(), dict(BASE_PROPS)
        for r in ready:
            star = "*" if r.get("default") else ""
            extra = f" Nicht fuer: {r['not_for']}" if r.get("not_for") else ""
            lines.append(f"- {r['name']}{star}: {r.get('usage', '')}{extra}")
            if r.get("prompt_hint"):
                hints.setdefault(r["prompt_hint"], []).append(r.get("model", r["name"]))
            styles |= set((r.get("styles") or {}).keys())
            text = json.dumps(_load_json(os.path.join(r["_folder"], r.get("workflow", "workflow.json"))) or {})
            for alt_wf in (r.get("workflow_when") or {}).values():
                if not alt_wf.startswith("!"):
                    text += json.dumps(_load_json(os.path.join(r["_folder"], alt_wf)) or {})
            if r.get("tier") == "high" or "%TARGET_W%" in text:
                props["target_size"] = OPT_PROPS["target_size"]
            if "%IMAGE%" in text:
                props["image"] = OPT_PROPS["image"]
            if "%IMAGE2%" in text:
                props["image2"] = OPT_PROPS["image2"]
            if r.get("post_processing"):
                props["output"] = STICKER_OUTPUT if r.get("post_processing") == "sticker" else OPT_PROPS["output"]
            if r.get("print"):
                props["cm"] = OPT_PROPS["cm"]
            if r.get("variants"):
                props["variants"] = OPT_PROPS["variants"]
            if r.get("crop"):
                props["crop"] = OPT_PROPS["crop"]
            if r.get("post_processing") == "sticker":
                props["border"] = OPT_PROPS["border"]
            if "%STRENGTH" in text:
                props["strength"] = OPT_PROPS["strength"]
            if "%DESCRIPTION%" in text:
                props["description"] = OPT_PROPS["description"]
            if "PaintByNumbers" in text:
                for k in PBN_KEYS:
                    props[k] = OPT_PROPS[k]
            for cond in (r.get("workflow_when") or {}):
                p, _, v = cond.partition("=")
                props.setdefault(p, {"type": "string", "description": f"Variante ({p})"})
                props[p]["description"] = props[p]["description"].rstrip(")") + f", {v})"
        if hints:
            lines.append("Prompt-Regeln (Prompt immer Englisch):")
            for text, mods in hints.items():
                # mehrzeilige Hinweise (Aufbau/Beispiel/Negativ/Vermeiden) eingerueckt unter dem Modell
                lines.append(f"- {'/'.join(sorted(set(mods)))}:\n  " + text.strip().replace("\n", "\n  "))
        figs = [f for f in load_characters().values() if key != "nsfw" or f.get("adult")]
        # die Liste "name = Anzeigename" steht am Ende hinter "): " - der Bild-Generator im Chat liest sie dort
        props["character"] = {"type": "string", "description": "Figur(en), mehrere in einem Bild mit Komma, Reihenfolge "
                              "von links nach rechts; jede Figur bekommt ihren eigenen Bildbereich und beim Nachmalen ihr "
                              "eigenes Gesicht. Freie Personen ohne LoRA: girl_1, girl_2, boy_1 ... - Merkmale dann in "
                              "character_details, z. B. 'girl_1: red eyes, black hair; girl_2: green eyes, blonde hair'. "
                              "Figuren mit LoRA aus dem Figuren-Ordner (Name, Anzeige): "
                              + ", ".join(f"{f['name']} = {f.get('display_name', '')}" for f in figs)}
        props["outfit"] = {"type": "string", "description": "Outfit der Figur (Standard 'default', 'none' = "
                           "Kleidung frei im Prompt); bei mehreren Figuren auch je Figur: 'figur_a=none, figur_b=default'"}
        props["character_details"] = {"type": "string", "description": "Merkmale je Figur (Kleidung, Haare, Augen, Pose ...), "
                                      "gelten nur fuer diese Figur: 'figur_a: red hair, skirt; girl_1: black hair'. "
                                      "Was alle betrifft (Ort, Licht, Umarmung ...), gehoert in prompt."}
        props["face_fix"] = {"type": "boolean", "description": "Gesichter einzeln nachmalen (Standard an; Haende werden "
                             "immer nachgemalt). Nur auf Wunsch des Nutzers abschalten."}
        lines.append("Figuren (Parameter character; Ausloesewoerter und Personenzahl wie 1girl, 1boy werden "
                     "automatisch gesetzt): " + ", ".join([f["name"] for f in figs] + ["girl_1/boy_1 ... (freie Person)"])
                     + ". Mehrere Personen mit unterschiedlichen Merkmalen (Haar-, Augenfarbe, Kleidung): als Figuren "
                       "angeben, nicht nur im Prompt - sonst mischen sich die Merkmale.")
        fams = {family(r) for r in ready}
        extras = []
        for x in load_extras().values():
            has = sorted(f for f, l in (x.get("loras") or {}).items() if f in fams and lora_exists(l.get("file", "")))
            if has or x.get("tags"):
                kind = EXTRA_KINDS.get(x.get("kind", ""), x.get("kind", ""))
                extras.append(f"{x['name']} ({kind}" + (f", nur {'/'.join(has)}" if has and len(has) < len(fams) else "")
                              + (f": {x['description']}" if x.get("description") else "") + ")")
        if extras:
            props["extras"] = {"type": "string", "description": "Zusatz-LoRAs (Kleidung, Pose, Gebaeude, Stil ...), mehrere mit "
                               "Komma. Nur nehmen, wenn der Nutzer so etwas will; Ausloesewoerter kommen automatisch. "
                               "'nur X' = gibt es nur fuer Rezepte der Familie X: " + "; ".join(extras)}
            lines.append("Extras (Parameter extras): " + "; ".join(extras))
        if styles:
            lines.append("Stile (Parameter style): " + ", ".join(sorted(styles)))
        else:
            props.pop("style", None)
        lines.append(b.get("selection", "Nennt der Nutzer ein Modell, einen Zweck oder ein Rezept, genau das nehmen. "
                                        "Sonst selbst das passendste Rezept waehlen."))
        lines.append("Personenzahl: Bittet der Nutzer um EINE Person/Figur, genau eine erzeugen (Tags: 1girl bzw. 1boy + solo; "
                     "Saetze: 'a single woman, alone'). Nennt er mehrere oder zaehlt Personen auf, die Zahl angeben "
                     "(2girls / 1girl, 1boy / 3girls bzw. 'two women', 'three friends') und jede Person einzeln beschreiben.")
        lines.append("Nach dem Bild dem Nutzer Rezept, Modell, LoRAs, Stil, Groesse und Seed nennen. "
                     "Dauert inkl. Laden 1-5 Minuten (high laenger). Waehrend der Erzeugung keine weiteren Anfragen.")
        required = ["prompt"] if all(r.get("prompt_required", True) for r in ready) else []
        tools.append({"name": b.get("tool", "image_" + key), "_area": key,
                      "description": "\n".join(lines),
                      "inputSchema": {"type": "object", "properties": props, "required": required}})
    tools.append({"name": "paint_by_numbers_from_image", "_area": None,
                  "description": ("Rezept tool-paint_by_numbers: macht aus einem vorhandenen Bild (Parameter image) "
                                  "eine Malen-nach-Zahlen-Vorlage mit Farbpalette, Vorschau und PDF. Ohne ComfyUI, "
                                  "dauert Sekunden."),
                  "inputSchema": {"type": "object", "properties": {
                      "image": OPT_PROPS["image"], "colors": OPT_PROPS["colors"], "detail": OPT_PROPS["detail"],
                      "palette": OPT_PROPS["palette"], "title": OPT_PROPS["title"], "paper": OPT_PROPS["paper"],
                      "orientation": OPT_PROPS["orientation"], "lines": OPT_PROPS["lines"],
                      "save_to": {"type": "string", "description": "Zielordner (Standard: BILDNAME_pbn neben dem Bild)"}},
                      "required": ["image"]}})
    for key, b in areas.items():
        if b.get("kind") == "animation":
            t = animation_tool(key, b, recipes, tools)
            if t:
                tools.append(t)
    for r in sorted(recipes.values(), key=lambda x: x["name"]):   # eigenstaendige Rezepte mit eigenem Werkzeug
        if recipe_hook(r, "tool") and r.get("status") != "planned" and recipe_ready(r):
            try:
                t = recipe_hook(r, "tool")(recipe_api, r)
            except Exception as e:
                warn(f"{r['name']}: Werkzeug nicht gebaut:", e)
                continue
            if t and not any(x["name"] == t["name"] for x in tools):
                tools.append(dict(t, _area=None, _recipe=r["name"]))
    tools.append({"name": "list_characters", "_area": None,
                  "description": "Listet die Figuren (Charakter-LoRAs) mit passenden Modellfamilien, Outfits und Status.",
                  "inputSchema": {"type": "object", "properties": {}}})
    tools.append({"name": "list_recipes", "_area": None,
                  "description": "Listet alle Bild-Rezepte mit Bereich und Status (bereit / was noch fehlt).",
                  "inputSchema": {"type": "object", "properties": {
                      "area": {"type": "string", "description": "Optional nur dieser Bereich"}}}})
    return tools


def recipe_tool(name):
    """Rezept, dessen recipe.py das Werkzeug name baut (tool() liefert {"name": ...}), oder None."""
    for r in load_recipes().values():
        if recipe_hook(r, "tool") and r.get("status") != "planned" and _tool_name(r) == name:
            return r
    return None


def _tool_name(r):
    try:
        return (recipe_hook(r, "tool")(recipe_api, r) or {}).get("name")
    except Exception:
        return None


def handle(msg):
    method = msg.get("method")
    if method == "initialize":
        version = msg.get("params", {}).get("protocolVersion") or "2025-06-18"
        return {"protocolVersion": version, "capabilities": {"tools": {}}, "serverInfo": SERVER_INFO}
    if method == "ping":
        return {}
    if method == "tools/list":
        return {"tools": [{k: v for k, v in t.items() if not k.startswith("_")} for t in build_tools()]}
    if method == "tools/call":
        params = msg.get("params", {})
        name, args = params.get("name"), dict(params.get("arguments") or {})
        try:
            for k in ("image", "image2"):   # Upload-Name, Link oder Base64 -> Pfad auf diesem PC
                if args.get(k):
                    args[k] = resolve_image(args[k])
            if name == "paint_by_numbers_from_image":
                return {"content": image_to_pbn(args), "isError": False}
            if name == "list_recipes":
                return {"content": list_recipes(args), "isError": False}
            if name == "list_characters":
                return {"content": list_characters(args), "isError": False}
            own = recipe_tool(name)
            if own:   # Werkzeug eines eigenstaendigen Rezepts (recipe.py)
                return {"content": recipe_hook(own, "run")(recipe_api, own, args), "isError": False}
            areas = load_areas()
            key = next((k for k, b in areas.items() if b.get("tool", "image_" + k) == name), None)
            if key is None:
                raise RuntimeError(f"Unbekanntes Werkzeug: {name}")
            if areas[key].get("kind") == "animation":
                return {"content": run_animation(key, args), "isError": False}
            return {"content": run_recipe(key, args), "isError": False}
        except Exception as e:
            error(e)
            return {"content": [{"type": "text", "text": f"Fehler: {e}"}], "isError": True}
    raise KeyError(method)


def respond(msg):
    """Eine JSON-RPC-Nachricht beantworten; None bei Benachrichtigungen und Antworten des Clients."""
    if not isinstance(msg, dict) or "id" not in msg or "method" not in msg:
        return None
    try:
        return {"jsonrpc": "2.0", "id": msg["id"], "result": handle(msg)}
    except KeyError:
        return {"jsonrpc": "2.0", "id": msg["id"],
                "error": {"code": -32601, "message": f"Method not found: {msg.get('method')}"}}
    except Exception as e:
        error(e)
        return {"jsonrpc": "2.0", "id": msg["id"], "error": {"code": -32603, "message": str(e)[:500]}}


def send(obj):
    sys.stdout.buffer.write((json.dumps(obj, ensure_ascii=False) + "\n").encode("utf-8"))
    sys.stdout.buffer.flush()


def stdio_service():
    log(f"bereit. route={ROUTE} comfy={COMFY} recipes={RECIPE_DIR} key={'ja' if KEY else 'nein'}")
    for line in sys.stdin.buffer:
        line = line.strip()
        if not line:
            continue
        try:
            msg = json.loads(line.decode("utf-8"))
        except ValueError:
            send({"jsonrpc": "2.0", "id": None, "error": {"code": -32700, "message": "Parse error"}})
            continue
        a = respond(msg)
        if a:
            send(a)


# ---------------------------------------------------------------- HTTP-Dienst

def download_links(result, base):
    """Gespeicherte Dateien im Bilder-Ordner als Download-Adressen anhaengen (fuer das Notebook)."""
    content = result.get("content") if isinstance(result, dict) else None
    if not content:
        return
    root = os.path.abspath(OUTPUT_DIR)
    pattern = re.compile(re.escape(root) + r"[\\/][^\r\n|]*", re.I)
    urls = []
    for c in list(content):
        if c.get("type") != "text":
            continue
        for match in pattern.findall(c.get("text", "")):
            p = match.strip().rstrip(".,;)")
            if os.path.isfile(p):
                url = base + "/images/" + urllib.parse.quote(os.path.relpath(p, root).replace(os.sep, "/"))
                if url not in urls:
                    urls.append(url)
    if urls:
        content.append({"type": "text", "text": "Download (auch vom Notebook; der Browser fragt nach einer Anmeldung: "
                                                "Benutzer beliebig, Passwort = API-Key):\n" + "\n".join(urls)})


def _comfy_progress():
    """ComfyUI-Fortschritt, den der Local AI Manager schreibt (comfy_progress.json); None wenn alt/fehlt."""
    try:
        f = _load_json(os.path.join(HERE, "comfy_progress.json"), None)
    except Exception:   # wird gerade geschrieben
        return None
    if not isinstance(f, dict) or time.time() - float(f.get("time") or 0) > 10:
        return None
    return f


# Felder aus comfy_progress.json, die an den Chat gehen (part/parts/done/tile/tiles: Plan dieses Auftrags, sonst 0)
PROGRESS_KEYS = ("comfy", "step", "max", "pass", "queued", "part", "parts", "done", "tile", "tiles")


def _progress_text(f, sec):
    if not f:
        return f"läuft seit {sec} s"
    if f.get("comfy") == "off":
        return f"ComfyUI wird gestartet … ({sec} s)"
    if f.get("comfy") == "loading":
        return f"ComfyUI lädt … ({sec} s)"
    queue = f" · {f['queued']} weitere in der Warteschlange" if f.get("queued") else ""
    if f.get("computing") and f.get("parts"):
        step = f" · Schritt {f['step']}/{f['max']}" if f.get("step") is not None and f.get("max") else ""
        tile = f" · Kachel {f['tile']}/{f['tiles']}" if (f.get("tiles") or 0) > 1 else ""
        return f"Teil {f['part']}/{f['parts']}{step}{tile} · {round(100 * (f.get('done') or 0))} %{queue} · {sec} s"
    if f.get("computing") and f.get("step") is not None and f.get("max"):
        part = f" · Teil {f['pass']}" if (f.get("pass") or 0) > 1 else ""
        return f"Schritt {f['step']}/{f['max']}{part}{queue} · {sec} s"
    if f.get("computing"):
        return f"rechnet … ({sec} s)"
    return f"bereitet vor … ({sec} s)"


IMAGE_TYPES = (".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".webm")
THUMB_DIR = ".thumbs"   # Vorschaubilder im Bilder-Ordner (versteckt, wird nicht aufgelistet)


def image_path(rel):
    """Datei im Bilder-Ordner (ohne Ausbruch); None wenn nicht vorhanden oder ausserhalb."""
    root = os.path.realpath(OUTPUT_DIR)
    p = os.path.realpath(os.path.join(root, rel.replace("/", os.sep)))
    try:
        inside = os.path.commonpath([root, p]) == root and p != root
    except ValueError:   # anderes Laufwerk
        inside = False
    return p if inside and os.path.isfile(p) else None


def image_info(rel):
    """Eingaben eines fertigen Bildes aus dem PNG: Text-Block "lokalki" (Bild-MCP ab 05.12.2026); fuer aeltere Bilder
    aus dem Workflow, den ComfyUI mitschreibt (Text-Block "prompt": Seed, Texte, Rezept aus dem Dateinamen).
    Zusatzformate (.webp, .ico ...) lesen das PNG gleichen Namens."""
    p = image_path(rel)
    if p and p.lower().endswith((".webp", ".webm", ".gif")):
        meta = _read_meta_tag(p)
        if meta:
            from PIL import Image
            if p.lower().endswith(".webm"):
                size = (512, 512)
            else:
                with Image.open(p) as im:
                    size = im.size
            return {"file": os.path.basename(p), "image_width": size[0], "image_height": size[1], **meta, "source": "lokalki"}
    if p and not p.lower().endswith(".png"):   # aeltere Zusatzformate: das PNG gleichen Namens
        p = image_path(os.path.splitext(rel)[0] + ".png") or image_path(re.sub(r"_emoji$", "", os.path.splitext(rel)[0]) + ".png")
    if not p or not p.lower().endswith(".png"):
        return None
    from PIL import Image
    with Image.open(p) as im:
        text = dict(getattr(im, "text", None) or {})
        size = im.size
    copy = os.path.join(COMFY_DIR, "output", os.path.basename(p))
    if not text and os.path.isfile(copy):   # aeltere Sticker verloren die Daten beim Freistellen; ComfyUI hat noch eine Kopie
        with Image.open(copy) as im:
            text = dict(getattr(im, "text", None) or {})
    # Bildgroesse eigens benannt: width/height in den Angaben sind die angefragte Groesse
    info = {"file": os.path.basename(p), "image_width": size[0], "image_height": size[1]}
    try:
        meta = json.loads(text.get("lokalki") or "null")
    except ValueError:
        meta = None
    if isinstance(meta, dict) and meta:
        info.update(meta)
        info["source"] = "lokalki"
        return info
    try:
        wf = json.loads(text.get("prompt") or "null")
    except ValueError:
        wf = None
    if not isinstance(wf, dict):
        info["source"] = "none"
        return info
    info["source"] = "comfyui"
    nodes = {k: n for k, n in wf.items() if isinstance(n, dict)}
    sampler = next((n for n in nodes.values() if n.get("class_type") in ("KSampler", "KSamplerAdvanced")
                    and isinstance(n.get("inputs", {}).get("positive"), list)), None)
    for n in nodes.values():
        for k in ("seed", "noise_seed"):
            if isinstance(n.get("inputs", {}).get(k), int):
                info.setdefault("seed", n["inputs"][k])

    def text_of(ref):
        node = nodes.get(str(ref[0])) if isinstance(ref, list) else None
        while node and node.get("class_type") != "CLIPTextEncode":   # z. B. ControlNet dazwischen
            ref = node.get("inputs", {}).get("positive") or node.get("inputs", {}).get("conditioning")
            node = nodes.get(str(ref[0])) if isinstance(ref, list) else None
        return node["inputs"].get("text") if node else None
    if sampler:
        info["full_prompt"] = text_of(sampler["inputs"].get("positive"))
        info["full_negative"] = text_of(sampler["inputs"].get("negative"))
    save = next((n for n in nodes.values() if n.get("class_type") == "SaveImage"), None)
    prefix = (save or {}).get("inputs", {}).get("filename_prefix")
    recipes = load_recipes()
    if isinstance(prefix, str) and prefix in recipes:
        info["recipe"] = prefix
        # eigener Prompt geschaetzt: der gesendete ohne die festen Tags des Rezepts (und ohne Ausschnitt/Hintergrund)
        fixed = _recipe_fixed_tokens(recipes[prefix])
        for k, out in (("full_prompt", "prompt"), ("full_negative", "negative")):
            if isinstance(info.get(k), str):
                own = [t for t in _tokens(info[k]) if t.lower() not in fixed[out]]
                info[out] = ", ".join(own)
    return {k: v for k, v in info.items() if v not in (None, "")}


FILE_FORMATS = {".png": "PNG", ".jpg": "JPEG", ".jpeg": "JPEG", ".webp": "WebP", ".gif": "GIF", ".bmp": "BMP",
                ".ico": "ICO", ".webm": "WEBM (Video)", ".mp4": "MP4 (Video)"}


def image_props(rel):
    """Eigenschaften einer Datei im Bilder-Ordner (Rechtsklick -> Eigenschaften im Chat): Format, Aufloesung, Groesse,
    Datum, Farbmodus und Transparenz, Animation (Bilder, Bilder/s, Dauer) und Zusatzformate desselben Bildes."""
    p = image_path(rel)
    if not p:
        return None
    root = os.path.realpath(OUTPUT_DIR)
    st = os.stat(p)
    ext = os.path.splitext(p)[1].lower()
    created = getattr(st, "st_birthtime", None) or (st.st_ctime if os.name == "nt" else None)
    props = {"file": os.path.basename(p), "folder": os.path.dirname(os.path.relpath(p, root)).replace(os.sep, "/"),
             "format": FILE_FORMATS.get(ext, ext.lstrip(".").upper()), "size": st.st_size,
             "modified": int(st.st_mtime), "created": int(created) if created else None}
    try:
        if ext == ".webm":
            props.update(_webm_props(p))
        else:
            from PIL import Image
            with Image.open(p) as im:
                props.update(width=im.size[0], height=im.size[1], mode=im.mode,
                             alpha=im.mode in ("RGBA", "LA", "PA") or "transparency" in im.info)
                frames = getattr(im, "n_frames", 1)
                if frames > 1:
                    ms = 0
                    for i in range(frames):
                        im.seek(i)
                        if not im.info.get("duration"):
                            im.load()   # WebP: Dauer erst nach dem Laden des Einzelbildes
                        ms += im.info.get("duration") or 0
                    props["frames"] = frames
                    if ms > 0:
                        props["duration"] = round(ms / 1000, 2)
                        props["fps"] = round(frames * 1000 / ms, 1)
    except Exception as e:   # Datei nicht lesbar: Datei-Angaben reichen
        props["error"] = str(e)[:200]
    # Zusatzformate: gleicher Name mit anderer Endung, dazu die Emoji-Fassung (_emoji) bzw. ihr Ausgangsbild
    stem = os.path.splitext(p)[0]
    bases = {stem, re.sub(r"_emoji$", "", stem), re.sub(r"_emoji$", "", stem) + "_emoji"}
    others = sorted({b + e for b in bases for e in SIBLING_EXTS if os.path.isfile(b + e)} - {p},
                    key=lambda x: os.path.basename(x).lower())
    props["siblings"] = [{"file": os.path.basename(x), "size": os.path.getsize(x)} for x in others
                         if os.path.normcase(x) != os.path.normcase(p)]
    return props


def _webm_props(p):
    """Breite, Hoehe, Bilder/s und Dauer aus dem Kopf einer WEBM-Datei (EBML, ohne Zusatzpaket)."""
    with open(p, "rb") as f:
        data = f.read(1 << 20)   # Kopf und erste Bloecke reichen

    def vint(i, keep_marker):
        b = data[i]
        n = 1
        while n <= 8 and not b & (0x80 >> (n - 1)):
            n += 1
        v = b if keep_marker else b & (0xFF >> n)
        for k in range(1, n):
            v = (v << 8) | data[i + k]
        return v, n

    out, scale, duration = {}, 1_000_000, None
    containers = {0x18538067, 0x1549A966, 0x1654AE6B, 0xAE, 0xE0}   # Segment, Info, Tracks, TrackEntry, Video
    i, end = 0, len(data)
    while i < end - 2:
        eid, n = vint(i, True)
        size, m = vint(i + n, False)
        i += n + m
        if eid in containers:
            continue   # hinein (Groesse unbekannt bei Live-Aufnahmen: egal)
        val = data[i:i + size]
        if eid == 0xB0:
            out["width"] = int.from_bytes(val, "big")
        elif eid == 0xBA:
            out["height"] = int.from_bytes(val, "big")
        elif eid == 0x53C0:   # AlphaMode: 1 = mit Transparenz (VP9-Sticker)
            out["alpha"] = int.from_bytes(val, "big") == 1
        elif eid == 0x2AD7B1:
            scale = int.from_bytes(val, "big")
        elif eid == 0x4489 and size in (4, 8):
            import struct
            duration = struct.unpack(">f" if size == 4 else ">d", val)[0]
        elif eid == 0x23E383 and size:   # Dauer eines Bildes in ns
            out["fps"] = round(1e9 / int.from_bytes(val, "big"), 1)
        elif eid == 0x1F43B675:   # erster Cluster: Kopf zu Ende
            break
        i += size
    if duration:
        out["duration"] = round(duration * scale / 1e9, 2)
        if out.get("fps"):
            out["frames"] = round(out["duration"] * out["fps"])
    return out


def _tokens(text):
    return [t.strip() for t in text.split(",") if t.strip()]


def _recipe_fixed_tokens(r):
    """Feste Tags aus den Workflows eines Rezepts: Texte mit %PROMPT% bzw. %NEGATIVE% ohne die Platzhalter."""
    fixed = {"prompt": set(), "negative": set()}
    files = {r.get("workflow", "workflow.json"), *[t for t in (r.get("workflow_when") or {}).values() if not t.startswith("!")]}
    for fname in files:
        wf = _load_json(os.path.join(r["_folder"], fname)) or {}
        for node in wf.values():
            for val in (node.get("inputs", {}) if isinstance(node, dict) else {}).values():
                if not isinstance(val, str):
                    continue
                for ph, out in (("%PROMPT%", "prompt"), ("%NEGATIVE%", "negative")):
                    if ph in val:
                        fixed[out].update(t.lower() for t in _tokens(val) if "%" not in t)
    for tags, _ in CROPS.values():
        fixed["prompt"].update(t.lower() for t in _tokens(tags))
    for tag, _ in BACKGROUNDS.values():
        fixed["prompt"].add(tag)
    return fixed


def list_images(limit=3000):
    """Fertige Bilder im Bilder-Ordner, neueste zuerst (ohne versteckte Ordner wie .thumbs und ohne alte Uploads)."""
    root = os.path.abspath(OUTPUT_DIR)
    found = []
    for folder, dirs, files in os.walk(root):
        dirs[:] = [d for d in dirs if not d.startswith(".") and not (folder == root and d == OLD_UPLOAD_DIR)]
        for f in files:
            if f.lower().endswith(IMAGE_TYPES):
                p = os.path.join(folder, f)
                try:
                    st = os.stat(p)
                except OSError:
                    continue
                found.append((st.st_mtime, os.path.relpath(p, root).replace(os.sep, "/"), st.st_size))
    found.sort(reverse=True)
    return [{"path": r, "size": s, "modified": int(m)} for m, r, s in found[:limit]]


def image_thumb(p, size=320):
    """Vorschaubild (JPEG) fuer den Bilder-Reiter des Chats; zwischengespeichert in .thumbs."""
    import hashlib
    from PIL import Image, ImageOps
    st = os.stat(p)
    key = hashlib.sha1(f"{p}|{st.st_mtime_ns}|{st.st_size}|{size}".encode("utf-8")).hexdigest()
    cache = os.path.join(os.path.realpath(OUTPUT_DIR), THUMB_DIR, key + ".jpg")
    if os.path.isfile(cache):
        with open(cache, "rb") as f:
            return f.read()
    source = p
    if p.lower().endswith(".webm"):   # erstes Bild per ffmpeg; libvpx-vp9 liest die Transparenz mit
        import io as _io
        import subprocess
        if HERE not in sys.path:
            sys.path.insert(0, HERE)
        import animation_export as ae
        ff = ae.find_ffmpeg(_path(S.get("ffmpeg"), r"..\Tools\ffmpeg\bin\ffmpeg.exe"))
        if not ff:
            raise RuntimeError("ffmpeg fehlt")
        out = subprocess.run([ff, "-loglevel", "error", "-c:v", "libvpx-vp9", "-i", p, "-frames:v", "1", "-f", "image2pipe",
                              "-c:v", "png", "-"], check=True, capture_output=True,
                             creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        source = _io.BytesIO(out.stdout)
    with Image.open(source) as im:
        im = ImageOps.exif_transpose(im)
        im.thumbnail((size, size))
        if im.mode in ("RGBA", "LA", "P"):
            im = im.convert("RGBA")
            back = Image.new("RGB", im.size, (40, 37, 48))
            back.paste(im, mask=im.split()[-1])
            im = back
        else:
            im = im.convert("RGB")
        os.makedirs(os.path.dirname(cache), exist_ok=True)
        im.save(cache, "JPEG", quality=82)
    with open(cache, "rb") as f:
        return f.read()


SIBLING_EXTS = (".png", ".jpg", ".jpeg", ".webp", ".gif", ".ico", ".webm", ".mp4")


def move_to_trash(p):
    """In den Papierkorb: Windows ueber die Shell, Linux mit 'gio trash'."""
    if os.name == "nt":
        import ctypes
        from ctypes import wintypes

        class SHFILEOPSTRUCTW(ctypes.Structure):
            _fields_ = [("hwnd", wintypes.HWND), ("wFunc", wintypes.UINT), ("pFrom", wintypes.LPCWSTR),
                        ("pTo", wintypes.LPCWSTR), ("fFlags", ctypes.c_ushort), ("fAnyOperationsAborted", wintypes.BOOL),
                        ("hNameMappings", ctypes.c_void_p), ("lpszProgressTitle", wintypes.LPCWSTR)]
        # FO_DELETE; FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI; pFrom endet mit zwei Nullzeichen
        op = SHFILEOPSTRUCTW(None, 3, p + "\0", None, 0x0040 | 0x0010 | 0x0004 | 0x0400, False, None, None)
        r = ctypes.windll.shell32.SHFileOperationW(ctypes.byref(op))
        if r != 0 or op.fAnyOperationsAborted or os.path.exists(p):
            raise OSError(f"Papierkorb: Fehler {r}")
    else:
        import subprocess
        subprocess.run(["gio", "trash", p], check=True, capture_output=True)


def http_service(host, port):
    import hmac
    import mimetypes
    import shutil
    from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

    mimetypes.add_type("image/webp", ".webp")
    mimetypes.add_type("video/webm", ".webm")
    if not MCP_KEY and host not in ("127.0.0.1", "localhost"):
        warn("Kein API-Key (LLAMA_SWAP_KEY) gefunden - ohne Key nur auf diesem PC erreichbar (127.0.0.1).")
        host = "127.0.0.1"

    def key_ok(headers):
        if not MCP_KEY:
            return True
        kind, _, value = (headers.get("Authorization") or "").strip().partition(" ")
        if kind.lower() == "bearer":
            k = value.strip()
        elif kind.lower() == "basic":   # Browser-Anmeldung: Benutzer egal, Passwort = Key
            try:
                k = base64.b64decode(value.strip()).decode("utf-8", "replace").partition(":")[2]
            except ValueError:
                return False
        else:
            return False
        return hmac.compare_digest(k.encode("utf-8"), MCP_KEY.encode("utf-8"))

    class Handler(BaseHTTPRequestHandler):
        server_version = "comfy-mcp/" + SERVER_INFO["version"]

        def log_request(self, code="-", size="-"):
            # Jede Anfrage nur als Info (Puffer). Sofort geschrieben: Serverfehler (5xx) und abgelehnter Key (401/403).
            # 404 bleibt Info: z. B. Figuren ohne Bild fragt der Chat bei jedem Öffnen ab.
            if self.path.startswith("/health"):
                return
            try:
                c = int(code)
            except (TypeError, ValueError):
                c = 0
            (warn if c >= 500 or c in (401, 403) else log)(self.address_string(), f'"{self.requestline}" {code}')

        def log_message(self, fmt, *a):   # nur noch von log_error (send_error, Zeitüberschreitung …)
            warn(self.address_string(), fmt % a)

        def _send(self, code, data=b"", content_type="application/json; charset=utf-8", extra=None):
            self.send_response(code)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(data)))
            for k, v in (extra or {}).items():
                self.send_header(k, v)
            self.end_headers()
            if data:
                self.wfile.write(data)

        def _json(self, code, obj, extra=None):
            self._send(code, json.dumps(obj, ensure_ascii=False).encode("utf-8"), extra=extra)

        def _card_image(self, p, level):
            """Kartenbild als JPEG (320 px); X-Nsfw-Level wie bei Civitai (1 jugendfrei … 8+ explizit)."""
            if not p:
                return self._json(404, {"error": "Kein Bild (reference.png fehlt, kein Civitai-Link oder Civitai nicht erreichbar)"})
            try:
                return self._send(200, image_thumb(p), "image/jpeg", extra={"X-Nsfw-Level": str(level or 1)})
            except Exception as e:
                return self._json(415, {"error": f"Keine Vorschau: {e}"})

        def _deny(self, browser=False):
            kind = 'Basic realm="Local AI Bild-MCP", charset="UTF-8"' if browser else "Bearer"
            self._json(401, {"error": "API-Key fehlt oder ist falsch"}, {"WWW-Authenticate": kind})

        def _base_url(self):
            return "http://" + (self.headers.get("Host") or f"127.0.0.1:{port}")

        def _origin_ok(self):
            # Schutz gegen fremde Webseiten (DNS-Rebinding): nur ohne Origin oder vom eigenen Rechner/Host
            o = self.headers.get("Origin")
            if not o:
                return True
            h = (urllib.parse.urlparse(o).hostname or "").lower()
            own = (urllib.parse.urlparse("http://" + (self.headers.get("Host") or "")).hostname or "").lower()
            return h in ("127.0.0.1", "localhost", "::1") or (h and h == own)

        def do_GET(self):
            path = urllib.parse.urlparse(self.path).path
            if path == "/health":
                return self._json(200, {"ok": True, "name": SERVER_INFO["name"], "version": SERVER_INFO["version"],
                                        "key": bool(MCP_KEY)})
            if path == "/mcp":   # keine vom Server angestossenen Nachrichten
                return self._send(405, extra={"Allow": "POST"})
            if path in ("/images", "/images/"):   # Liste fuer den Bilder-Reiter des Chats
                if not key_ok(self.headers):
                    return self._deny()
                return self._json(200, {"images": list_images()})
            if path.startswith("/images/"):
                if not key_ok(self.headers):
                    return self._deny(browser=True)
                return self._file(urllib.parse.unquote(path[len("/images/"):]))
            if path.startswith("/image-info/"):   # Prompt, Seed, Rezept eines fertigen Bildes (aus dem PNG)
                if not key_ok(self.headers):
                    return self._deny()
                info = image_info(urllib.parse.unquote(path[len("/image-info/"):]))
                return self._json(200, info) if info else self._json(404, {"error": "Bild nicht gefunden"})
            if path.startswith("/image-props/"):   # Eigenschaften der Datei (Format, Aufloesung, Groesse, Animation …)
                if not key_ok(self.headers):
                    return self._deny()
                props = image_props(urllib.parse.unquote(path[len("/image-props/"):]))
                return self._json(200, props) if props else self._json(404, {"error": "Bild nicht gefunden"})
            if path in ("/cards", "/cards/"):   # private Zusatzkarten (cards.local.json, z. B. NSFW) fuer den Chat
                if not key_ok(self.headers):
                    return self._deny()
                return self._json(200, {"categories": local_cards()})
            if path in ("/characters", "/characters/"):   # Figuren als Karten im Bilder-Reiter des Chats
                if not key_ok(self.headers):
                    return self._deny()
                return self._json(200, {"characters": character_cards(),   # dazu: Rezept -> Modellfamilie (Figuren je Modell)
                                        "recipe_families": {n: family(r) for n, r in load_recipes().items()}})
            if path.startswith("/characters/") and path.endswith("/image"):
                if not key_ok(self.headers):
                    return self._deny()
                p, level = character_image(urllib.parse.unquote(path[len("/characters/"):-len("/image")]))
                return self._card_image(p, level)
            if path in ("/extras", "/extras/"):   # Extras (Zusatz-LoRAs) als Karten im Bilder-Reiter des Chats
                if not key_ok(self.headers):
                    return self._deny()
                return self._json(200, {"extras": extra_cards()})
            if path.startswith("/extras/") and path.endswith("/image"):
                if not key_ok(self.headers):
                    return self._deny()
                p, level = extra_image(urllib.parse.unquote(path[len("/extras/"):-len("/image")]))
                return self._card_image(p, level)
            if path.startswith("/thumbs/"):
                if not key_ok(self.headers):
                    return self._deny()
                p = image_path(urllib.parse.unquote(path[len("/thumbs/"):]))
                if not p:
                    return self._json(404, {"error": "Datei nicht gefunden"})
                try:
                    return self._send(200, image_thumb(p), "image/jpeg")
                except Exception as e:
                    return self._json(415, {"error": f"Keine Vorschau: {e}"})
            self._json(404, {"error": "Unbekannte Adresse. Moeglich: POST /mcp, POST /upload, GET /images/..., GET /image-info/..., GET /image-props/..., GET /characters, GET /extras, GET /cards"})

        def do_DELETE(self):
            self._send(405, extra={"Allow": "POST"})

        def _file(self, rel):
            root = os.path.realpath(OUTPUT_DIR)
            p = os.path.realpath(os.path.join(root, rel.replace("/", os.sep)))
            try:
                inside = os.path.commonpath([root, p]) == root
            except ValueError:   # anderes Laufwerk
                inside = False
            if not inside or not os.path.isfile(p):
                return self._json(404, {"error": "Datei nicht gefunden"})
            content_type = mimetypes.guess_type(p)[0] or "application/octet-stream"
            self.send_response(200)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(os.path.getsize(p)))
            self.send_header("Content-Disposition",
                             "inline; filename*=UTF-8''" + urllib.parse.quote(os.path.basename(p)))
            self.end_headers()
            with open(p, "rb") as f:
                shutil.copyfileobj(f, self.wfile)

        def do_POST(self):
            parts = urllib.parse.urlparse(self.path)
            if parts.path not in ("/mcp", "/upload", "/frames", "/images/delete"):
                return self._json(404, {"error": "Unbekannte Adresse"})
            if not self._origin_ok():
                return self._json(403, {"error": "Fremde Herkunft (Origin) abgelehnt"})
            if not key_ok(self.headers):
                return self._deny()
            length = int(self.headers.get("Content-Length") or 0)
            if length > MAX_UPLOAD * 2:
                return self._json(413, {"error": "Anfrage zu gross"})
            body = self.rfile.read(length) if length else b""
            if parts.path == "/upload":
                return self._upload(body, parts.query)
            if parts.path == "/frames":   # Chat: Animation in Einzelbilder zerlegen (fuer Modelle ohne Video)
                q = urllib.parse.parse_qs(parts.query)
                name = (q.get("name") or ["animation"])[0]
                try:
                    result = split_frames(body, name, int((q.get("count") or ["12"])[0]))
                except Exception as e:
                    warn("Einzelbilder:", name, e)
                    return self._json(400, {"error": str(e)})
                log("zerlegt:", name, f"{len(result['frames'])} Bilder")
                return self._json(200, result)
            if parts.path == "/images/delete":   # Bilder-Reiter des Chats: in den Papierkorb
                try:
                    req = json.loads(body.decode("utf-8"))
                    p = image_path(str(req.get("path") or ""))
                    if not p:
                        return self._json(404, {"error": "Datei nicht gefunden"})
                    # siblings: auch die Zusatzformate desselben Bildes (gleicher Name, z. B. .webp, .ico)
                    stem = os.path.splitext(p)[0]
                    others = [stem + e for e in SIBLING_EXTS if req.get("siblings") and os.path.isfile(stem + e)
                              and os.path.normcase(stem + e) != os.path.normcase(p)]
                    for x in [p] + others:
                        move_to_trash(x)
                    return self._json(200, {"ok": True, "deleted": 1 + len(others)})
                except Exception as e:
                    return self._json(500, {"error": str(e)})
            try:
                msg = json.loads(body.decode("utf-8"))
            except ValueError:
                return self._json(400, {"jsonrpc": "2.0", "id": None,
                                        "error": {"code": -32700, "message": "Parse error"}})
            if isinstance(msg, list):   # mehrere Nachrichten auf einmal
                entries = [a for a in (self._respond(m) for m in msg) if a]
                return self._json(200, entries) if entries else self._send(202)
            if not isinstance(msg, dict) or "id" not in msg or "method" not in msg:
                return self._send(202)   # Benachrichtigung (z. B. notifications/initialized)
            if msg.get("method") == "tools/call" and "text/event-stream" in (self.headers.get("Accept") or ""):
                return self._stream(msg)
            self._json(200, self._respond(msg))

        def _respond(self, msg, job=None):
            if msg.get("method") == "tools/call":
                with job_scope(job or Job()):   # Plan fuer die Fortschrittsanzeige (Teil x/N)
                    a = respond(msg)
            else:
                a = respond(msg)
            if a and "result" in a and msg.get("method") == "tools/call":
                try:
                    download_links(a["result"], self._base_url())
                except Exception as e:
                    warn("Download-Links:", e)
            return a

        def _sse(self, obj):
            self.wfile.write(("event: message\ndata: " + json.dumps(obj, ensure_ascii=False) + "\n\n").encode("utf-8"))
            self.wfile.flush()

        def _stream(self, msg):
            """Bildauftrag als Event-Stream: alle 15 s ein Lebenszeichen, damit die Verbindung nicht abreisst."""
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Cache-Control", "no-cache")
            self.end_headers()
            result, job = {}, Job()
            t = threading.Thread(target=lambda: result.setdefault("a", self._respond(msg, job)), daemon=True)
            t.start()
            token = ((msg.get("params") or {}).get("_meta") or {}).get("progressToken")
            start, n, last, sent = time.time(), 0, None, 0.0
            while True:
                t.join(2)
                if not t.is_alive():
                    break
                try:
                    if token is not None:
                        # ComfyUI-Fortschritt vom Local AI Manager (Schritt x/y, Teil, Warteschlange) mitschicken
                        f = _comfy_progress()
                        if f and f.get("job") != job.id:   # Teil x/N nur fuer diesen Auftrag, nicht fuer einen anderen
                            f = dict(f, part=0, parts=0, done=0, tile=0, tiles=0)
                        sec = int(time.time() - start)
                        state_now = tuple(f.get(k) for k in PROGRESS_KEYS) if f else None
                        if state_now != last or time.time() - sent >= 15:
                            n += 1
                            params = {"progressToken": token, "progress": n, "message": _progress_text(f, sec), "seconds": sec}
                            if f:
                                params.update({k: f.get(k) for k in PROGRESS_KEYS})
                            self._sse({"jsonrpc": "2.0", "method": "notifications/progress", "params": params})
                            last, sent = state_now, time.time()
                    elif time.time() - sent >= 15:
                        self.wfile.write(b": laeuft\n\n")
                        self.wfile.flush()
                        sent = time.time()
                except OSError:
                    warn("Verbindung abgebrochen - der Auftrag laeuft trotzdem zu Ende")
                    t.join()
                    return
            a = result.get("a") or {"jsonrpc": "2.0", "id": msg["id"],
                                 "error": {"code": -32603, "message": "Keine Antwort erzeugt"}}
            try:
                self._sse(a)
            except OSError:
                warn("Ergebnis nicht zugestellt (Verbindung weg)")

        def _upload(self, body, query):
            content_type = self.headers.get("Content-Type") or ""
            name = (urllib.parse.parse_qs(query).get("name") or [self.headers.get("X-Filename") or "image.png"])[0]
            data = body
            if content_type.lower().startswith("multipart/form-data"):
                from email import policy
                from email.parser import BytesParser
                part_msg = BytesParser(policy=policy.HTTP).parsebytes(
                    b"Content-Type: " + content_type.encode("latin-1") + b"\r\n\r\n" + body)
                data = None
                for part in (part_msg.iter_parts() if part_msg.is_multipart() else []):
                    if part.get_filename() or part.get_content_type().startswith("image/"):
                        data = part.get_payload(decode=True)
                        name = part.get_filename() or name
                        break
                if data is None:
                    return self._json(400, {"error": "Kein Bild im Formular (Feld mit Datei fehlt)"})
            try:
                filename = save_upload(data, name)
            except RuntimeError as e:
                return self._json(400, {"error": str(e)})
            log("hochgeladen:", filename, f"{len(data) // 1024} KB")
            self._json(200, {"image": "upload:" + filename, "size": len(data),
                             "hint": "Beim Bild-Werkzeug als Parameter image angeben."})

    class Server(ThreadingHTTPServer):
        daemon_threads = True
        allow_reuse_address = False   # Windows: sonst koennten zwei Dienste denselben Port belegen

        def handle_error(self, request, client_address):   # unerwarteter Fehler in einer Anfrage: Vorgeschichte + Traceback
            with _log_lock:
                _log_flush()
            print("[comfy-mcp]", time.strftime('%H:%M:%S'), "FEHLER bei der Anfrage von", client_address[0], file=sys.stderr)
            super().handle_error(request, client_address)

    try:
        srv = Server((host, port), Handler)
    except OSError as e:
        error(f"Port {port} nicht verfuegbar ({e}). Laeuft der Dienst schon?")
        sys.exit(2)
    log(f"HTTP bereit: http://{host}:{port}/mcp  key={'ja' if MCP_KEY else 'nein'} route={ROUTE} comfy={COMFY} "
        f"recipes={RECIPE_DIR}")
    with _jobs_lock:
        _write_jobs()   # Plan vom letzten Lauf (abgebrochen) leeren
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass


def main():
    a = sys.argv[1:]
    if "--catalog" in a:   # fuer den Local AI Manager (Fenster "Bilder & Rezepte")
        sys.stdout.buffer.write(json.dumps(catalog(), ensure_ascii=False).encode("utf-8"))
        return
    _export_workflows_later()   # Rezepte als Workflows fuer die Oberflaeche von ComfyUI
    for clean in (cleanup_stale_inputs, cleanup_stale_uploads):   # Reste frueherer Laeufe
        try:
            clean()
        except Exception as e:
            warn("Aufraeumen beim Start:", e)
    if "--http" in a:
        def value(name, default):
            return a[a.index(name) + 1] if name in a and a.index(name) + 1 < len(a) else default
        return http_service(value("--host", "0.0.0.0"), int(value("--port", HTTP_PORT)))
    stdio_service()


if HERE not in sys.path:   # Python laeuft mit -I, daher Pfad selbst eintragen
    sys.path.insert(0, HERE)
import recipe_api   # noqa: E402  Schnittstelle fuer eigenstaendige Rezepte (recipes/<name>/recipe.py)
recipe_api.bind(sys.modules[__name__])

if __name__ == "__main__":
    main()
