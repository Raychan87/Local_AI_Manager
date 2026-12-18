# Local AI

[English](README.md) · **Deutsch**

**Eigene KI auf dem eigenen PC** – Chat, Code, Übersetzer und Bildgenerator. Alles lokal, ohne Cloud und ohne Konto.

Läuft unter **Windows und Linux** – mit **NVIDIA**-Grafikkarte, mit **AMD- oder Intel-Grafik** (Vulkan, auch die Grafik im Prozessor)
und auf der **NPU von AMD Ryzen AI** (FastFlowLM). Der Manager erkennt die Hardware selbst und installiert, was dazu passt.

<img src="docs/images/architecture.svg" alt="Aufbau: Local AI Manager mit llama-swap, Chat, Translate und den Engines" width="900">

> Die Programme gibt es auf Deutsch und Englisch: **Einstellungen → Allgemein → Sprache** (Automatisch = Systemsprache).

## Das Paket

| Programm                     | Wofür                                                      | Windows | Linux |
| ---------------------------- | ----------------------------------------------------------- | :-----: | :---: |
| **Local AI Manager**   | Zentrale im Tray: installiert, startet und überwacht alles |   ✅   |  ✅   |
| **Local AI Chat**      | Chat mit Web-Suche, Dateien, Bildern und Zentralen (KI-OS)  |   ✅   |  🧪  |
| **Local AI Translate** | Übersetzer für markierten Text, Bilder und Dokumente      |   ✅   |  🧪  |
| **ComfyUI-MCP**        | Bild-Werkzeuge für Chat und VS Code (58 Rezepte)           |   ✅   |  🧪  |

✅ läuft · 🧪 gebaut, noch ungetestet

Jedes Programm hat eine eigene Versionsnummer, sie steht im Fenstertitel (z. B. „Local AI Manager 1.0.0“). Gibt es im Release eine neue Version, zeigt der Manager das für alle drei im Statusfenster unter **Versionen**; ein Klick öffnet das Release. Unter Windows tauscht **Aktualisieren** die veralteten Programme selbst (nur auf Klick).

## Local AI Manager

Richtet alles ein und hält es aktuell. Ein Klick auf das Tray-Symbol zeigt, was die KI gerade tut.

<img src="docs/images/manager-status.png" alt="Statusfenster" width="460">

### Modelle

<img src="docs/images/manager-models.png" alt="Fenster Modelle" width="900">

**Alle Modelle an einem Ort laden:** Sprachmodelle, Code-Modelle und Bildmodelle – suchen, herunterladen, einstellen, testen.

| Engine               | Modelle                                                    | Besonderheit                                                                                                                                                          |
| -------------------- | ---------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **llama.cpp**  | GGUF                                                       | NVIDIA (CUDA), AMD/Intel (Vulkan) oder nur CPU; auch RAM + VRAM gemischt                                                                                              |
| **Strata**     | Code und Agenten                                           | schnell bei langem Kontext, per Knopf optimierbar                                                                                                                     |
| **exllamav3**  | EXL3                                                       | sehr kompakt, nur NVIDIA                                                                                                                                              |
| **FastFlowLM** | Modelle auf der NPU, unter Windows auch auf der Radeon-GPU | AMD Ryzen AI 300/400; ein NPU-Modell läuft neben einem Modell auf der Grafik, Modelle im Reiter „FastFlowLM“ des Modellfensters, über llama-swap wie alle Modelle |
| **Basalt**     | eigene .basalt-Modelle (MoE, langer Kontext)               | nur NVIDIA Blackwell (RTX 50); Experten großer MoE-Modelle im RAM, Video bei Qwen-Modellen (FFmpeg lädt der Manager mit), Modelle im Reiter „Basalt“ des Modellfensters, über llama-swap wie alle Modelle – *neu, noch ungetestet* |

