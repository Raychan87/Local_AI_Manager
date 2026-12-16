"""
comfy_workflows.py - Rezepte des Bild-MCP als Workflows fuer die Oberflaeche von ComfyUI.

Der Bild-MCP (comfy_mcp.py) ruft export() beim Start auf. Ergebnis in der Workflow-Liste von ComfyUI:
  <ComfyUI>/user/default/workflows/Local AI/<rezept>.json   (weitere Varianten: <rezept>-<variante>.json)

Umgewandelt wird aus dem API-Format der Rezepte mit den Knoten-Beschreibungen von ComfyUI (/object_info): sie sagen,
welche Eingaenge Widgets sind und in welcher Reihenfolge. Platzhalter (%PROMPT%, %TARGET_W% ...) bekommen Beispielwerte,
damit der Workflow sofort startbar ist. Was die Rezepte ausserhalb von ComfyUI tun (Figuren, Stile, Nachmalen,
Sticker freistellen), steckt nicht darin.

Geschrieben wird nur, was sich geaendert hat (Pruefwert in extra.lokalki). Eigene Dateien im Ordner bleiben;
geloescht werden nur selbst erzeugte, deren Rezept es nicht mehr gibt.
Aufbau wie die Oberflaeche selbst speichert (verglichen mit app.loadApiJson + graph.serialize, 12.12.2026).
"""
import hashlib
import json
import os
import re
import uuid

VERSION = 1   # erhoehen, wenn sich die Umwandlung aendert: dann werden alle Workflows neu geschrieben
FOLDER = "Local AI"
WIDGET_TYPES = ("INT", "FLOAT", "STRING", "BOOLEAN", "COMBO")
NUM_PH = re.compile(r"^%(TARGET_W|TARGET_H|EDIT_W|EDIT_H|STRENGTH|LENGTH)(?::([0-9.]+))?%$")
NUM_DEFAULTS = {"TARGET_W": 1024, "TARGET_H": 1024, "EDIT_W": 1024, "EDIT_H": 1024, "LENGTH": 17}
OWN_PH = re.compile(r"^%([A-Z][A-Z0-9_]*):([^%]*)%$")


def _own_default(text):
    t = text.strip()
    if t.lower() in ("true", "false"):
        return t.lower() == "true"
    for cast in (int, float):
        try:
            return cast(t)
        except ValueError:
            pass
    return t
TAG_FAMILIES = ("anima", "illustrious", "pony")


# ---------------------------------------------------------------- Knoten-Beschreibungen

def slim_info(object_info, classes):
    """Nur was die Umwandlung braucht (die volle /object_info ist viele MB gross, Auswahllisten weggelassen)."""
    out = {}
    for c in classes:
        ci = object_info.get(c)
        if not isinstance(ci, dict):
            continue
        inputs = {}
        for group in ("required", "optional"):
            for name, spec in ((ci.get("input") or {}).get(group) or {}).items():
                kind = spec[0] if isinstance(spec, (list, tuple)) and spec else spec
                opts = spec[1] if isinstance(spec, (list, tuple)) and len(spec) > 1 and isinstance(spec[1], dict) else {}
                if isinstance(kind, list):
                    kind = "COMBO"
                inputs[name] = {"type": kind, "group": group,
                                **{k: opts[k] for k in ("default", "control_after_generate", "image_upload", "multiline")
                                   if k in opts and not isinstance(opts[k], (list, dict))}}
        order = ci.get("input_order") or {}
        out[c] = {"inputs": inputs,
                  "order": list(order.get("required") or []) + list(order.get("optional") or []) or list(inputs),
                  "output": list(ci.get("output") or []), "output_name": list(ci.get("output_name") or ci.get("output") or [])}
    return out


# ---------------------------------------------------------------- Beispielwerte

def example_prompt(recipe, api):
    """Kurzer, harmloser Beispiel-Prompt passend zum Rezept (Tags oder Satz, mit/ohne Personen, Bearbeiten, Schrift)."""
    family = recipe.get("family") or recipe.get("model")
    family = {"noobai": "illustrious", "nova": "illustrious", "wai": "illustrious"}.get(family, family)
    # Negativ-Vorlage schliesst Menschen aus (Hintergruende) -> Beispiel ohne Personen (wie _person_count im Bild-MCP)
    negative = " ".join(t for t in (n.get("inputs", {}).get("text") for n in api.values())
                        if isinstance(t, str) and "%NEGATIVE%" in t)
    no_humans = bool(re.search(r"\b(1girl|1boy|people|humans?)\b", negative, re.I))
    purpose = str(recipe.get("purpose") or "")
    edit = "%IMAGE%" in json.dumps(api)
    if purpose in ("lettering", "poster", "gui", "infographic"):
        return 'A simple poster with the headline "Local AI", clean layout'
    if edit and family not in TAG_FAMILIES:
        return "Change the background to a beach at sunset, keep everything else"
    if family in TAG_FAMILIES and recipe.get("prompt_type") != "text":
        return "no humans, scenery, mountains, lake, sunset" if no_humans else \
            "1girl, solo, smile, long hair, outdoors, cherry blossoms"
    return "A quiet mountain lake at sunset, wide view" if no_humans else \
        "A young woman with long hair smiling under cherry blossoms"


