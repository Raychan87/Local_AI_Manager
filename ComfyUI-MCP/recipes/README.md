# Rezepte – Anleitung für KIs

Ein Rezept = ein Ordner `recipes/<modell>-<zweck>-<stufe>/`. **Alles für ein neues Rezept entsteht in diesem Ordner.** `comfy_mcp.py` nicht lesen und nicht ändern. Was ein Rezept vom Kern nutzen darf, steht nur in [`../recipe_api.py`](../recipe_api.py).

## Welche Art Rezept?

| Fall | Dateien | Beispiel |
|---|---|---|
| Bild für ein vorhandenes Werkzeug (`image_anime`, `image_sticker` …, siehe `../areas.json`) | `recipe.json` + `workflow.json` | `anima-sticker-normal` |
| wie oben, plus eigene Zusatzausgabe | + `recipe.py` mit `post_process` | – |
| eigenes Werkzeug mit eigenem Ablauf und eigenen Ausgaben | + `recipe.py` mit `tool` und `run` | `omnilottie-tgs_sticker-normal` |

Vorlage zum Kopieren: [`_template/`](_template/) (Ordner mit `_` lädt der Kern nicht).

## recipe.json

| Feld | Pflicht | Inhalt |
|---|---|---|
| `name` | ja | gleich dem Ordnernamen |
| `area` | ja | Bereich aus `areas.json`; bei eigenem Werkzeug ein eigener Name (z. B. `tgs_sticker`) |
| `model`, `purpose`, `tier` | ja | Teile des Namens; `tier`: `normal`, `high`, `fast`, `mobile` |
| `status` | ja | `untested` (neu), `ready`, `planned` (wird nicht angeboten) |
| `title`, `usage`, `title_en`, `usage_en` | ja | Anzeige im Manager und Beschreibung für die KI im Chat (de/en) |
| `prompt_hint` | – | Prompt-Regeln für die KI im Chat |
| `aliases` | – | weitere Suchwörter für den Parameter `recipe` |
| `workflow` | – | Standard `workflow.json` |
| `model_loaders` | – | eigene Lade-Knoten: `{"Knotentyp": ["Eingang mit Dateiname", "Ordner unter models"]}` |
| `custom_nodes` | – | Zusatz-Nodes: `{"Knotentyp": "Ordner unter custom_nodes"}` |
| `downloads` | – | Download-Quellen für den Manager: `{"datei.safetensors": {"folder", "size", "sha256", "url", "page", "license"}}` |

Ohne `model_loaders`/`custom_nodes` erkennt der Kern fehlende Dateien eigener Knoten nicht, und das Rezept gilt immer als bereit.

## workflow.json

- ComfyUI-**API**-Format (in ComfyUI: „Export (API)“).
- Platzhalter als Text-Wert: `%NAME%` oder `%NAME:standard%` (z. B. `"seed": "%SEED:0%"`). Der Standard gilt auch für den Workflow-Export in die ComfyUI-Oberfläche.
- Eingabebild: `LoadImage` mit `"image": "%IMAGE%"`; den Wert liefert `api.comfy_input(pfad)[0]`.
- Ergebnis muss an einem Ausgabe-Knoten enden: `SaveImage` für Bilder, `PreviewAny` für Text (z. B. einen Dateipfad).

## recipe.py (optional)

Jeder Hook bekommt `api` (= `recipe_api`) als ersten Parameter. Nur `api` und die Python-Standardbibliothek nutzen (Pillow ist auch da).

| Hook | Wann | Rückgabe |
|---|---|---|
| `tool(api, r)` | beim Aufbau der Werkzeugliste | `{"name", "description", "inputSchema"}` oder `None`; das Rezept erscheint dann **nicht** im Werkzeug seines Bereichs |
| `run(api, r, args)` | Aufruf des Werkzeugs (oder des Rezepts über sein Bereichs-Werkzeug) | Inhalt für den Chat, meist `api.text_result(zeilen, dateien)` |
| `post_process(api, r, args, files)` | nach dem Standard-Ablauf (ohne `run`) | Liste zusätzlich gespeicherter Dateien |

- `r` = Inhalt von `recipe.json` plus `r["_folder"]` (Ordner des Rezepts).
- `args` = Parameter des Werkzeugs. `image`/`image2` sind schon Pfade auf diesem PC.
- Fehler: `raise RuntimeError("Text für den Nutzer")`.
- Typischer Ablauf in `run`:
  1. `wf = api.load_workflow(r)`; `api.missing(r, wf)` prüfen
  2. `api.fill(wf, {"PROMPT": …, "SEED": …})`
  3. `out = api.run_workflow(r, wf, args)`
  4. Ergebnis holen: `api.output_files(out)` / `api.output_texts(out)`, dann `api.read_output(name)`
  5. speichern unter `api.unique_path(api.output_dir(args), "basis", "ext")`
  6. `return api.text_result(zeilen, [dateien])`

## Prüfen ohne Modell

```bash
python -m py_compile recipes/<name>/recipe.py
python -I -c "import sys; sys.path.insert(0,'.'); import comfy_mcp as c; print([t['name'] for t in c.build_tools()])"
```

Das Werkzeug erscheint nur, wenn `status` nicht `planned` ist und `api.missing` leer ist. Ladefehler von `recipe.py` stehen im Protokoll.

Danach: Rezept in `docs/third-party-license.md` (neue Modelle/Nodes), README (de/en) und `docs/todo/comfyui-mcp.md` nachtragen.