- Modelle von **Hugging Face** suchen – mit „passt in die Grafikkarte?“ schon vor dem Download; leeres Suchfeld zeigt die Bestenliste (Trends, Downloads, Likes, Neueste); Haken **Bild** / **Video** / **Ton** zeigen nur passende Modelle
- Fähigkeiten auf einen Blick: **Bild**, **Video**, **Ton**, Werkzeuge, Denken – „Video“ laut Hugging Face (Tags, Chat-Vorlage) oder geschätzt an der mmproj-Datei (Qwen-VL, GLM-4V, InternVL, MiniCPM-V, Gemma 4), llama.cpp bekommt dafür ffmpeg; „Ton“ laut mmproj-Datei (der Chat sendet noch keinen Ton)
- **Betriebsart** wählbar: nur VRAM · RAM + VRAM · nur CPU, mit grün/gelb/rot-Bewertung
- **„Testen“** misst VRAM, RAM und Tempo (8k Prompt, schnelle Modelle zusätzlich 12k + 1k Antwort) für jede Betriebsart
- **Anfrage-Parameter** (Temperatur, Denken …) und **Aliase** (dasselbe Modell mit anderen Einstellungen)

### ComfyUI

<img src="docs/images/manager-comfyui.png" alt="Fenster ComfyUI" width="900">

- **Rezepte** (Modell + Workflow + Einstellungen) mit Ampel: passt es in den VRAM?
- Fehlende Modelle per Knopf laden, Prüfung per SHA256
- **Figuren und Stile** als LoRA, auch direkt von Civitai
- **VS-Code-Konfiguration** mit allen eingerichteten Modellen zum Kopieren

### Websuche (SearXNG)

- Optional installierbar wie die anderen Werkzeuge (Statusfenster → **Versionen**), mit Aktualisieren und Zurückspielen
- Fragt mehrere Suchmaschinen zugleich ab, ohne Konto; läuft mit dem Manager (Port 9296, unter **Einstellungen** → **Ports** änderbar)
- Der Chat sucht automatisch darüber, sonst über DuckDuckGo; das Notebook nutzt es mit dem API-Key

## Local AI Chat

<img src="docs/images/chat-table.png" alt="Chat mit Tabelle und Diagramm" width="800">

### Ordner und Berechtigungen

Pro Chat legst du unter **🔐 Rechte** fest, was die KI darf:

<img src="docs/images/chat-folders.png" alt="Ordner für diesen Chat" width="800">

- **Nur lesen** oder **Vollzugriff** je Ordner
- **Rückfrage:** bei allem, bei Löschen und Befehlen, nur bei Befehlen oder YOLO – Befehle, die etwas löschen, und Downloads im Browser fragen immer
- Ordner direkt im Panel hinzufügen (**＋ Ordner hinzufügen …**); die KI kann kopieren, verschieben, ZIPs packen und entpacken
- **Befehle im Terminal erlauben** – Gelöschtes kommt in den Papierkorb
- **Git:** Lesen (Status, Diff, Historie) · Commit (auch neues Repo anlegen) · Push/Pull (auch Server setzen), je **Aus**, **Fragen** oder **Erlaubt**

### Zentralen (KI-OS)

Dein Wissen liegt als Markdown in einem Ordner. Die KI liest und pflegt ihn selbst. Es gibt zwei getrennte Zentralen:

| Bereich     | Zentrale                     | Ohne Angabe im Datenordner |
| ----------- | ---------------------------- | -------------------------- |
| 💼 Work      | Wissen und Skills für Arbeit | `hub\work`                 |
| 🏠 Privat    | Wissen und Skills für Privat | `hub\private`              |
| 🔒 Anonym    | keine – die KI weiß nichts über dich und speichert nichts | – |

- Den Bereich wählst du je Chat unten neben **Helfer**; nach der ersten Nachricht ist er fest – nur ein anonymer Chat kann noch zu Work oder Privat werden
- Neue Chats sind **Anonym**; in einem Projekt legt das Projekt den Bereich fest
- Die Seitenleiste trennt die Chats nach **Projekte**, **Work**, **Privat** und **Anonym** (mit `+`/`−` auf- und zuklappbar), darin nach Datum
- Chat in einem Projekt: Projekt anklicken, dann oben **Neuer Chat**; neues Projekt über **+ Anlegen**

