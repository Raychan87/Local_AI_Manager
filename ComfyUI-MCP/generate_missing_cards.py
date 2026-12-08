"""Erzeugt Kartenbilder für Prompt-Karten, die noch kein Bild haben.

Ablauf: startet den Bild-MCP (comfy_mcp.py) als Unterprozess, ruft für jede Karte aus der Warteschlange
das Rezept illustrious-anime-normal auf, skaliert das Bild auf 200 x 292 px (WebP) und speichert es.
Schon fertige Karten werden übersprungen, ein Abbruch ist also gefahrlos.

Aufruf (in diesem Ordner):
    python generate_missing_cards.py --dry-run          nur die ersten Prompts anzeigen, kein Modell
    python generate_missing_cards.py --limit 3          drei Karten testen
    python generate_missing_cards.py                    alle Karten der Warteschlange
"""
import argparse
import json
import os
import shutil
import subprocess
import sys
import time

from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
DATA = os.path.normpath(os.path.join(HERE, "..", "Data", "cards-gen"))
QUEUE = os.path.join(DATA, "queue.json")
SFW_OUT = os.path.normpath(os.path.join(HERE, "..", "Chat", "ui", "cards", "img"))   # jugendfrei: ins Repo
OUT = os.path.join(DATA, "images")                                                   # NSFW: nicht ins Repo
TMP = os.path.join(DATA, "tmp")
DONE = os.path.join(DATA, "done.json")
LOG = os.path.join(DATA, "mcp.log")

RECIPE = "illustrious-anime-normal"
TOOL = "image_anime"
NSFW_TOOL = "image_nsfw"                    # nur für Karten mit rating "explicit" (privater Bereich areas.local.json)
NSFW_RECIPE = "illustrious-nsfw-normal"
CARD_W, CARD_H = 200, 292          # wie das Kartenbildpaket
MAX_FAILS_IN_A_ROW = 5


def out(text=""):
    print(text, flush=True)


def load_json(path, default):
    if not os.path.exists(path):
        return default
    with open(path, encoding="utf-8") as f:
        return json.load(f)


def make_prompt(tag, section):
    """Prompt so bauen, dass der Begriff im Bild gut zu sehen ist.

    Begriff vorn, Ausschnitt passend zur Gruppe: Haltungen zeigen den ganzen Körper, Kleidung
    die Hüfte bis zum Kopf (cowboy shot), Merkmale und Ausdrücke das Gesicht in Nahaufnahme."""
    if section == "env":
        return f"{tag}, no humans, scenery, simple background, white background"
    if section == "object":
        return f"{tag}, no humans, simple background, white background"
    if section == "pose":
        framing = "full body"
    elif section == "clothing":
        framing = "cowboy shot"
    else:   # feature
        framing = "close-up, face focus"
    return f"{tag}, 1girl, solo, focus on {tag}, {framing}, simple background, white background"


def safe_name(tag):
    """Dateiname aus dem Tag: nur Buchstaben, Ziffern, Bindestrich und Unterstrich."""
    keep = "".join(ch if ch.isalnum() else "_" for ch in tag).strip("_")
    return keep[:80] or "card"


class McpClient:
    """Sprich JSON-RPC über stdio mit comfy_mcp.py."""

    def __init__(self):
        os.makedirs(DATA, exist_ok=True)
        self.log = open(LOG, "a", encoding="utf-8")
        self.proc = subprocess.Popen(
            [sys.executable, os.path.join(HERE, "comfy_mcp.py")],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=self.log,
            cwd=HERE,
        )
        self.next_id = 1

    def call(self, method, params=None):
        msg = {"jsonrpc": "2.0", "id": self.next_id, "method": method}
        if params is not None:
            msg["params"] = params
        self.next_id += 1
        self.proc.stdin.write((json.dumps(msg, ensure_ascii=False) + "\n").encode("utf-8"))
        self.proc.stdin.flush()
        while True:
            line = self.proc.stdout.readline()
            if not line:
                raise RuntimeError("Bild-MCP wurde beendet (siehe " + LOG + ")")
            reply = json.loads(line.decode("utf-8"))
            if reply.get("id") == msg["id"]:
                if "error" in reply:
                    raise RuntimeError(reply["error"].get("message", "Unbekannter Fehler"))
                return reply.get("result", {})

    def close(self):
        try:
            self.proc.stdin.close()
            self.proc.wait(timeout=20)
        except Exception:
            self.proc.kill()
        self.log.close()


def newest_image(folder):
    files = [os.path.join(folder, n) for n in os.listdir(folder)
             if n.lower().endswith((".png", ".webp", ".jpg", ".jpeg"))]
    return max(files, key=os.path.getmtime) if files else None


