"""
Vorlage fuer ein eigenstaendiges Rezept. Nur benoetigte Hooks behalten, die anderen loeschen.
Anleitung: recipes/README.md; erlaubte Funktionen: recipe_api.py (kommt als Parameter api).
"""
import time

TOOL = "mein_werkzeug"


def tool(api, r):
    """Eigenes Werkzeug. Ohne diesen Hook erscheint das Rezept im Werkzeug seines Bereichs (areas.json)."""
    return {"name": TOOL,
            "description": r.get("usage", "") + "\nPrompt-Regeln: " + r.get("prompt_hint", ""),
            "inputSchema": {"type": "object", "required": ["prompt"], "properties": {
                "prompt": api.param("prompt", description="Beschreibung, Englisch"),
                "image": api.common_param("image"),
                "seed": api.common_param("seed"),
                "save_to": api.common_param("save_to"),
            }}}


def run(api, r, args):
    """Eigener Ablauf: Workflow fuellen, ausfuehren, Ergebnis speichern."""
    started = time.time()
    prompt = (args.get("prompt") or "").strip()
    if not prompt:
        raise RuntimeError("Bitte etwas beschreiben (Parameter prompt).")
    wf = api.load_workflow(r)
    missing = api.missing(r, wf)
    if missing:
        raise RuntimeError(f"Rezept {r['name']}: es fehlt noch: " + "; ".join(missing))
    seed = int(args["seed"]) if args.get("seed") not in (None, "") else api.random_seed()
    values = {"PROMPT": prompt, "SEED": seed}
    if args.get("image"):
        values["IMAGE"] = api.comfy_input(args["image"])[0]
    api.fill(wf, values)
    out = api.run_workflow(r, wf, args)

    saved = []
    for f in api.output_files(out):   # Bilder aus SaveImage
        path = api.unique_path(api.output_dir(args), r["name"], f["filename"].rsplit(".", 1)[-1])
        with open(path, "wb") as fh:
            fh.write(api.read_output(f["filename"], f.get("subfolder", ""), f.get("type", "output")))
        saved.append(path)
    if not saved:
        raise RuntimeError("ComfyUI hat nichts ausgegeben.")
    lines = [f"Fertig nach {int(time.time() - started)}s.", f"Rezept: {r['name']}", f"Seed: {seed}"]
    return api.text_result(lines, saved) + [api.image_result(p) for p in saved if p.endswith(".png")]


def post_process(api, r, args, files):
    """Nur ohne run(): nach dem Standard-Ablauf aus den fertigen Dateien weitere machen. Rueckgabe: neue Dateien."""
    return []