| Ort in einer Zentrale   | Inhalt                                                                                   |
| ----------------------- | ---------------------------------------------------------------------------------------- |
| `AGENTS.md`             | Einstieg: Regeln und Wissen über dich, geht jedem Chat des Bereichs mit                  |
| weitere `.md`-Dateien   | Details, die die KI bei Bedarf liest und ergänzt                                         |
| `.agents\skills`        | Skills nur für diesen Bereich                                                             |
| Projekt                 | beliebiger Ordner mit eigener `AGENTS.md`; Projekt geht vor                               |

- **Skills:** allgemeine (für alle Chats, auch anonyme; ohne Angabe `hub\.agents\skills`), Work, Privat, dazu Projekt und Benutzerordner (`.agents\skills`, `.claude\skills`)
- Fehlt die `AGENTS.md`, bietet die KI an, sie mit dir einzurichten – per **Rückfrage** zum Anklicken:

<img src="docs/images/chat-ask.png" alt="Rückfrage mit Auswahl" width="800">

### Funktionen

| Funktion         | Kurz                                                                                                                                                              |
| ---------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Darstellung      | Markdown, Tabellen, Code mit Farben, Mermaid-Diagramme, Hell/Dunkel, Balken beim Lesen des Prompts (lokale Modelle)                                                                                               |
| Langer Verlauf   | Füllstand des Kontexts neben **Senden**; ab 80 % fasst das Modell den älteren Verlauf zusammen (auch mitten in der Arbeit), von Hand mit dem **Kreis-Knopf** daneben; sichtbar bleibt alles |
| Werkzeuge        | Web-Suche (SearXNG des Managers, sonst DuckDuckGo), Webseiten lesen (mit Links und Tabellen, lange Seiten in Teilen, PDFs, Seiten mit JavaScript über Edge/Chromium ohne Fenster), Bilder erzeugen |
| Browser          | Knopf **Browser**: echtes Browserfenster mit eigenem Profil (Cookies, Anmeldungen) – die KI öffnet, liest, klickt Links, blättert, macht Bildschirmfotos; Tippen und Knöpfe nur nach Bestätigung, Passwörter und Captchas gibst du selbst ein. Werbeblocker uBlock Origin Lite (gegen bösartige Werbung, täglich aktuell; abschaltbar und einstellbar unter **Einstellungen → Browser**). Hinweis beim Start, wenn WebView2 veraltet ist. Windows: WebView2, Linux: Chromium (ungetestet) |
| Schutz           | Gegen versteckte Anweisungen auf Webseiten: Keys und Passwörter als [GEHEIM] geschwärzt, nichts Geheimes geht nach draußen, Web-Inhalte gelten nur als Daten, Downloads des Browsers nur nach Rückfrage (landen in „Ausgabe“) |
| Dateien          | Ordner freigeben, lesen/schreiben mit Rückfrage und Diff, Terminal-Befehle; im Dateibereich Ordner/Dateien anlegen, ziehen (auch aus dem Explorer), Markdown in der Ansicht bearbeiten (Haken anklicken)|
| Terminal         | Knopf **⌨ Terminal** oder Pfeil unten (Strg+Ö): echte Konsole wie in VS Code – PowerShell, cmd, Git Bash (Linux: bash), mehrere als Reiter, Farben und Tab-Vervollständigung; Reiter **KI** zeigt die Befehle der KI live und hervorgehoben (Linux ungetestet) |
| Git              | Reiter **Git**: Änderungen je Datei vormerken, Commit, Fetch/Pull/Push, Historie; Konten je Server (SSH-Schlüssel oder Token im Git Credential Manager)          |
| Dokumente        | PDF, Word, Excel, PowerPoint, OpenDocument: Text spaltentreu, Tabellen, Seiten und Grafiken als Bild (bei Modellen mit Bildverständnis); Anhänge löschen auf Zuruf; Größe: Bilder bis 50 MB, Videos bis 200 MB, sonst bis 1 GB |
| Animationen      | GIF, animiertes WebP, MP4, WebM: Modelle mit Video (🎞) bekommen ein Video (GIF/WebP umgewandelt mit ffmpeg, sonst im Chat aufgenommen), Modelle mit Bildverständnis (👁) 12 Einzelbilder in zeitlicher Reihenfolge |
| Dateien erzeugen | Word, Excel (rechnende Zahlen) und PDF aus Text und Tabellen; jede Datei als Karte im Chat (Öffnen, Speichern unter, Im Ordner zeigen); Ablage im Ordner „Ausgabe“ des Chats, wird mit dem Chat gelöscht |
| Zentralen        | Work und Privat getrennt, je Wissen als Markdown mit `AGENTS.md`, von der KI gepflegt; Chats je Bereich Work, Privat oder Anonym                                    |
| Projekte         | Ordner mit eigener `AGENTS.md`, Chats und Ordner-Freigaben bündeln; löschen nur aus der Liste oder samt Chats (der Ordner bleibt immer)                            |
| Titel            | Die KI gibt jedem Chat nach der ersten Antwort einen passenden Titel (selbst umbenannte bleiben)                                                                  |
| Skills           | offenes Format (`SKILL.md`), wie bei Claude Code, Codex und Cursor; allgemein, nur Work oder nur Privat                                                          |
| Helfer           | Sub-Agent im Hintergrund (nur lesen): recherchiert, durchsucht Ordner, wertet lange Dokumente aus; eigenes Modell (auch externer Anbieter) unter **Einstellungen → Sub-Agent** |
| Rückfragen       | bis zu 4 Fragen mit Auswahl, Empfehlung und eigener Antwort                                                                                                       |
| Externe Anbieter | zusätzlich OpenRouter, Ollama, LM Studio u. a.                                                                                                                   |
| Netz             | läuft auch allein auf dem Notebook (nur die eine exe)                                                                                                            |

