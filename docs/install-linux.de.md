# Installation – Linux

[English](install-linux.md) · **Deutsch** · [Windows](install-windows.de.md)

> Die Programme gibt es auf Deutsch und Englisch: **Einstellungen → Allgemein → Sprache** (Automatisch = Systemsprache).

> 🧪 **Die Linux-Fassung ist gebaut, aber noch nicht auf einem Linux-Rechner getestet.** Der Manager kann installieren und starten; die Fenster *Modelle* und *ComfyUI* gibt es auch unter Linux.

<img src="images/install-steps.svg" alt="Ablauf: Herunterladen, Starten, Einrichten, Modelle laden" width="900">

## 1. Voraussetzungen

| Was | Hinweis |
|---|---|
| Ubuntu oder Debian, amd64 | GNOME, KDE, XFCE, Cinnamon …; X11 und Wayland |
| NVIDIA-Treiber (empfohlen) | der Manager wählt llama.cpp mit CUDA 13 oder 12.8, ohne NVIDIA mit Vulkan (AMD, Intel), ohne Grafik die CPU-Version |
| AMD Ryzen AI 300/400 (optional) | NPU für kleine Modelle über **FastFlowLM**; Installation per apt mit sudo (NPU-Treiber, XRT), Ubuntu 24.04 oder neuer |
| `git`, `python3`, `python3-venv` | für ComfyUI und den ComfyUI-MCP (`sudo apt install git python3 python3-venv`) |
| `ffmpeg` | für animierte Sticker und Video bei Basalt-Modellen (`sudo apt install ffmpeg`) |
| Speicherplatz | ca. 300 GB bei allen Modellen |

Die Pakete bringen die .NET-Laufzeit mit. Es muss nichts weiter installiert werden.

## 2. Pakete installieren

