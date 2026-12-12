"""
png_parameters.py - Erzeugungsdaten als Text-Eintrag "parameters" in PNG-Dateien schreiben.

"parameters" ist das Format von AUTOMATIC1111/Forge: Prompt, "Negative prompt: ...", dann eine Zeile
"Steps: 28, Sampler: ..., Seed: ..., Model: ...". Viele Programme lesen es (Forge, Civitai, Bildbetrachter, ExifTool),
der Local AI Chat gibt es der KI mit, wenn das Bild angehaengt ist.

Quelle sind die Eintraege, die schon in der PNG stehen: "lokalki" (Eingaben des Bild-MCP) und "prompt" (Workflow, den
ComfyUI mitschreibt). Die Bildpunkte bleiben unberuehrt: der Eintrag kommt als eigener Block vor das Dateiende, das
Aenderungsdatum bleibt (die Galerien sortieren danach). Reines Python, ohne Pillow.

  Im Bild-MCP:  add_parameters(pfad)  fuer jedes neue Bild
  Als Skript:   python -I png_parameters.py [Ordner oder Datei ...]
                ohne Angabe: Bilder-Ordner des Bild-MCP und die Bilder des Local AI Chat
                (ohne hochgeladene Bilder, Vorschaubilder und Anhaenge)
                Bilder, die schon "parameters" haben, bleiben wie sie sind.
"""
import json
import os
import struct
import sys
import tempfile
import zlib

HERE = os.path.dirname(os.path.abspath(__file__))
SIGNATURE = b"\x89PNG\r\n\x1a\n"
GENERATOR = "Local AI"

SAMPLERS = ("KSampler", "KSamplerAdvanced", "SamplerCustom", "SamplerCustomAdvanced")
LATENTS = ("EmptyLatentImage", "EmptySD3LatentImage", "EmptyFlux2LatentImage", "EmptyHunyuanLatentVideo")
MODEL_INPUTS = {"CheckpointLoaderSimple": "ckpt_name", "UNETLoader": "unet_name"}
LORA_NODES = ("LoraLoader", "LoraLoaderModelOnly", "CreateHookLoraModelOnly")


# ---------------------------------------------------------------- PNG lesen und schreiben

def _chunks(data):
    """(Typ, Inhalt, Anfang, Ende) je Block; Anfang/Ende samt Laenge und Pruefsumme."""
    i = 8
    while i + 12 <= len(data):
        n = struct.unpack(">I", data[i:i + 4])[0]
        kind = data[i + 4:i + 8]
        if i + 12 + n > len(data):
            return
        yield kind, data[i + 8:i + 8 + n], i, i + 12 + n
        if kind == b"IEND":
            return
        i += 12 + n


def read_text(data):
    """Text-Eintraege (tEXt, zTXt, iTXt) einer PNG als dict; der erste Eintrag eines Namens zaehlt."""
    out = {}
    if not data.startswith(SIGNATURE):
        return out
    for kind, body, _, _ in _chunks(data):
        if kind not in (b"tEXt", b"zTXt", b"iTXt") or b"\0" not in body:
            continue
        key, rest = body.split(b"\0", 1)
        try:
            if kind == b"tEXt":
                value = rest.decode("latin-1")
            elif kind == b"zTXt":
                value = zlib.decompress(rest[1:]).decode("latin-1")
            else:   # iTXt: Flag, Methode, Sprache\0, uebersetztes Stichwort\0, Text
                flag, rest = rest[0], rest[2:]
                rest = rest.split(b"\0", 2)[2]
                value = (zlib.decompress(rest) if flag == 1 else rest).decode("utf-8")
        except (zlib.error, UnicodeDecodeError, IndexError):
            continue
        out.setdefault(key.decode("latin-1"), value)
    return out


def _text_chunk(key, value):
    """tEXt, wenn der Text in Latin-1 passt, sonst iTXt (UTF-8, unkomprimiert)."""
    try:
        kind, body = b"tEXt", key.encode("latin-1") + b"\0" + value.encode("latin-1")
    except UnicodeEncodeError:
        kind, body = b"iTXt", key.encode("latin-1") + b"\0\0\0\0\0" + value.encode("utf-8")
    return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body) & 0xFFFFFFFF)