## Bilder-Generator

Der Reiter **Bilder** im Chat: Prompt per Klick zusammenstellen, kein Englisch nötig.

<img src="docs/images/image-generator.png" alt="Bilder-Generator mit Prompt-Karten" width="900">

| Schritt              | So                                                                                                                        |
| -------------------- | ------------------------------------------------------------------------------------------------------------------------- |
| 1. Karten antippen   | rund 8 000 Karten mit Vorschaubild, deutsch und englisch durchsuchbar (Haare, Kleidung, Pose, Ort, Licht, Stil, Tiere …) |
| 2. Farben und Muster | auf ein Kleidungsstück legen: Kimono + Rot = roter Kimono                                                                |
| 3. Figuren und Stile | eigene Figuren (LoRA) mit eigenen Karten je Figur                                                                         |
| 4. „Erzeugen“      | Ergebnis landet in der Galerie                                                                                            |

<table>
<tr>
<td width="50%"><img src="docs/images/image-gallery.png" alt="Galerie" width="440"></td>
<td width="50%"><img src="docs/images/examples.jpg" alt="Beispielbilder" width="440"></td>
</tr>
</table>

- **58 Rezepte** für Anime, Szenen, Hintergründe, Manga, Foto und Text im Bild – mit Ampel, ob sie in die Grafikkarte passen
- **Sticker** mit Rand und **animierte Sticker** (WebP, WEBM, GIF) für WhatsApp und Telegram
- **Telegram-Sticker als TGS** (Vektor-Animation mit OmniLottie, aus Text oder Bild; noch ungetestet)
- **Eigene Rezepte** komplett in einem Ordner: `recipe.json`, `workflow.json`, optional `recipe.py` mit eigenem Werkzeug (Anleitung: `ComfyUI-MCP/recipes/README.md`)
- **Bearbeiten, Kolorieren, Hochskalieren, Malen nach Zahlen** (A5–A3)
- Rechtsklick auf ein Bild → **„Prompt anzeigen“** übernimmt Prompt, Seed und Karten wieder
- Jedes PNG trägt seine Erzeugungsdaten (Prompt, Modell, Seed, LoRAs) im üblichen `parameters`-Eintrag – lesbar in anderen Programmen; ein angehängtes Bild gibt sie der KI im Chat mit. Ältere Bilder rüstet `ComfyUI-MCP\png-parameters.bat` nach
- Alle Rezepte stehen auch in ComfyUI unter **Workflows → Local AI** – zum Öffnen und Weiterbauen
- Auch per Chat: „Erzeuge ein Anime-Bild …“ – das Modell ruft die Bild-Werkzeuge selbst auf