Die `.deb`-Dateien aus dem [Release](https://github.com/Raychan87/LocalKI_Manager/releases) laden (oder selbst bauen: `Manager/build.sh`, `Chat/build.sh`, `Translate/build.sh`) und installieren:

```bash
sudo apt install ./local-ai-manager_<Version>_amd64.deb
sudo apt install ./local-ai-chat_<Version>_amd64.deb         # optional
sudo apt install ./local-ai-translate_<Version>_amd64.deb    # optional
```

| Paket | Programm | Installiert nach | Empfohlen dazu |
|---|---|---|---|
| `local-ai-manager` | Manager | `/opt/local-ai-manager` | `git`, `python3-venv`, `ffmpeg`, `libnotify-bin` |
| `local-ai-chat` | Chat | `/opt/local-ai-chat` | `libwebkit2gtk-4.1-0`, `fonts-noto-color-emoji`; empfohlen `chromium` (Knopf **Browser**), `git` (Reiter **Git**; HTTPS-Tokens brauchen einen `credential.helper`, ungetestet) |
| `local-ai-translate` | Translate | `/opt/local-ai-translate` | `tesseract-ocr`, `tesseract-ocr-deu`, `tesseract-ocr-eng`, `fonts-noto-cjk`, `libnotify-bin` |

Alle drei stehen danach im Startmenü und als Befehl (`local-ai-manager` …).

## 3. Erster Start des Managers

`local-ai-manager` starten.

| Schritt | Ergebnis |
|---|---|
| Datenordner | Abfrage, Standard `~/Local_AI` |
| Konfiguration | `Config/llama-swap/config.yaml` aus der Linux-Vorlage |
| API-Key | zufälliger Key, einmal angezeigt; gespeichert in `Data/keys.json` (Rechte 600) |
| Einrichtungsdialog | Haken setzen, der Manager lädt die Programme |

Der Einrichtungsdialog bietet an:

| Programm | Pflicht | Wofür |
|---|:-:|---|
| **llama-swap** | ✅ | eine Adresse für alle Modelle |
| **llama.cpp** | | GGUF-Modelle (Variante nach Treiber) |
| **ComfyUI** | | Bilder und Sticker (`git clone` mit eigener Python-Umgebung, PyTorch mit CUDA) |
| **Strata** | | Code- und Agenten-Modelle (über dessen `install.sh`) |
| **exllamav3** | | EXL3-Modelle, nur NVIDIA |
| **FastFlowLM** | | kleine Modelle auf der NPU, nur AMD Ryzen AI 300/400 |
| **Basalt** | | .basalt-Modelle, nur NVIDIA Blackwell (RTX 50); lädt cuBLAS 13 und Python (uv) mit – *noch ungetestet* |
| **SearXNG** | | Websuche für den Chat ohne Konto (eigene Python-Umgebung per uv; unter Linux ungetestet) |

Nachholen und aktualisieren: Statusfenster → **Versionen**.

> Ohne Tray-Symbol (GNOME auf Debian) ist das Statusfenster das Hauptfenster; **☰ Menü** öffnet das Tray-Menü, Schließen minimiert nur. Beenden: **Beenden (KI wird gestoppt)**.

## 4. Modelle

Statusfenster → **Modelle** (oder Menü → **Modelle …**): wie unter Windows ein Reiter je Engine (llama.cpp, Strata, exllamav3).
Modelle von Hugging Face suchen und herunterladen, GGUF-Dateien bzw. EXL3-Ordner übernehmen, Kontext, KV-Cache und Betriebsart
(nur VRAM, RAM + VRAM, nur CPU) einstellen, Speicherbedarf schätzen und mit **Testen** messen.

Statusfenster → **ComfyUI** (oder Menü → **ComfyUI – Rezepte …**, nur mit installiertem ComfyUI): Rezepte, Bildmodelle, Figuren
und Extras des ComfyUI-MCP wie unter Windows. Fehlende Bildmodelle laden, Prüfsummen prüfen, LoRAs von Civitai als Figur oder Extra
anlegen. **+ LoRA-Datei …** richtet eine Figur aus einer eigenen LoRA ein; das Skript fragt im Terminalfenster nach Name und Auslösern.

| Was | Wohin | So |
|---|---|---|
| GGUF-Modelle | `~/Local_AI/Data/Models/llama.cpp/<Modell>/` | Fenster **Modelle** → llama.cpp |
| EXL3-Modelle | `~/Local_AI/Data/Models/exl3/` | Fenster **Modelle** → exllamav3 |
| Strata-Modelle | Strata-Launcher | Preset speichern, der Manager trägt es ein |
| NPU-Modelle | **Modelle …** → Reiter **FastFlowLM** (oder Menü → **NPU-Modelle (FastFlowLM) …**) | „+ Modell laden …“ zeigt den Katalog von FastFlowLM; Größe wählen, „Herunterladen & eintragen“. Der Manager trägt das Modell als „[FLM-NPU] …“ in llama-swap ein – erreichbar über dieselbe API wie alle Modelle. Name, Kontext, Entladen nach und Anfrage-Parameter lassen sich dort einstellen, „Testen“ misst das Tempo. |
| Basalt-Modelle | **Modelle …** → Reiter **Basalt** (nur mit NVIDIA Blackwell) | „+ Modell laden …“ sucht auf Hugging Face nach Basalt-Repos aller Anbieter (auch per Adresse); Repo, .basalt-Datei und Kontext wählen – die Liste zeigt, bis zu welchem Kontext jede Datei passt –, herunterladen. Die Datei liegt danach in `Data/Models/basalt`, der Manager trägt sie als „[Basalt] …“ in llama-swap ein. Name, Bild, Kontext und Entladen nach lassen sich dort einstellen – *noch ungetestet* |
| LoRA für ein GGUF-Modell | **Modelle …** → Reiter *llama.cpp* → Zeile **LoRA** | **suchen …** zeigt LoRAs (GGUF) zum Grundmodell und ob sie passen; „Laden als eigener Eintrag“ lässt das Original unverändert. Ablage: `Data/Models/llama.cpp/lora` |
| Bildmodelle | `~/Local_AI/Tools/ComfyUI/ComfyUI/models/` | Fenster **ComfyUI** → Modelle (Quellen in `ComfyUI-MCP/models.json`) |

Gelöschte Dateien landen über `gio trash` im Papierkorb.

## 5. Chat und Translate

| Programm | Start | Erste Einstellung |
|---|---|---|
| **Chat** | Startmenü oder `local-ai-chat` | Server `127.0.0.1`, Key aus dem Manager (**API-Key kopieren**) |
| **Translate** | Startmenü oder `local-ai-translate` | Modell wählen (Einstellungen → *Modell & Sprachen*) |

Unterschiede zu Windows: Translate liest Bilder nur per **Strg+V** oder Ziehen ins Fenster (Texterkennung mit Tesseract), und es gibt kein Tastenkürzel für markierten Text.

## 6. Clients

| Client | Einstellung |
|---|---|
| VS Code Copilot | Menü → **VS-Code-Konfiguration …** zeigt die Modell-Einträge; Adresse `http://127.0.0.1:9292/v1`, Key aus dem Manager |
| Bild-Werkzeuge | MCP-Adresse `http://127.0.0.1:9294/mcp` – gleicher Eintrag wie in der [Windows-Anleitung](install-windows.de.md#6-vs-code-und-andere-clients) |

> Der ComfyUI-MCP für Linux ist noch nicht fertig (siehe Hinweis oben).

## 7. Zugriff von einem anderen Rechner

```bash
sudo ufw allow 9292/tcp   # llama-swap (Modelle)
sudo ufw allow 9294/tcp   # ComfyUI-MCP
sudo ufw allow 9296/tcp   # SearXNG (Websuche des Chats)
```

Auf dem anderen Rechner: Server = IP des PCs, Key = derselbe.

Port belegt? Manager → **Einstellungen** → **Ports** (llama-swap, ComfyUI-MCP, SearXNG; ungetestet). Chat und Translate auf dem PC übernehmen die Ports von selbst; VS Code, andere Rechner und `ufw` von Hand anpassen.

## 8. Test

| Test | Erwartung |
|---|---|
| `local-ai-manager` | Statusfenster, LED grün |
| Browser: `http://127.0.0.1:9292/ui` | llama-swap-Oberfläche (Anmeldung mit dem API-Key; den legt das Tray-Menü 60 s in die Zwischenablage) |
| Chat: „Übersetze ins Deutsche: good morning“ | Antwort nach wenigen Sekunden |

## Probleme

| Problem | Lösung |
|---|---|
| Kein Tray-Symbol | GNOME braucht die AppIndicator-Erweiterung (Ubuntu hat sie, Debian nicht) – sonst **☰ Menü** nutzen |
| Chat startet nicht | `libwebkit2gtk-4.1-0` und `libgtk-3-0` installieren |
| Chat: „Kein Browser gefunden“ | `sudo apt install chromium` (Debian) bzw. `sudo snap install chromium` (Ubuntu) |
| Translate liest kein Bild | `tesseract-ocr` und die Sprachpakete installieren |
| Programme bekommen den Key nicht | im Manager **Einstellungen …** → *Zugangsschlüssel* bzw. **API-Key kopieren** |
| Kein Zugang zu einem Hugging-Face-Repo, obwohl der Token gesetzt ist | Repo ist geschützt: auf seiner Seite Zugang anfordern bzw. Lizenz bestätigen. Bei einem *fine-grained*-Token zusätzlich das Recht „Read access to contents of all public gated repos you can access“ setzen |
| Fehler suchen | Protokolle im Datenordner unter `Data/Logs` (Standard `~/Local_AI/Data/Logs`): `manager.log`, `chat.log`, `translate.log` (nur bei Warnungen und Fehlern, mit den Abläufen davor; `manager.log` hält zudem Eintragen/Entfernen von Modellen und Papierkorb fest) |
| Umstieg von „Local KI“ (Pakete `local-ki-*`) | Programme beenden, `./migrate-to-local-ai.sh` aus dem Repo starten (ohne sudo), danach die neuen Pakete installieren – apt entfernt die alten. Zieht Einstellungen, Chats und Keys nach `~/.config/Local_AI` und den Datenordner `~/LocalKI` nach `~/Local_AI` um; Strata-Presets mit dem alten Pfad neu anlegen (das Skript nennt sie) |
