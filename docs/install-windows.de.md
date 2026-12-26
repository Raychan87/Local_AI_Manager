# Installation – Windows

[English](install-windows.md) · **Deutsch** · [Linux](install-linux.de.md)

> Die Programme gibt es auf Deutsch und Englisch: **Einstellungen → Allgemein → Sprache** (Automatisch = Systemsprache).

<img src="images/install-steps.svg" alt="Ablauf: Herunterladen, Starten, Einrichten, Modelle laden" width="900">

## 1. Voraussetzungen

| Was | Hinweis |
|---|---|
| Windows 10/11, 64 Bit | |
| Grafik mit **aktuellem Treiber** | NVIDIA: llama.cpp mit CUDA 13. AMD oder Intel (auch im Prozessor, z. B. Radeon 860M): llama.cpp mit Vulkan. Ohne beides: CPU-Version. Der Manager erkennt das selbst. |
| AMD Ryzen AI 300/400 (optional) | NPU für kleine Modelle über **FastFlowLM**; NPU-Treiber ab 32.0.203.311, Administratorrechte für die Installation |
| Speicherplatz | ca. 300 GB bei allen Modellen (Strata ~95 GB, Bildmodelle ~80 GB) |
| Visual C++ Redistributable x64 | nur falls ComfyUI mit `c10.dll`-Fehler startet: <https://aka.ms/vc14/vc_redist.x64.exe> |
| WebView2-Laufzeit | nur für den Chat, bei Windows 10/11 schon vorhanden |
| Git for Windows (optional) | nur für Git im Chat (Reiter **Git**, Git-Werkzeuge der KI): <https://git-scm.com/download/win>; HTTPS-Tokens speichert dessen Git Credential Manager |

Die Programme sind eigenständige `.exe`-Dateien. .NET muss nicht installiert werden.

## 2. Herunterladen