## Local AI Translate

### Live übersetzen – in jedem Programm

<img src="docs/images/translate-live.png" alt="Text markieren, Strg+C+C, kleines Übersetzungsfenster" width="900">

- Das kleine Fenster bleibt offen, ist verschiebbar und hat **Kopieren**, **Ersetzen** (ersetzt die Markierung durch die Übersetzung) und **Im Fenster öffnen**
- **Nächste Markierung** und **Live**: jede neue Markierung wird sofort übersetzt

### Hauptfenster

<img src="docs/images/translate.png" alt="Hauptfenster" width="900">

- Eingangssprache wird erkannt, die Zielsprache bleibt gespeichert
- Japanisch auch als Rōmaji; Texterkennung per Windows-OCR oder Bildmodell

## Voraussetzungen

|                | Windows                                                             | Linux                                         |
| -------------- | ------------------------------------------------------------------- | --------------------------------------------- |
| System         | Windows 10/11 x64                                                   | Ubuntu / Debian, amd64                        |
| Grafik         | NVIDIA (CUDA 13) oder AMD/Intel (Vulkan), jeweils aktueller Treiber | NVIDIA (CUDA 13/12) oder AMD/Intel (Vulkan)   |
| NPU (optional) | AMD Ryzen AI 300/400, Treiber ab 32.0.203.311                       | AMD Ryzen AI 300/400, Ubuntu 24.04 oder neuer |
| Platz          | ca. 300 GB, je nach Modellen                                        | wie Windows                                   |

**Was mit welcher Hardware läuft:**

| Hardware                                                      | Was läuft                                           |
| ------------------------------------------------------------- | ---------------------------------------------------- |
| NVIDIA-Grafikkarte                                            | alles: llama.cpp (CUDA), Strata, exllamav3, ComfyUI  |
| NVIDIA Blackwell (RTX 50)                                     | zusätzlich Basalt                                    |
| AMD- oder Intel-Grafik, auch im Prozessor (z. B. Radeon 860M) | llama.cpp mit Vulkan; Strata mit Radeon RX 7000/9000 |
| AMD Ryzen AI 300/400                                          | zusätzlich kleine Modelle auf der NPU (FastFlowLM)  |
| keine passende Grafik                                         | llama.cpp auf der CPU                                |

## Installation

|         | Anleitung                                               |
| ------- | ------------------------------------------------------- |
| Windows | [docs/install-windows.de.md](docs/install-windows.de.md) |
| Linux   | [docs/install-linux.de.md](docs/install-linux.de.md)     |

## Hinweise

- Für Modelle und LoRAs gelten deren eigene Lizenzen.
- Fremdkomponenten: [docs/third-party-license.md](docs/third-party-license.md)
- Lizenz des eigenen Codes: [MIT](LICENSE)
- Projekt auf GitHub: [Raychan87/LocalKI_Manager](https://github.com/Raychan87/LocalKI_Manager) · Webseite des Autors: [fototour-und-technik.de](https://fototour-und-technik.de/)
