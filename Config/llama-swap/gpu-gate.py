"""Tor vor dem Start eines GPU-Modells (Kapazitäts-Router von llama-swap, eingetragen vom Local AI Manager).

  python -I gpu-gate.py --comfy http://127.0.0.1:PORT --need MB --status DATEI -- <Startbefehl des Modells ...>

Erzeugt ComfyUI gerade ein Bild (Warteschlange nicht leer), wartet das Tor, bis es fertig ist; die Anfrage an das Modell
bleibt so lange in llama-swap im Zustand "starting" (Datei --status: der Manager zeigt "wartet auf ComfyUI").
Reicht danach der freie Grafikspeicher nicht für --need MB, gibt ComfyUI seine Bildmodelle frei (POST /free);
ComfyUI selbst läuft weiter. Ist ComfyUI nicht erreichbar, startet das Modell sofort.
Linux: der Startbefehl ersetzt das Tor (exec). Windows: Kindprozess; llama-swap beendet beim Entladen den ganzen Baum.
"""
import json, os, subprocess, sys, time, urllib.request

args = sys.argv[1:]
if "--" not in args:
    sys.exit("gpu-gate: Startbefehl nach -- fehlt")
split = args.index("--")
opts, cmd = args[:split], args[split + 1:]


def opt(name, default=None):
    return opts[opts.index(name) + 1] if name in opts and opts.index(name) + 1 < len(opts) else default


COMFY = (opt("--comfy") or "").rstrip("/")
NEED = int(opt("--need", "0") or 0)
STATUS = opt("--status")


def say(text):
    print(f"[gpu-gate] {text}", flush=True)


def status(text):
    if not STATUS:
        return
    try:
        if text is None:
            if os.path.exists(STATUS):
                os.remove(STATUS)
        else:
            with open(STATUS, "w", encoding="utf-8") as f:
                f.write(text)
    except OSError:
        pass


def comfy(path, body=None, timeout=3):
    data = json.dumps(body).encode("utf-8") if body is not None else None
    req = urllib.request.Request(COMFY + path, data=data, method="POST" if body is not None else "GET",
                                 headers={"Content-Type": "application/json"} if data else {})
    with urllib.request.urlopen(req, timeout=timeout) as r:
        raw = r.read()
    return json.loads(raw.decode("utf-8")) if raw else {}


def free_mb():
    """Freier VRAM der ganzen Karte. ComfyUI selbst sieht unter Windows die anderen Prozesse nicht
    (belegt 19.12.2026: 14358 MB "frei" bei 453 MB laut nvidia-smi); ohne nvidia-smi gilt seine Angabe."""
    try:
        out = subprocess.run(["nvidia-smi", "--query-gpu=memory.free", "--format=csv,noheader,nounits"],
                             capture_output=True, text=True, timeout=10, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        return int(out.stdout.split()[0])
    except Exception:
        pass
    devices = comfy("/system_stats").get("devices") or []
    return int(devices[0].get("vram_free", 0)) // (1 << 20) if devices else 0


def busy():
    q = comfy("/queue")
    return bool(q.get("queue_running") or q.get("queue_pending"))


def wait_for_comfy():
    if not COMFY or NEED <= 0:
        return
    waited = False
    while True:
        try:
            if busy():
                if not waited:
                    say("ComfyUI erzeugt gerade ein Bild - warte, bis es fertig ist")
                    waited = True
                status(f"waiting {int(time.time())}")
                time.sleep(1)
                continue
            have = free_mb()
            if have >= NEED:
                say(f"genug Grafikspeicher frei ({have} MB, gebraucht {NEED} MB)")
                return
            say(f"nur {have} MB frei, gebraucht {NEED} MB - ComfyUI gibt seine Bildmodelle frei")
            comfy("/free", {"unload_models": True, "free_memory": True}, timeout=10)
            until = time.time() + 15
            while time.time() < until:
                time.sleep(0.5)
                if busy():
                    break        # neuer Bildauftrag dazwischen: wieder warten
                have = free_mb()
                if have >= NEED:
                    say(f"freigegeben: {have} MB frei")
                    return
            else:
                say(f"nach /free nur {have} MB frei - Modell startet trotzdem")
                return
        except Exception as e:   # ComfyUI läuft nicht oder antwortet nicht: nicht aufhalten
            say(f"ComfyUI nicht erreichbar ({e.__class__.__name__}) - Modell startet")
            return


try:
    wait_for_comfy()
finally:
    status(None)

if os.name != "nt":
    os.execvp(cmd[0], cmd)
p = subprocess.Popen(cmd)
try:
    sys.exit(p.wait())
except KeyboardInterrupt:
    p.terminate()
    sys.exit(p.wait())