def _size(data):
    """Bildgroesse aus dem IHDR-Block."""
    return struct.unpack(">II", data[16:24]) if len(data) >= 24 and data[12:16] == b"IHDR" else (0, 0)


# ---------------------------------------------------------------- Angaben aus lokalki und Workflow

def _stem(name):
    return os.path.splitext(os.path.basename(str(name).replace("\\", "/")))[0]


def _value(v):
    """Wert fuer die Zeile "Steps: ..., Sampler: ...": mit Komma, Doppelpunkt oder Anfuehrungszeichen in Anfuehrungszeichen."""
    v = str(v).replace("\n", " ").strip()
    return json.dumps(v, ensure_ascii=False) if any(c in v for c in ',:"') else v


def _number(v):
    return int(v) if isinstance(v, float) and v.is_integer() else v


def _workflow(text):
    try:
        wf = json.loads(text.get("prompt") or "null")
    except ValueError:
        return {}
    return {str(k): n for k, n in wf.items() if isinstance(n, dict)} if isinstance(wf, dict) else {}


def _node(nodes, ref):
    return nodes.get(str(ref[0])) if isinstance(ref, list) and ref else None


def _sampler_name(nodes, ref):
    """Sampler hinter einem Verweis (KSamplerSelect, auch durch Detail Daemon hindurch)."""
    for _ in range(5):
        n = _node(nodes, ref)
        if not n:
            return None
        if "sampler_name" in n.get("inputs", {}):
            return n["inputs"]["sampler_name"]
        ref = n.get("inputs", {}).get("sampler")
    return None


def _sampler_info(nodes, n):
    """Schritte, Sampler, Scheduler, CFG, Seed, Entrauschen eines Sampler-Knotens."""
    i = n.get("inputs", {})
    if n.get("class_type") in ("KSampler", "KSamplerAdvanced"):
        return {"steps": i.get("steps"), "sampler": i.get("sampler_name"), "scheduler": i.get("scheduler"),
                "cfg": i.get("cfg"), "seed": i.get("seed", i.get("noise_seed")), "denoise": i.get("denoise", 1.0)}
    sigmas = _node(nodes, i.get("sigmas")) or {}
    s = sigmas.get("inputs", {})
    info = {"steps": s.get("steps"), "scheduler": s.get("scheduler"), "denoise": s.get("denoise", 1.0),
            "sampler": _sampler_name(nodes, i.get("sampler")), "cfg": i.get("cfg"), "seed": i.get("noise_seed")}
    if n.get("class_type") == "SamplerCustomAdvanced":
        info["seed"] = ((_node(nodes, i.get("noise")) or {}).get("inputs") or {}).get("noise_seed")
        info["cfg"] = ((_node(nodes, i.get("guider")) or {}).get("inputs") or {}).get("cfg")
    return info


def _first_text(nodes, ref, key):
    """Text des CLIPTextEncode hinter positive/negative (auch durch ControlNet und Bereiche hindurch)."""
    for _ in range(10):
        n = _node(nodes, ref)
        if not n:
            return None
        i = n.get("inputs", {})
        if isinstance(i.get("text"), str):
            return i["text"]
        ref = i.get(key) or i.get("conditioning") or i.get("conditioning_1")
    return None


