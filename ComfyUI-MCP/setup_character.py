"""setup_character.py - neue Charakter-LoRA als Figur fuer comfy-mcp einrichten.

LoRA-Datei (.safetensors) auf setup-character.bat ziehen. Das Skript
  1. sucht die Datei per Pruefsumme auf Civitai (Name, Basismodell, Ausloesewoerter),
  2. liest sonst die Angaben aus der Datei selbst (Trainings-Tags),
  3. fragt kurz nach Kurzname, Anzeigename und Ausloesewoertern,
  4. verschiebt die Datei nach ComfyUI\\ComfyUI\\models\\loras\\characters\\<name>-<Familie>.safetensors
  5. und legt comfy-mcp\\characters\\<name>\\character.json an (oder ergaenzt eine vorhandene Figur um diese Familie).
Danach den MCP in VS Code einmal neu starten.
"""
import hashlib
import json
import os
import re
import shutil
import struct
import sys
import urllib.error
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)

FAMILIES = {"anima": "Anima", "illustrious": "Illus", "pony": "Pony"}   # Familie -> Dateiendung


def load_settings():
    def load(p):
        try:
            with open(p, encoding="utf-8-sig") as f:
                return json.load(f)
        except (OSError, ValueError):
            return {}
    s = load(os.path.join(HERE, "settings.json"))
    local = load(os.path.join(HERE, "settings.local.json"))
    for k, v in local.items():
        if isinstance(v, dict) and isinstance(s.get(k), dict):
            s[k].update(v)
        else:
            s[k] = v
    o = s.get("folders", {})
    path = lambda v, d: os.path.normpath(os.path.join(HERE, (v or d).replace("\\", os.sep)))
    return path(o.get("comfyui"), r"..\Tools\ComfyUI\ComfyUI"), path(o.get("characters"), "characters")


def ask(text, default=""):
    t = input(f"  {text}" + (f" [{default}]" if default else "") + ": ").strip()
    return t or default


def ask_yes(text, default=False):
    t = input(f"  {text} ({'J/n' if default else 'j/N'}): ").strip().lower()
    return default if not t else t in ("j", "ja", "y", "yes")


def sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 22), b""):
            h.update(block)
    return h.hexdigest()


