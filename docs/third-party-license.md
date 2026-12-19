# Drittanbieter-Lizenzen

Eigener Code: MIT (`LICENSE`). Hier stehen nur fremde Komponenten, die **im Repo liegen oder in ein Programm eingebaut sind**.
Alles, was der Manager erst auf Wunsch von den Anbietern lädt, steht in der letzten Tabelle.

## Im Repo und in den Programmen

### Chat – Oberfläche (Windows + Linux, in `Chat/ui/lib`, Lizenztexte liegen daneben)

| Komponente | Zweck | Lizenz |
|---|---|---|
| [marked](https://github.com/markedjs/marked) 18.3.0 | Markdown → HTML | MIT, © MarkedJS, Christopher Jeffrey |
| [DOMPurify](https://github.com/cure53/DOMPurify) 3.5.0 | Antworten bereinigen | Apache-2.0 (Wahl aus Apache-2.0 / MPL-2.0), © Cure53 |
| [highlight.js](https://github.com/highlightjs/highlight.js) 11.12.0 | Code einfärben | BSD-3-Clause, © Ivan Sagalaev, Josh Goebel |
| [Asciidoctor.js](https://github.com/asciidoctor/asciidoctor.js) 3.0.4 | AsciiDoc darstellen | MIT, © Dan Allen, Guillaume Grossetie, Anthonny Quérouil |
| [mermaid](https://github.com/mermaid-js/mermaid) 12.4.0 | Diagramme | MIT, © Knut Sveidqvist (enthält u. a. d3, ISC) |
| [xterm.js](https://github.com/xtermjs/xterm.js) 6.0.0 mit @xterm/addon-fit 0.11.0 | Terminal unten im Chat | MIT, © The xterm.js authors, SourceLair, Christopher Jeffrey |
| [Monaco Editor](https://github.com/microsoft/monaco-editor) 0.58.0 | Code-Ansicht im Chat (Editor mit Reitern) | MIT, © Microsoft Corporation; Fremdteile siehe `ThirdPartyNotices.txt` im Ordner `Chat/ui/lib/monaco` |
| [Lucide](https://lucide.dev) (lucide-static 1.94.0, Auswahl von 57 Symbolen) | Symbole für Bereiche, Projekte und die linke Leiste im Chat | ISC, © Lucide Icons and Contributors; Teile aus Feather (MIT), siehe `LICENSE.txt` im Ordner `Chat/ui/lib/lucide` |

### Chat – Windows / Linux

| Komponente | Zweck | Lizenz |
|---|---|---|
| [Microsoft.Web.WebView2](https://www.nuget.org/packages/Microsoft.Web.WebView2) 1.0.4370.26 | Webansicht (Windows; die Laufzeit gehört zu Windows/Edge) | BSD-3-Clause, © Microsoft (Text unten) |
| [Avalonia.Controls.WebView](https://github.com/AvaloniaUI/Avalonia) 12.1.2 | Webansicht (Linux, mit WebKitGTK des Systems) | MIT, © The AvaloniaUI Project |
| [Docnet.Core](https://github.com/GowenGit/docnet) 2.6.0 | angehängte PDFs lesen (Text, Seiten als Bild) | MIT |
| [PDFium](https://pdfium.googlesource.com/pdfium/) (in Docnet.Core) | PDF-Text und -Seiten | BSD-3-Clause, © The PDFium Authors |
| [PDFsharp-MigraDoc](https://github.com/empira/MigraDoc) 6.2.4 (mit PDFsharp 6.2.4) | PDF erzeugen (files_create_document; ab 6.5 AGPL – deshalb bei 6.2.4) | MIT, © empira Software |
| [System.Security.Cryptography.Pkcs](https://github.com/dotnet/runtime) 10.0.16 | Abhängigkeit von PDFsharp (angehoben wegen Sicherheitslücken in 8.0.1) | MIT, © .NET Foundation |

### Translate

| Komponente | Zweck | Lizenz |
|---|---|---|
| [Kawazu](https://github.com/Cutano/Kawazu) 1.1.4 | Japanisch → Rōmaji | MIT, © Cutano |
| [LibNMeCab](https://github.com/komutan/NMeCab) 0.10.x | Lesungen der Kanji | GPL-2.0+ **oder** LGPL-2.1+ – genutzt unter **LGPL-2.1** (Hinweis unten) |
| IPADIC (über LibNMeCab.IpaDicBin) | Wörterbuch | IPADIC-Lizenz, © NAIST/ICOT (Text unten) |
| [Docnet.Core](https://github.com/GowenGit/docnet) 2.6.0 | .NET-Anbindung an PDFium | MIT |
| [PDFium](https://pdfium.googlesource.com/pdfium/) (in Docnet.Core) | PDF-Seiten rendern | BSD-3-Clause, © The PDFium Authors |
| [PDFsharp](https://github.com/empira/PDFsharp) 6.2.4 | PDF schreiben (ab 6.5 AGPL – deshalb bei 6.2.4) | MIT, © empira Software |
| [System.Security.Cryptography.Pkcs](https://github.com/dotnet/runtime) 11.0.0 | Abhängigkeit von PDFsharp | MIT, © .NET Foundation |
| [DocSharp.Binary.Doc](https://github.com/manfromarce/DocSharp) 0.21.0 (+ .Common) | .doc → DOCX | MIT, © Manfredi Marceca (b2xtranslator: BSD-3-Clause, © DIaLOGIKa) |
| [Noto Sans Condensed](https://github.com/notofonts/latin-greek-cyrillic) | Schrift in übersetzten Bildern | SIL OFL 1.1, © The Noto Project Authors (`Translate/Core/Fonts/OFL.txt`) |

### Linux-Oberfläche (Manager, Chat, Translate – per NuGet beim Bauen)

| Komponente | Zweck | Lizenz |
|---|---|---|
| [Avalonia](https://github.com/AvaloniaUI/Avalonia) 12.2.1 (Desktop, Fluent, X11, FreeDesktop, Skia, HarfBuzz) | Fenster, Tray | MIT, © The AvaloniaUI Project |
| [SkiaSharp](https://github.com/mono/SkiaSharp) 3.119 + Skia | Zeichnen, JPEG | MIT, © Microsoft; Skia BSD-3-Clause, © Google |
| [HarfBuzzSharp](https://github.com/mono/SkiaSharp) 8.3 + HarfBuzz | Textsatz | MIT, © Microsoft; HarfBuzz „Old MIT“ |
| [Tmds.DBus.Protocol](https://github.com/tmds/Tmds.DBus) 0.94 | D-Bus (Tray) | MIT, © Tom Deseyn |
| [MicroCom.Runtime](https://github.com/kekekeks/MicroCom) 0.11 | Hilfsbibliothek von Avalonia | MIT |

Die Windows-Fassungen von Manager und Translate (WinForms) binden außer den oben genannten keine Fremdbibliotheken ein.
`build.sh` schaltet die Telemetrie von Avalonia.BuildServices mit `AVALONIA_TELEMETRY_OPTOUT=1` ab; sie wird nicht ausgeliefert.
WebKitGTK kommt als Systempaket (`libwebkit2gtk-4.1-0`), nicht aus dem Repo.

## Wird auf Wunsch geladen (nicht im Repo, nicht im Paket)

Der Manager lädt diese Programme direkt von ihren Anbietern; sie laufen unverändert unter ihrer eigenen Lizenz.

| Komponente | Zweck | Lizenz |
|---|---|---|
| [llama-swap](https://github.com/mostlygeek/llama-swap) | Modell-Umschalter | MIT |
| [llama.cpp](https://github.com/ggml-org/llama.cpp) | GGUF-Modelle | MIT |
| [ComfyUI](https://github.com/comfyanonymous/ComfyUI) + PyTorch | Bilderzeugung | GPL-3.0; PyTorch BSD-3-Clause |
| [ComfyUI-KJNodes](https://github.com/kijai/ComfyUI-KJNodes) | NAG für animierte Sticker (Mund geschlossen) | GPL-3.0 |
| ComfyUI-MooshieTiledDiffusion, ComfyUI_UltimateSDUpscale | Zusatzknoten fürs Hochskalieren | GPL-3.0 |
| [ComfyUI_OmniLottie](https://github.com/smthemex/ComfyUI_OmniLottie) + transformers, accelerate | Rezept omnilottie-tgs_sticker-normal (Telegram-TGS) | Apache-2.0; transformers/accelerate Apache-2.0 |
| [ComfyUI-Detail-Daemon](https://github.com/Jonseed/ComfyUI-Detail-Daemon) + matplotlib | mehr Details (Illustrious) | MIT; matplotlib PSF-basiert |
| [Anima Turbo-LoRA v0.2](https://huggingface.co/circlestone-labs/Anima-Official-LoRAs) | Rezept anima-anime-mobile | CircleStone Labs Non-Commercial (Bilder dürfen kommerziell genutzt werden) |
| [Ultralytics](https://github.com/ultralytics/ultralytics) + ultralytics-thop, opencv-python-headless, polars | Gesichter und Hände erkennen (Bild-MCP), in ComfyUIs Python | Ultralytics **AGPL-3.0**; opencv Apache-2.0; polars MIT |
| [Bingsu/adetailer](https://huggingface.co/Bingsu/adetailer) `face_yolov8s.pt`, `hand_yolov8s.pt` | Erkennungsmodelle für Gesichter und Hände | Apache-2.0 (laut Modellkarte) |
| [ffmpeg](https://ffmpeg.org) | Sticker-Formate; Windows: die DLLs auch für Video bei Basalt (Kopie in `Tools/basalt/bin`) | LGPL/GPL je Build (Windows: Gyan „full_build-shared“, GPL) |
| [Strata](https://github.com/Niko1221/Strata) | Code-/Agenten-Modelle | siehe Projekt |
| [uv](https://github.com/astral-sh/uv) | Python für TabbyAPI, SearXNG und Basalt | Apache-2.0 **oder** MIT, © Astral |
| [SearXNG](https://github.com/searxng/searxng) + Pakete aus dessen `requirements.txt` (u. a. Flask, lxml, curl_cffi) | Websuche für den Chat, vom Manager heruntergeladen, unverändert | SearXNG **AGPL-3.0**; Pakete je eigene Lizenz (BSD, MIT u. a.) |
| [uBlock Origin Lite](https://github.com/uBlockOrigin/uBOL-home) mit seinen Filterlisten (u. a. EasyList, EasyPrivacy, URLhaus) | Werbeblocker im Browser der KI, vom Chat heruntergeladen (höchstens einmal am Tag), unverändert | **GPL-3.0**, © Raymond Hill; Filterlisten je eigene Lizenz (u. a. CC BY-SA 3.0, GPL-3.0, CC0) |
| [TabbyAPI](https://github.com/theroyallab/tabbyAPI) | Server für exllamav3 | AGPL-3.0, © theroyallab |
| [exllamav3](https://github.com/turboderp-org/exllamav3) | EXL3-Modelle | MIT, © turboderp |
| [Basalt](https://github.com/jesdga95/basalt) + Pakete aus dessen `uv.lock` (u. a. numpy, Jinja2, Pillow, pypdf), cuBLAS 13 aus dem CUDA-Paket von llama.cpp | Modelle auf NVIDIA Blackwell, vom Manager heruntergeladen, unverändert | Basalt MIT, © Jesús Gulfo; Pakete je eigene Lizenz (BSD, MIT u. a.); cuBLAS NVIDIA CUDA EULA (weitergebbare Laufzeit) |
| [FFmpeg](https://ffmpeg.org), Build von [FFmpeg-Builds](https://github.com/FFmpeg-Builds/FFmpeg-Builds) („lgpl-shared“) | nur Linux ohne FFmpeg im System: Video für Basalt, Bibliotheken in `Tools/basalt/bin`, unverändert | LGPL-2.1-or-later, © FFmpeg-Entwickler |
| [FastFlowLM](https://github.com/ROCm/FastFlowLM) | Modelle auf der NPU (AMD Ryzen AI) – Powered by FastFlowLM | Programm und Werkzeuge MIT; NPU-Kernel nur als Binärdatei unter der FastFlowLM NPU Binary License (frei, auch kommerziell) |
| [Kartenbilder (danbooru_tag_mochi)](https://github.com/bosen12/danbooru_tag_mochi) | Vorschaubilder der Prompt-Karten, Release `card-art-v14` | **CC BY 4.0** – Nennung: „card art from danbooru_tag_mochi by bosen12“; nur die Bilder, kein Code |
| Attention Couple (Knoten, mitgeliefert unter `ComfyUI-MCP/custom_nodes/attention-couple-ComfyUI`) | zwei Figuren bei Kuss/Umarmung (Bild-MCP) | **GPL-3.0**, von [laksjdjf](https://github.com/laksjdjf/attention-couple-ComfyUI); geändert am 10.12.2026 (verschieden lange Prompts); Lizenztext im selben Ordner |
| Bildmodelle, Videomodelle, LoRAs | Rezepte des Bild-MCP | je Datei in `ComfyUI-MCP/models.json` (`url`, `page`, `license`); u. a. Wan 2.2, AniSora V3.2, OmniLottie (`Lottie_weight.safetensors`, [smthem/OmniLottie-merge](https://huggingface.co/smthem/OmniLottie-merge), Apache-2.0; Quelle in `recipe.json` des Rezepts), RIFE, ToonOut (Apache-2.0/MIT), Personenerkennung RT-DETRv4 (`rt_detr_v4-x-hgnet_fp16`, Comfy-Org/SDPose: MIT, Original RT-DETRs/RT-DETRv4: Apache-2.0); OpenPose-ControlNet `noob-sdxl-controlnet-openpose.fp16` ([Laxhar/noob_openpose](https://huggingface.co/Laxhar/noob_openpose), keine Lizenz angegeben); die Anime-LoRA „Anime Style [WAN 2.2 I2V]“ nur **nicht-kommerziell** |

Die eigenen Skripte `Config/TabbyAPI/tabby-serve.py` und der Knoten `comfyui-toonout` enthalten keinen fremden Code.

## Lizenztexte

### Microsoft.Web.WebView2 (BSD-3-Clause)

```
Copyright (C) Microsoft Corporation. All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are
met:

   * Redistributions of source code must retain the above copyright
notice, this list of conditions and the following disclaimer.
   * Redistributions in binary form must reproduce the above
copyright notice, this list of conditions and the following disclaimer
in the documentation and/or other materials provided with the
distribution.
   * The name of Microsoft Corporation, or the names of its contributors
may not be used to endorse or promote products derived from this
software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

### LibNMeCab (LGPL-2.1)

LibNMeCab wird unverändert als eigene Bibliothek genutzt. Der Quellcode von Local AI Translate liegt in `Translate\`; mit
`Translate\build.bat` bzw. `Translate/build.sh` lässt sich das Programm mit einer eigenen Version von LibNMeCab neu bauen
(Paketversion in `Translate\Core\Local_AI_Translate.Core.csproj`). Unter Linux liegt sie als `LibNMeCab.dll` in
`/opt/local-ai-translate` und lässt sich dort austauschen. Quellcode: https://github.com/komutan/NMeCab

### IPADIC

```
Copyright 2000, 2001, 2002, 2003 Nara Institute of Science
and Technology.  All Rights Reserved.

Use, reproduction, and distribution of this software is permitted.
Any copy of this software, whether in its original form or modified,
must include both the above copyright notice and the following
paragraphs.

Nara Institute of Science and Technology (NAIST),
the copyright holders, disclaims all warranties with regard to this
software, including all implied warranties of merchantability and
fitness, in no event shall NAIST be liable for
any special, indirect or consequential damages or any damages
whatsoever resulting from loss of use, data or profits, whether in an
action of contract, negligence or other tortuous action, arising out
of or in connection with the use or performance of this software.

A large portion of the dictionary entries
originate from ICOT Free Software.  The following conditions for ICOT
Free Software applies to the current dictionary as well.

Each User may also freely distribute the Program, whether in its
original form or modified, to any third party or parties, PROVIDED
that the provisions of Section 3 ("NO WARRANTY") will ALWAYS appear
on, or be attached to, the Program, which is distributed substantially
in the same form as set out herein and that such intended
distribution, if actually made, will neither violate or otherwise
contravene any of the laws and regulations of the countries having
jurisdiction over the User or the intended distribution itself.

NO WARRANTY

The program was produced on an experimental basis in the course of the
research and development conducted during the project and is provided
to users as so produced on an experimental basis.  Accordingly, the
program is provided without any warranty whatsoever, whether express,
implied, statutory or otherwise.  The term "warranty" used herein
includes, but is not limited to, any warranty of the quality,
performance, merchantability and fitness for a particular purpose of
the program and the nonexistence of any infringement or violation of
any right of any third party.

Each user of the program will agree and understand, and be deemed to
have agreed and understood, that there is no warranty whatsoever for
the program and, accordingly, the entire risk arising from or
otherwise connected with the program is assumed by the user.

Therefore, neither ICOT, the copyright holder, or any other
organization that participated in or was otherwise related to the
development of the program and their respective officials, directors,
officers and other employees shall be held liable for any and all
damages, including, without limitation, general, special, incidental
and consequential damages, arising out of or otherwise in connection
with the use or inability to use the program or any product, material
or result produced or otherwise obtained by using the program,
regardless of whether they have been advised of, or otherwise had
knowledge of, the possibility of such damages at any time during the
project or thereafter.  Each user will be deemed to have agreed to the
foregoing by his or her use of the program.

Copyright

The copyright of the program shall be held by ICOT/NAIST.
```