def fill_examples(api, prompt):
    """Platzhalter durch Beispielwerte ersetzen (wie fill_workflow im Bild-MCP, nur ohne Eingaben)."""
    for node in api.values():
        inputs = node.get("inputs", {})
        for key, val in list(inputs.items()):
            if not isinstance(val, str):
                continue
            m = NUM_PH.match(val)
            if m:
                inputs[key] = float(m.group(2)) if m.group(1) == "STRENGTH" else int(float(m.group(2) or NUM_DEFAULTS[m.group(1)]))
                continue
            if val in ("%IMAGE%", "%IMAGE2%"):
                inputs[key] = "example.png"   # liegt bei ComfyUI im Ordner input
                continue
            m = OWN_PH.match(val)
            if m:   # eigener Platzhalter eines Rezepts mit Standard (%SEED:0%, siehe recipe_api.fill)
                inputs[key] = _own_default(m.group(2))
                continue
            val = val.replace("%PROMPT%", prompt)
            for ph in ("NEGATIVE", "DESCRIPTION", "CROP", "BACKGROUND"):
                val = val.replace(f"%{ph}%", "")
            val = re.sub(r",(\s*,)+", ",", val)
            inputs[key] = re.sub(r"(,\s*)+$", "", re.sub(r"^(\s*,)+\s*", "", val.strip()))
    return api


# ---------------------------------------------------------------- API-Format -> Oberflaeche

def _is_link(v):
    return isinstance(v, list) and len(v) == 2 and isinstance(v[1], int)


def convert(api, info, name):
    """Workflow im API-Format -> Format der Oberflaeche (nodes/links), Knoten in Spalten angeordnet."""
    ids = {k: int(k) if str(k).isdigit() else i + 1000 for i, k in enumerate(api)}
    nodes, links = {}, []
    # Eingaenge je Knoten: Reihenfolge wie in ComfyUI, Widgets auch als Eingang (wie die Oberflaeche speichert)
    for key, n in api.items():
        cls = n.get("class_type")
        ci = info.get(cls)
        values = n.get("inputs", {})
        order = list(ci["order"]) if ci else list(values)
        order += [k for k in values if k not in order]   # dynamische Eingaenge
        inputs, widgets = [], []
        for inp in order:
            spec = (ci or {}).get("inputs", {}).get(inp)
            value = values.get(inp)
            widget = spec["type"] in WIDGET_TYPES if spec else not _is_link(value)
            if spec is None and inp not in values:
                continue
            if widget:
                wv = value if not _is_link(value) else spec.get("default") if spec else None
                if wv is None and spec and "default" in spec:
                    wv = spec["default"]
                if inp not in values and spec and spec.get("group") == "optional" and "default" not in spec:
                    continue   # optionales Widget ohne Wert: weglassen
                widgets.append(wv)
                # Steuerwert hinter dem Seed: wie die Oberflaeche auch ohne Angabe bei seed/noise_seed (z. B. UltimateSDUpscale)
                if spec and spec["type"] == "INT" and spec.get("control_after_generate", inp in ("seed", "noise_seed")):
                    widgets.append("randomize")
                if spec and spec.get("image_upload"):
                    widgets.append("image")
                inputs.append({"name": inp, "type": spec["type"] if spec else "*", "widget": {"name": inp}, "link": None})
            elif inp in values or (spec and spec.get("group") == "required"):
                inputs.append({"name": inp, "type": spec["type"] if spec else "*", "link": None})
        outs = [{"name": nm, "type": t, "links": []} for nm, t in
                zip((ci or {}).get("output_name") or [], (ci or {}).get("output") or [])]
        nodes[key] = {"id": ids[key], "type": cls, "pos": [0, 0], "size": [270, 60], "flags": {}, "order": 0, "mode": 0,
                      "inputs": inputs, "outputs": outs, "properties": {"Node name for S&R": cls},
                      "widgets_values": widgets}
        if (n.get("_meta") or {}).get("title"):
            nodes[key]["title"] = n["_meta"]["title"]
    # Verbindungen
    for key, n in api.items():
        for inp, value in n.get("inputs", {}).items():
            if not _is_link(value) or str(value[0]) not in nodes:
                continue
            src, slot = nodes[str(value[0])], value[1]
            while len(src["outputs"]) <= slot:   # Knoten ohne Beschreibung
                src["outputs"].append({"name": "*", "type": "*", "links": []})
            target = nodes[key]
            index = next(i for i, x in enumerate(target["inputs"]) if x["name"] == inp)
            kind = src["outputs"][slot]["type"]
            if target["inputs"][index]["type"] == "*":
                target["inputs"][index]["type"] = kind
            link_id = len(links) + 1
            links.append([link_id, src["id"], slot, target["id"], index, kind])
            target["inputs"][index]["link"] = link_id
            src["outputs"][slot]["links"].append(link_id)
    _layout(api, nodes)
    data = {"id": str(uuid.uuid5(uuid.NAMESPACE_URL, "lokalki-recipe:" + name)), "revision": 0,
            "last_node_id": max((x["id"] for x in nodes.values()), default=0), "last_link_id": len(links),
            "nodes": sorted(nodes.values(), key=lambda x: x["order"]), "links": links, "groups": [], "config": {},
            "extra": {"ds": {"scale": 0.8, "offset": [0, 0]}}, "version": 0.4}
    return data