1. Ordner anlegen, z. B. `D:\Local_AI` (beliebiger Ort, alle Pfade sind relativ).
2. Aus dem [Release](https://github.com/Raychan87/LocalKI_Manager/releases) in diesen Ordner legen:

| Datei | Programm |
|---|---|
| `Local_AI_Manager.exe` | Manager (Pflicht) |
| `Local_AI_Chat.exe` | Chat |
| `Local_AI_Translate.exe` | Übersetzer |

3. Mehr ist nicht nötig: Vorlagen und ComfyUI-MCP (`ComfyUI-MCP\`) bringt der Manager mit und legt sie beim Start an. Zum Aktualisieren die `.exe` ersetzen; eigene Figuren, Extras und `*.local.json` bleiben, ersetzte Dateien liegen in `Data\Backup\`.

> Selbst bauen: `Manager\build.bat`, `Chat\build.bat`, `Translate\build.bat` (brauchen das .NET 10 SDK).

## 3. Erster Start

`Local_AI_Manager.exe` starten. Der Manager macht automatisch:

| Schritt | Ergebnis |
|---|---|
| Ordner anlegen | `Tools\`, `Data\Models`, `Data\Images`, `Data\Logs` … |
| Konfiguration | `Config\llama-swap\config.yaml` aus der Vorlage |
| API-Key | zufälliger Key als Umgebungsvariable `LLAMA_SWAP_KEY`, einmal angezeigt und kopiert |
| Einrichtungsdialog | du setzt Haken, der Manager lädt die Programme |

Der Einrichtungsdialog bietet an:

| Programm | Pflicht | Wofür |
|---|:-:|---|
| **llama-swap** | ✅ | eine Adresse für alle Modelle |
| **llama.cpp** | | GGUF-Modelle |
| **ComfyUI** | | Bilder und Sticker (ca. 2 GB) |
| **ffmpeg** | | animierte Sticker; Video für Basalt-Modelle (der Manager kopiert dessen DLLs nach `Tools\basalt\bin`) |
| **Strata** | | Code- und Agenten-Modelle |
| **exllamav3** | | EXL3-Modelle, nur NVIDIA (ca. 6 GB) |
| **FastFlowLM** | | kleine Modelle auf der NPU, nur AMD Ryzen AI 300/400 |
| **Basalt** | | .basalt-Modelle, nur NVIDIA Blackwell (RTX 50); lädt cuBLAS 13 und Python (uv) mit – *noch ungetestet* |
| **SearXNG** | | Websuche für den Chat ohne Konto (ca. 150 MB), läuft mit dem Manager |

ComfyUI und exllamav3 bietet der Manager nur mit NVIDIA-Karte an, FastFlowLM nur mit passender NPU. GGUF-Modelle liegen je Modell in einem Ordner unter `Data\Models\llama.cpp` (ältere lose Dateien in `Data\Models` verschiebt der Manager beim Start dorthin), FastFlowLM-Modelle unter `Data\Models\flm\models` (Benutzervariable `FLM_MODEL_PATH` = `Data\Models\flm`); vorhandene Modelle aus `%USERPROFILE%\.flm\models` verschiebt der Manager nach Rückfrage.
Später nachholen: Statusfenster → **Versionen** → „fehlt → installieren“.

<img src="images/manager-status.png" alt="Statusfenster" width="480">

> Laufende Programme (VS Code, Copilot CLI) sehen einen neuen Key erst nach einem Neustart.

## 4. Modelle laden

| Was | Wo | So |
|---|---|---|
| Sprachmodelle (GGUF) | Tray → **Modelle …** → Reiter *llama.cpp* | **+ Hugging Face …** suchen, Variante wählen, laden – der Manager trägt das Modell ein |
| LoRA für ein GGUF-Modell | **Modelle …** → Reiter *llama.cpp* → Zeile **LoRA** | **suchen …** zeigt LoRAs (GGUF) zum Grundmodell und ob sie passen; „Laden als eigener Eintrag“ lässt das Original unverändert. Ablage: `Data/Models/llama.cpp/lora` |
| EXL3-Modelle | Reiter *exllamav3* | wie oben, je Bit-Stufe eine Variante |
| Code-Modelle | Reiter *Strata* oder Tray → *Strata-Modelle …* | im Strata-Launcher ein Modell laden und als Preset speichern; der Manager trägt es automatisch ein |
| NPU-Modelle | **Modelle …** → Reiter **FastFlowLM** (oder Tray → **NPU-Modelle (FastFlowLM) …**) | „+ Modell laden …“ zeigt den Katalog von FastFlowLM; Größe wählen, „Herunterladen & eintragen“. Der Manager trägt das Modell als „[FLM-NPU] …“ bzw. – Familien auf „-oga-hipep“, laufen auf der Radeon-GPU – als „[FLM-GPU] …“ in llama-swap ein – erreichbar über dieselbe API wie alle Modelle. Name, Kontext, Entladen nach und Anfrage-Parameter lassen sich dort einstellen, „Testen“ misst das Tempo. Ein NPU-Modell bleibt neben einem GPU-Modell geladen; FLM-GPU-Modelle teilen sich die Grafik mit llama.cpp und ComfyUI. |
| Basalt-Modelle | **Modelle …** → Reiter **Basalt** (nur mit NVIDIA Blackwell) | „+ Modell laden …“ sucht auf Hugging Face nach Basalt-Repos aller Anbieter (auch per Adresse); Repo, .basalt-Datei und Kontext wählen – die Liste zeigt, bis zu welchem Kontext jede Datei passt –, herunterladen. Die Datei liegt danach in `Data/Models/basalt`, der Manager trägt sie als „[Basalt] …“ in llama-swap ein. Name, Bild, Kontext und Entladen nach lassen sich dort einstellen – *noch ungetestet* |
| Bildmodelle | Tray → **ComfyUI - Rezepte …** | **Alle fehlenden laden** oder je Rezept |

<img src="images/manager-models.png" alt="Fenster Modelle" width="800">

Ob ein Modell in die Grafikkarte passt, zeigt der Manager vor dem Download (grün/gelb/rot).
Für Downloads mit Anmeldung: Tray → **Einstellungen …** → *Zugangsschlüssel* (Hugging Face, Civitai).

## 5. Chat und Translate

| Programm | Start | Erste Einstellung |
|---|---|---|
| **Chat** | `Local_AI_Chat.exe` oder Tray → *Chat öffnen* | auf dem PC nichts nötig |
| **Translate** | `Local_AI_Translate.exe` | Modell wählen (Einstellungen → *Modell & Sprachen*) |

Tastenkürzel von Translate: **Strg+C+C** (Text), **Strg+Alt+O** (Bildschirmausschnitt).

## 6. VS Code und andere Clients

| Client | Einstellung |
|---|---|
| VS Code Copilot | Tray → **VS-Code-Konfiguration …** zeigt die Modell-Einträge zum Kopieren |
| Beliebiger OpenAI-Client | Adresse `http://127.0.0.1:9292/v1`, Key = `LLAMA_SWAP_KEY` |
| Bild-Werkzeuge in VS Code | `Strg+Umschalt+P` → *MCP: Open User Configuration*, Eintrag unten |

```json
{
  "inputs": [
    { "type": "promptString", "id": "lokalki-key", "description": "API-Key (LLAMA_SWAP_KEY)", "password": true }
  ],
  "servers": {
    "comfyui": {
      "type": "http",
      "url": "http://127.0.0.1:9294/mcp",
      "headers": { "Authorization": "Bearer ${input:lokalki-key}" }
    }
  }
}
```

Vorlage: `Config\VSCode\mcp.json.vorlage`. Copilot CLI: `%USERPROFILE%\.copilot\mcp-config.json` mit `"headers": { "Authorization": "Bearer ${LLAMA_SWAP_KEY}" }`.

## 7. Zugriff vom Notebook

Auf dem PC einmal als Administrator (PowerShell):

```powershell
netsh advfirewall firewall add rule name="Local_AI llama-swap" dir=in action=allow protocol=TCP localport=9292
netsh advfirewall firewall add rule name="Local AI ComfyUI-MCP" dir=in action=allow protocol=TCP localport=9294
netsh advfirewall firewall add rule name="Local AI SearXNG" dir=in action=allow protocol=TCP localport=9296
```

| Port | Dienst |
|---|---|
| 9292 | llama-swap (Modelle) |
| 9294 | ComfyUI-MCP |
| 9296 | SearXNG (Websuche des Chats; vom Notebook nur mit API-Key) |
| 9297 | „ComfyUI (Browser)“ ohne Anmeldung, nur auf diesem PC (belegt: ein freier Port) |

Port belegt? Manager → **Einstellungen** → **Ports** (llama-swap, ComfyUI-MCP, SearXNG). Chat und Translate auf dem PC übernehmen die Ports von selbst; VS Code, Notebook und Firewall-Regeln von Hand anpassen.

Fragt Windows nach `python.exe`, nur **Private Netzwerke** erlauben.
Auf dem Notebook reicht die jeweilige `.exe`: Server = IP des PCs, Key = derselbe wie auf dem PC (`LLAMA_SWAP_KEY`).

## 8. Test

| Test | Erwartung |
|---|---|
| `Local_AI_Manager.exe` starten | LED grün, Statusfenster zeigt „bereit“ |
| Browser: `http://127.0.0.1:9292/ui` | llama-swap-Oberfläche (Anmeldung mit dem API-Key; den legt das Tray-Menü 60 s in die Zwischenablage) |
| Browser: `http://127.0.0.1:9294/health` | `{"ok": true, …}` |
| Chat: „Übersetze ins Deutsche: good morning“ | Antwort nach wenigen Sekunden |
| Chat mit Schalter **Bilder**: „Erzeuge ein Anime-Bild: Katze mit Hut“ | Bild nach 1–5 Minuten |

## Updates und Probleme

| Thema | Lösung |
|---|---|
| Update | Statusfenster → **Versionen** → rote Version anklicken |
| Zurück zur alten Version | **Versionen** → graue Version „→ … (Downgrade)“ anklicken – die aktuelle Version wird gelöscht; bei ComfyUI bleiben Modelle und eigene Daten |
| Alte Versionen entfernen | **Versionen** → „alt löschen“ |
| Programm entfernen | **Versionen** → ✕ |
| ComfyUI startet nicht (`c10.dll`) | Visual C++ Redistributable installieren (Link oben) |
| Chat zeigt „nicht verbunden“ | Manager läuft? Server und Key in den Chat-Einstellungen prüfen |
| Bild-Funktionen ausgegraut | ComfyUI ist nicht installiert → Einrichtungsdialog bzw. **Versionen** |
| Kein Zugang zu einem Hugging-Face-Repo, obwohl der Token gesetzt ist | Repo ist geschützt: auf seiner Seite Zugang anfordern bzw. Lizenz bestätigen. Bei einem *fine-grained*-Token zusätzlich das Recht „Read access to contents of all public gated repos you can access“ setzen |
| Fehler suchen | Protokolle in `Data\Logs`: `manager.log`, `chat.log`, `translate.log` (nur bei Warnungen und Fehlern, mit den Abläufen davor; keine Chat-Inhalte; `manager.log` hält zudem Eintragen/Entfernen von Modellen und Papierkorb fest) |
| Ordner verschieben | geht, alle Pfade sind relativ; Strata merkt sich den alten Datenordner – das Preset mit dem neuen Pfad (`--data-dir`) neu anlegen |
| Umstieg von „Local KI“ (alte Namen `Local_KI_*.exe`) | Programme beenden, `migrate-to-local-ai.bat` im Programmordner starten, danach `build-all.bat` bzw. die neuen exe aus dem Release. Zieht Einstellungen, Chats und Keys nach `%APPDATA%\Local_AI` um, stellt Autostart, Explorer-Menü und Desktop-Verknüpfung um, löscht die alten exe |