def civitai(hash_value):
    url = f"https://civitai.com/api/v1/model-versions/by-hash/{hash_value}"
    try:
        req = urllib.request.Request(url, headers={"User-Agent": "Local_AI_Manager"})
        with urllib.request.urlopen(req, timeout=20) as r:
            return json.loads(r.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        if e.code != 404:
            print(f"  Civitai antwortet mit Fehler {e.code}.")
    except (urllib.error.URLError, OSError, ValueError) as e:
        print(f"  Civitai nicht erreichbar ({e}).")
    return None


def file_metadata(path):
    """Metadaten aus dem safetensors-Kopf (Trainingsprogramme schreiben dort Basismodell und Tags hinein)."""
    try:
        with open(path, "rb") as f:
            n = struct.unpack("<Q", f.read(8))[0]
            if n > 50_000_000:
                return {}
            return json.loads(f.read(n)).get("__metadata__", {}) or {}
    except (OSError, ValueError, struct.error):
        return {}


def guess_family(text):
    t = (text or "").lower()
    if "pony" in t:
        return "pony"
    if "illustrious" in t or "noob" in t:
        return "illustrious"
    if "anima" in t or "cosmos" in t:
        return "anima"
    return None


def top_tags(meta, count=10):
    try:
        freq = json.loads(meta.get("ss_tag_frequency") or "{}")
    except ValueError:
        return []
    totals = {}
    for group in freq.values():
        for tag, n in group.items():
            totals[tag.strip()] = totals.get(tag.strip(), 0) + int(n)
    return [t for t, _ in sorted(totals.items(), key=lambda x: -x[1])[:count]]


def short_name(text):
    t = re.sub(r"\((.*?)\)|\[.*?\]", " ", text or "").lower()
    t = re.sub(r"lora|illustrious|illus|noobai|noob|pony|anima|xl|sdxl|v\d+(\.\d+)*|version", " ", t)
    words = [w for w in re.split(r"[^a-z0-9]+", t) if len(w) > 1]
    return (words[-1] if words else "figur")[:20]


def setup(path, comfy_dir, char_dir):
    print("\n" + "=" * 70)
    print(f"  Datei: {path}")
    print("  Pruefsumme wird berechnet ...")
    info = civitai(sha256(path))
    meta = file_metadata(path)

    model_name, base, trigger, source = "", "", [], ""
    if info:
        m = info.get("model") or {}
        if m.get("poi"):
            print("  Diese LoRA zeigt laut Civitai eine reale Person. Sie wird nicht eingerichtet.")
            return
        if (m.get("type") or "").upper() not in ("", "LORA", "LOCON", "DORA"):
            print(f"  Hinweis: Civitai fuehrt die Datei als {m.get('type')}, nicht als LoRA.")
        model_name = m.get("name") or info.get("name") or ""
        base = info.get("baseModel") or ""
        trigger = [t.strip() for t in info.get("trainedWords") or [] if t.strip()]
        source = f"https://civitai.com/models/{info.get('modelId')}?modelVersionId={info.get('id')}"
        print(f"  Civitai: {model_name}  |  Basis: {base}  |  {source}")
    else:
        print("  Auf Civitai nicht gefunden, nehme die Angaben aus der Datei.")
        model_name = meta.get("ss_output_name") or os.path.splitext(os.path.basename(path))[0]
        base = " ".join(str(meta.get(k, "")) for k in ("ss_sd_model_name", "ss_base_model_version",
                                                         "modelspec.architecture"))
        trigger = top_tags(meta)

    fam = guess_family(base) or guess_family(model_name) or guess_family(os.path.basename(path))
    if not fam:
        print(f"  Basismodell '{base or 'unbekannt'}' passt zu keiner Rezept-Familie.")
        w = ask("Familie waehlen: 1 = anima, 2 = illustrious (auch NoobAI), 3 = pony, leer = abbrechen")
        fam = {"1": "anima", "2": "illustrious", "3": "pony"}.get(w)
        if not fam:
            print("  Abgebrochen.")
            return
    print(f"  Familie: {fam}  ->  passt zu den Rezepten {fam}-*")

    name = re.sub(r"[^a-z0-9_]+", "_", ask("Kurzname der Figur (fuer 'character: ...')", short_name(model_name)).lower())
    char_json = os.path.join(char_dir, name, "character.json")
    existing = {}
    if os.path.isfile(char_json):
        with open(char_json, encoding="utf-8-sig") as f:
            existing = json.load(f)
        print(f"  Figur '{name}' gibt es schon - die LoRA wird fuer die Familie {fam} ergaenzt.")
    display_name = existing.get("display_name") or ask("Anzeigename", model_name)

    print("  Ausloesewoerter: " + (", ".join(trigger) if trigger else "(keine gefunden)"))
    if len(trigger) > 1:
        print("  Tipp: Enthaelt die LoRA mehrere Figuren, hier nur die Woerter dieser einen Figur eintragen.")
    trigger_words = ask("Ausloesewoerter (Enter = uebernehmen)", ", ".join(trigger))
    strength = float(ask("Staerke", "1.0").replace(",", "."))
    adult = existing.get("adult", False) if existing else ask_yes("Ist die Figur eindeutig erwachsen (sonst nie in NSFW-Rezepten)?")
    if existing:
        gender = existing.get("gender", "female")
    else:
        answer = ask("Geschlecht: w = weiblich, m = maennlich, a = anderes", "w").lower()[:1]
        gender = {"m": "male", "a": "other"}.get(answer, "female")

    target_name = f"{name.capitalize()}-{FAMILIES[fam]}.safetensors"
    target = os.path.join(comfy_dir, "models", "loras", "characters", target_name)
    os.makedirs(os.path.dirname(target), exist_ok=True)
    if os.path.abspath(target) != os.path.abspath(path):
        if os.path.exists(target) and not ask_yes(f"{target_name} gibt es schon. Ersetzen?"):
            print("  Abgebrochen.")
            return
        shutil.move(path, target)
        print(f"  Verschoben nach {target}")

    fig = existing or {"name": name, "display_name": display_name, "aliases": [], "adult": bool(adult), "gender": gender,
                       "description": trigger_words, "outfits": {"default": ""}}
    fig.setdefault("loras", {})[fam] = {"file": "characters\\" + target_name, "strength": strength,
                                        "trigger": trigger_words, **({"_source": source} if source else {})}
    os.makedirs(os.path.dirname(char_json), exist_ok=True)
    with open(char_json, "w", encoding="utf-8", newline="\r\n") as f:
        json.dump(fig, f, indent=2, ensure_ascii=False)
        f.write("\n")
    print(f"  Fertig: {char_json}")
    print(f"  Benutzen: \"... von {display_name}\" bzw. character: {name}. Outfits kannst du in der character.json ergaenzen.")


def main():
    comfy_dir, char_dir = load_settings()
    files = [a.strip('"') for a in sys.argv[1:] if a.lower().strip('"').endswith(".safetensors")]
    if not files:
        print("LoRA-Datei(en) (.safetensors) auf setup-character.bat ziehen.")
        return
    for d in files:
        try:
            setup(d, comfy_dir, char_dir)
        except (OSError, ValueError, KeyboardInterrupt) as e:
            print(f"  FEHLER bei {d}: {e}")
    print("\nDie Figur steht sofort bereit; ggf. im Chat-Programm die Werkzeugliste neu laden (VS Code: MCP: List Servers -> comfyui -> Restart).")


if __name__ == "__main__":
    main()