def parameters_text(text, image_size=(0, 0)):
    """Eintrag "parameters" aus den Text-Eintraegen einer PNG; None, wenn sie keine Erzeugungsdaten haben."""
    try:
        meta = json.loads(text.get("lokalki") or "null")
    except ValueError:
        meta = None
    meta = meta if isinstance(meta, dict) else {}
    nodes = _workflow(text)
    if not meta and not nodes:
        return None

    samplers = [n for n in nodes.values() if n.get("class_type") in SAMPLERS]
    infos = [(_sampler_info(nodes, n), n) for n in samplers]
    infos.sort(key=lambda x: -(x[0].get("denoise") if isinstance(x[0].get("denoise"), (int, float)) else 1.0))
    main, main_node = infos[0] if infos else ({}, {})
    hires = next((x for x, _ in infos[1:] if isinstance(x.get("denoise"), (int, float)) and x["denoise"] < 1), None)

    prompt = meta.get("full_prompt") or meta.get("prompt")
    negative = meta.get("full_negative") or meta.get("negative")
    if main_node and prompt is None:
        prompt = _first_text(nodes, main_node.get("inputs", {}).get("positive")
                             or ((_node(nodes, main_node.get("inputs", {}).get("guider")) or {}).get("inputs") or {}).get("positive"),
                             "positive")
    if main_node and negative is None:
        negative = _first_text(nodes, main_node.get("inputs", {}).get("negative"), "negative")

    latent = next((n["inputs"] for n in nodes.values() if n.get("class_type") in LATENTS), {})
    width, height = latent.get("width") or meta.get("width"), latent.get("height") or meta.get("height")
    if not (isinstance(width, int) and isinstance(height, int)):
        width, height = image_size
    models = [_stem(n["inputs"][MODEL_INPUTS[n["class_type"]]]) for n in nodes.values()
              if n.get("class_type") in MODEL_INPUTS and n.get("inputs", {}).get(MODEL_INPUTS[n["class_type"]])]
    loras = [f"{_stem(n['inputs']['lora_name'])}: {_number(n['inputs'].get('strength_model', 1))}"
             for n in nodes.values() if n.get("class_type") in LORA_NODES and n.get("inputs", {}).get("lora_name")]
    upscale = next((n["inputs"].get("scale_by") for n in nodes.values() if n.get("class_type") == "ImageScaleBy"), None)

    fields = [("Steps", main.get("steps")), ("Sampler", main.get("sampler")), ("Schedule type", main.get("scheduler")),
              ("CFG scale", _number(main.get("cfg")) if main.get("cfg") is not None else None),
              ("Seed", meta.get("seed", main.get("seed"))),
              ("Size", f"{width}x{height}" if width and height else None),
              ("Model", ", ".join(dict.fromkeys(models)) or None)]
    if hires:
        fields += [("Denoising strength", _number(hires.get("denoise"))), ("Hires upscale", _number(upscale)),
                   ("Hires steps", hires.get("steps")), ("Hires sampler", hires.get("sampler"))]
    fields += [("LoRAs", ", ".join(loras) or None), ("Recipe", meta.get("recipe")), ("Tool", meta.get("tool")),
               ("Character", meta.get("character")), ("Outfit", meta.get("outfit")), ("Style", meta.get("style")),
               ("Format", meta.get("format")),
               ("Faces fixed", meta.get("faces_fixed")), ("Hands fixed", meta.get("hands_fixed")),
               ("Refined", ", ".join(map(str, meta["refined"])) if isinstance(meta.get("refined"), list) else None),
               ("Version", GENERATOR)]
    line = ", ".join(f"{k}: {_value(v)}" for k, v in fields if v not in (None, "", []))

    parts = [str(prompt or "").strip()]
    regions = meta.get("full_regions")
    if isinstance(regions, list) and regions:   # Bereiche je Figur: an den Prompt, wie BREAK bei A1111
        parts += ["BREAK " + str(r).strip() for r in regions if str(r).strip()]
    if negative:
        parts.append("Negative prompt: " + str(negative).strip())
    parts.append(line)
    return "\n".join(p for p in parts if p)