def _layout(api, nodes):
    """Spalten nach Tiefe (laengster Weg von den Ladern), in der Spalte untereinander; Groesse nach Inhalt."""
    sources = {k: [str(v[0]) for v in n.get("inputs", {}).values() if _is_link(v) and str(v[0]) in nodes]
               for k, n in api.items()}
    depth = {}

    def d(k, seen=()):
        if k not in depth:
            depth[k] = 0 if k in seen else 1 + max((d(s, seen + (k,)) for s in sources[k]), default=-1)
        return depth[k]
    for k in api:
        d(k)
    columns = {}
    for k in sorted(api, key=lambda k: (depth[k], int(k) if str(k).isdigit() else 0)):
        columns.setdefault(depth[k], []).append(k)
    x, order = 100, 0
    for col in sorted(columns):
        y, width = 130, 0
        for k in columns[col]:
            n = nodes[k]
            widgets = [i for i in n["inputs"] if "widget" in i]
            sockets = len(n["inputs"]) - len(widgets)
            multiline = any(isinstance(v, str) and len(v) > 40 for v in n["widgets_values"])
            w = 400 if multiline else 270
            h = 30 + 22 * max(sockets, len(n["outputs"])) + 24 * len(n["widgets_values"]) + (120 if multiline else 0)
            n["pos"], n["size"], n["order"] = [x, y], [w, h], order
            order += 1
            y += h + 60
            width = max(width, w)
        x += width + 100


# ---------------------------------------------------------------- Schreiben

def write_all(folder, items, info):
    """items: [(dateiname ohne .json, rezept, api)]. Schreibt geaenderte, loescht eigene verwaiste. -> (neu, gleich, weg)"""
    os.makedirs(folder, exist_ok=True)
    written = same = removed = 0
    names = set()
    for file, recipe, api in items:
        names.add(file + ".json")
        prompt = example_prompt(recipe, api)
        used = sorted({n.get("class_type") for n in api.values()})
        check = hashlib.sha256(json.dumps([VERSION, api, prompt, {c: info.get(c) for c in used}],
                                          sort_keys=True).encode("utf-8")).hexdigest()[:16]
        path = os.path.join(folder, file + ".json")
        try:
            with open(path, encoding="utf-8") as f:
                if (json.load(f).get("extra") or {}).get("lokalki", {}).get("check") == check:
                    same += 1
                    continue
        except (OSError, ValueError, AttributeError):
            pass
        data = convert(fill_examples(json.loads(json.dumps(api)), prompt), info, file)
        data["extra"]["lokalki"] = {"recipe": recipe.get("name"), "check": check}
        tmp = path + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(data, f, ensure_ascii=False, indent=1)
        os.replace(tmp, path)
        written += 1
    for f in os.listdir(folder):
        if not f.endswith(".json") or f in names:
            continue
        try:
            with open(os.path.join(folder, f), encoding="utf-8") as fh:
                own = bool((json.load(fh).get("extra") or {}).get("lokalki"))
        except (OSError, ValueError, AttributeError):
            own = False
        if own:
            os.remove(os.path.join(folder, f))
            removed += 1
    return written, same, removed