def to_card(src, dst):
    """Auf Kartenformat zuschneiden (Mitte) und als WebP speichern."""
    with Image.open(src) as im:
        im = im.convert("RGB")
        scale = max(CARD_W / im.width, CARD_H / im.height)
        im = im.resize((round(im.width * scale), round(im.height * scale)), Image.LANCZOS)
        left = (im.width - CARD_W) // 2
        top = (im.height - CARD_H) // 2
        im = im.crop((left, top, left + CARD_W, top + CARD_H))
        im.save(dst, "WEBP", quality=90)


def main():
    ap = argparse.ArgumentParser(description="Kartenbilder mit lokaler KI erzeugen")
    ap.add_argument("--limit", type=int, default=0, help="nur so viele Karten (0 = alle)")
    ap.add_argument("--dry-run", action="store_true", help="nur Prompts anzeigen, kein Modell")
    ap.add_argument("--queue", default=QUEUE, help="andere Warteschlange (Standard: queue.json)")
    ap.add_argument("--done", default=DONE, help="eigene Fortschrittsdatei (für einen zweiten Lauf)")
    args = ap.parse_args()

    queue = load_json(args.queue, None)
    if queue is None:
        out(f"Warteschlange fehlt: {args.queue}")
        return 1
    done_path = args.done
    done = load_json(done_path, {})
    todo = [q for q in queue if q["tag"] not in done]
    out(f"Warteschlange: {len(queue)} Karten, schon fertig: {len(done)}, offen: {len(todo)}")

    if args.dry_run:
        for q in todo[:5]:
            out(f"  {q['tag']}: {q.get('prompt') or make_prompt(q['tag'], q['section'])}")
        return 0

    if args.limit:
        todo = todo[:args.limit]
    if not todo:
        out("Nichts zu tun.")
        return 0

    os.makedirs(OUT, exist_ok=True)
    os.makedirs(TMP, exist_ok=True)

    client = McpClient()
    try:
        client.call("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                   "clientInfo": {"name": "generate-missing-cards", "version": "1.0.0"}})
        tools = client.call("tools/list").get("tools", [])
        names = {t.get("name") for t in tools}
        needed = {TOOL} | ({NSFW_TOOL} if any(q.get("rating") == "explicit" for q in todo) else set())
        if needed - names:
            out(f"Werkzeug {', '.join(sorted(needed - names))} fehlt im Bild-MCP. Läuft ComfyUI, und sind die Rezepte da?")
            return 1

        fails = 0
        started = time.time()
        for i, q in enumerate(todo, 1):
            name = safe_name(q["tag"])
            run_dir = os.path.join(TMP, name)
            if os.path.isdir(run_dir):
                shutil.rmtree(run_dir)
            os.makedirs(run_dir)
            out(f"[{i}/{len(todo)}] {q['tag']}")
            try:
                # explizite Karten laufen über das NSFW-Werkzeug und das NSFW-Rezept (nur Erwachsene, siehe Negativ)
                explicit = q.get("rating") == "explicit"
                tool, recipe = (NSFW_TOOL, NSFW_RECIPE) if explicit else (TOOL, RECIPE)
                arguments = {"prompt": q.get("prompt") or make_prompt(q["tag"], q["section"]), "recipe": recipe,
                             "format": "portrait", "save_to": run_dir}
                if q.get("negative"):   # z. B. Tiere: keine menschlichen Figuren
                    arguments["negative"] = q["negative"]
                client.call("tools/call", {"name": tool, "arguments": arguments})
                src = newest_image(run_dir)
                if not src:
                    raise RuntimeError("kein Bild erhalten")
                target = f"{name}.webp"
                # jugendfrei (auch "sensitive") ins Repo, nur explizite Karten in den Local_AI-Datenordner
                target_dir = OUT if q.get("rating") == "explicit" else SFW_OUT
                os.makedirs(target_dir, exist_ok=True)
                to_card(src, os.path.join(target_dir, target))
                done[q["tag"]] = target
                with open(done_path, "w", encoding="utf-8") as f:
                    json.dump(done, f, ensure_ascii=False, indent=1)
                fails = 0
                elapsed = (time.time() - started) / i
                out(f"    fertig: {target} (Ø {elapsed:.0f} s je Karte)")
            except Exception as e:
                fails += 1
                out(f"    Fehler: {e}")
                if fails >= MAX_FAILS_IN_A_ROW:
                    out(f"{fails} Fehler hintereinander, Abbruch. Bitte ComfyUI prüfen und das Skript neu starten.")
                    return 1
            finally:
                shutil.rmtree(run_dir, ignore_errors=True)
        out(f"Fertig. Bilder in {OUT}")
        return 0
    finally:
        client.close()


if __name__ == "__main__":
    sys.exit(main())
