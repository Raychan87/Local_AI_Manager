"""Erzeugt Bilder für die Tierkarten (Kategorie Tiere) im Anime-Stil, ohne menschliche Tiere.

Anders als die Personenkarten: Der Prompt sagt „animal focus, no humans“, und das Negativ schließt
Menschtiere (anthropomorphic, humanoid) und Menschen aus. Die Tierkarten laufen über
generate_missing_cards.py, mit eigener Warteschlange (queue-tiere.json) und eigener Fortschrittsdatei
(done-tiere.json). Der normale Kartenlauf bleibt davon unberührt. Nur ein Lauf gleichzeitig, weil beide
dieselbe ComfyUI-Instanz nutzen.

Aufruf (in diesem Ordner):
    python generate_animal_cards.py --dry-run     alle Tiere und Prompts anzeigen, kein Modell
    python generate_animal_cards.py --limit 5     fünf Tierkarten erzeugen (zum Prüfen)
    python generate_animal_cards.py               alle offenen Tierkarten
"""
import argparse
import json
import os
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.normpath(os.path.join(HERE, ".."))
CATALOG = os.path.join(ROOT, "Chat", "ui", "cards", "catalog.json")
IMG = os.path.join(ROOT, "Chat", "ui", "cards", "img")
DATA = os.path.join(ROOT, "Data", "cards-gen")
QUEUE = os.path.join(DATA, "queue-tiere.json")
DONE = os.path.join(DATA, "done-tiere.json")
GENERATOR = os.path.join(HERE, "generate_missing_cards.py")
CATEGORY_ID = "animals"

# Gruppen der Kategorie, die kein einzelnes Tier zeigen (tierische Körperteile). Sie bekommen kein neues Bild.
SKIP_GROUPS = {"Körperteile": "Körperteil"}
# Einzelne Einträge, die kein einzelnes Tier zeigen (allgemeiner Begriff, Größe, Szene, Gruppe).
# Sie bekommen kein neues Bild; ob sie bleiben, steht noch aus.
SKIP = {
    "animal": "allgemeiner Begriff", "baby animal": "allgemeiner Begriff", "oversized animal": "Größe",
    "undersized animal": "Größe", "too many cats": "Szene", "flock": "Gruppe", "bagged fish": "Szene",
}

POSITIVE = "{tag}, animal focus, no humans, anime style, full body, simple background, white background"
NEGATIVE = ("humanoid, anthropomorphic, human, humans, person, 1girl, 1boy, girl, boy, woman, man, "
            "human face, human hands, furry")


def safe_name(tag):
    """Gleicher Dateiname wie im Generator und in der App (cardFileName)."""
    keep = "".join(ch if ch.isalnum() else "_" for ch in tag).strip("_")
    return keep[:80] or "card"


def animal_tags():
    with open(CATALOG, encoding="utf-8") as f:
        cat = json.load(f)
    found = [k for k in cat["categories"] if k["id"] == CATEGORY_ID]
    if not found:
        raise SystemExit(f"Kategorie mit id '{CATEGORY_ID}' (Tiere) nicht im Katalog gefunden")
    return [(tag, group["name"]) for group in found[0]["groups"] for tag, _de in group["cards"]]


def build_queue():
    have = set(os.listdir(IMG)) if os.path.isdir(IMG) else set()
    queue, skipped = [], []
    for tag, group in animal_tags():
        if tag in SKIP or group in SKIP_GROUPS:
            skipped.append((tag, SKIP.get(tag) or SKIP_GROUPS.get(group, "Gruppe")))
            continue
        if f"{safe_name(tag)}.webp" in have:
            continue   # eigenes Bild schon vorhanden
        queue.append({"tag": tag, "section": "object", "group": group,
                      "prompt": POSITIVE.format(tag=tag), "negative": NEGATIVE})
    return queue, skipped


def main():
    ap = argparse.ArgumentParser(description="Tierkarten mit lokaler KI erzeugen (ohne menschliche Tiere)")
    ap.add_argument("--dry-run", action="store_true", help="nur Liste und Prompts anzeigen, kein Modell")
    ap.add_argument("--limit", type=int, default=0, help="nur so viele Karten (0 = alle)")
    args = ap.parse_args()

    queue, skipped = build_queue()
    os.makedirs(DATA, exist_ok=True)
    with open(QUEUE, "w", encoding="utf-8") as f:
        json.dump(queue, f, ensure_ascii=False, indent=1)
    print(f"Tierkarten zu erzeugen: {len(queue)}  (Warteschlange: {QUEUE})")
    print(f"Ausgelassen, kein einzelnes Tier ({len(skipped)}): " + ", ".join(f"{t} ({why})" for t, why in skipped))

    if args.dry_run:
        for q in queue:
            print(f"  {q['tag']} [{q['group']}]: {q['prompt']}")
        print(f"Negativ-Prompt: {NEGATIVE}")
        return 0

    cmd = [sys.executable, GENERATOR, "--queue", QUEUE, "--done", DONE]
    if args.limit:
        cmd += ["--limit", str(args.limit)]
    return subprocess.call(cmd, cwd=HERE)


if __name__ == "__main__":
    sys.exit(main())