def add_parameters(path, force=False):
    """Eintrag "parameters" in eine PNG schreiben. Rueckgabe: "added", "exists", "nodata" oder "notpng"."""
    with open(path, "rb") as f:
        data = f.read()
    if not data.startswith(SIGNATURE):
        return "notpng"
    text = read_text(data)
    if "parameters" in text and not force:
        return "exists"
    value = parameters_text(text, _size(data))
    if not value:
        return "nodata"
    if "parameters" in text:   # force: alten Eintrag entfernen
        parts, last = [], 0
        for kind, body, start, end in _chunks(data):
            if kind in (b"tEXt", b"iTXt", b"zTXt") and body.split(b"\0", 1)[0] == b"parameters":
                parts.append(data[last:start])
                last = end
        data = b"".join(parts) + data[last:]
    iend = next((start for kind, _, start, _ in _chunks(data) if kind == b"IEND"), None)
    if iend is None:
        return "notpng"
    new = data[:iend] + _text_chunk("parameters", value) + data[iend:]
    stat = os.stat(path)
    fd, temp = tempfile.mkstemp(dir=os.path.dirname(os.path.abspath(path)), suffix=".tmp")
    try:
        with os.fdopen(fd, "wb") as f:
            f.write(new)
        os.utime(temp, ns=(stat.st_atime_ns, stat.st_mtime_ns))
        os.replace(temp, path)
    except BaseException:
        if os.path.exists(temp):
            os.remove(temp)
        raise
    return "added"


# ---------------------------------------------------------------- Skript: vorhandene Bilder nachruesten

def _german():
    lang = os.environ.get("LANG") or os.environ.get("LC_ALL") or ""
    if sys.platform == "win32":
        try:
            import ctypes
            return ctypes.windll.kernel32.GetUserDefaultUILanguage() & 0x3FF == 0x07
        except (AttributeError, OSError):
            pass
    return lang.lower().startswith("de")


TEXTS = {
    True: {"folder": "Ordner: {0}", "missing": "Nicht gefunden: {0}", "error": "Fehler bei {0}: {1}",
           "done": "Fertig: {0} ergaenzt, {1} hatten den Eintrag schon, {2} ohne Erzeugungsdaten, {3} Fehler."},
    False: {"folder": "Folder: {0}", "missing": "Not found: {0}", "error": "Error in {0}: {1}",
            "done": "Done: {0} added, {1} already had the entry, {2} without generation data, {3} errors."},
}


def _default_folders():
    """Bilder-Ordner des Bild-MCP (settings.json/settings.local.json, folders.images) und die Bilder des Local AI Chat."""
    folder = os.path.join("..", "Data", "Images")
    for name in ("settings.json", "settings.local.json"):
        try:
            with open(os.path.join(HERE, name), encoding="utf-8-sig") as f:
                folder = (json.load(f).get("folders") or {}).get("images") or folder
        except (OSError, ValueError):
            pass
    folder = folder.replace("\\", os.sep).replace("/", os.sep)
    out = [folder if os.path.isabs(folder) else os.path.normpath(os.path.join(HERE, folder))]
    chat = os.path.join(os.environ.get("APPDATA") or os.path.expanduser("~/.config"), "Local_AI", "Chat")
    out += [p for p in (os.path.join(chat, "images"), os.path.join(chat, "chats")) if os.path.isdir(p)]
    return out


# Hochgeladene Bilder, Vorschaubilder und Anhaenge des Nutzers bleiben unberuehrt
SKIP_DIRS = {"_uploads", ".thumbs", "attachments"}


def _pngs(folder):
    for d, dirs, names in os.walk(folder):
        dirs[:] = [x for x in dirs if x not in SKIP_DIRS]
        yield from (os.path.join(d, f) for f in names if f.lower().endswith(".png"))


def main(args):
    for stream in (sys.stdout, sys.stderr):   # Dateinamen mit Sonderzeichen sollen die Ausgabe nicht abbrechen
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(errors="replace")
    t = TEXTS[_german()]
    targets = args or _default_folders()
    counts = {"added": 0, "exists": 0, "nodata": 0, "error": 0}
    for target in targets:
        if os.path.isfile(target):
            files = [target]
        elif os.path.isdir(target):
            print(t["folder"].format(target))
            files = list(_pngs(target))
        else:
            print(t["missing"].format(target))
            continue
        for p in files:
            try:
                result = add_parameters(p)
            except Exception as e:   # eine kaputte Datei haelt den Rest nicht auf
                print(t["error"].format(p, e))
                counts["error"] += 1
                continue
            if result != "notpng":
                counts[result] += 1
    print(t["done"].format(counts["added"], counts["exists"], counts["nodata"], counts["error"]))


if __name__ == "__main__":
    main(sys.argv[1:])
