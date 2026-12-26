# Local AI

**English** · [Deutsch](README.de.md)

**Your own AI on your own PC** – chat, code, translator and image generator. Everything runs locally, no cloud, no account.

Runs on **Windows and Linux** – with an **NVIDIA** graphics card, with **AMD or Intel graphics** (Vulkan, including integrated graphics)
and on the **NPU of AMD Ryzen AI** (FastFlowLM). The manager detects the hardware and installs what fits.

<img src="docs/images/architecture-en.svg" alt="Structure: Local AI Manager with llama-swap, Chat, Translate and the engines" width="900">

> The programs speak English and German: **Settings → General → Language** (automatic = system language).

## The package

| Program                      | Purpose                                            | Windows | Linux |
| ---------------------------- | -------------------------------------------------- | :-----: | :---: |
| **Local AI Manager**   | Tray hub: installs, starts and monitors everything |   ✅   |  ✅   |
| **Local AI Chat**      | Chat with web search, files, images and areas (AI OS) |   ✅   |  🧪  |
| **Local AI Translate** | Translator for selected text, images and documents |   ✅   |  🧪  |
| **ComfyUI-MCP**        | Image tools for the chat and VS Code (58 recipes)  |   ✅   |  🧪  |

✅ works · 🧪 built, not tested yet

Every program has its own version number, shown in the window title (e.g. "Local AI Manager 1.0.0"). When a release has a newer version, the Manager shows it for all three in the status window under **Versions**; a click on the name opens the release. On Windows, a click on **→ … (Update)** replaces that program itself, as with the tools (only on click). It also shows when an update stayed incomplete: **→ Engines (Update)** for Strata, **→ Packages (Update)** for ComfyUI.

## Local AI Manager

Sets everything up and keeps it current. One click on the tray icon shows what the AI is doing.

<img src="docs/images/manager-status-en.png" alt="Status window" width="460">

On Windows a small **fox** shows the same: it sits on the status window, on the taskbar or freely on the desktop, paints while images are made, types during answers and reports errors and new updates in a speech bubble. Drag to move it; what it does on standby is set in **Settings → Fox**; to turn it off: tray menu → **Show the fox** – *new, not tested yet*

### Models

<img src="docs/images/manager-models-en.png" alt="Models window" width="900">

**Load all models in one place:** language, code and image models – search, download, configure, test.

| Engine               | Models                                               | Note                                                                                                                                                             |
| -------------------- | ---------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **llama.cpp**  | GGUF                                                 | NVIDIA (CUDA), AMD/Intel (Vulkan) or CPU only; also RAM + VRAM mixed                                                                                             |
| **Strata**     | code and agents                                      | fast with long context, tunable with one button                                                                                                                  |
| **exllamav3**  | EXL3                                                 | very compact, NVIDIA only                                                                                                                                        |
| **FastFlowLM** | models on the NPU, on Windows also on the Radeon GPU | AMD Ryzen AI 300/400; an NPU model runs next to a model on the graphics, models in the "FastFlowLM" tab of the models window, through llama-swap like all models |
| **Basalt**     | its own .basalt models (MoE, long context)           | NVIDIA Blackwell (RTX 50) only; experts of large MoE models in RAM, video with Qwen models (the manager downloads FFmpeg), models from all providers on Hugging Face in the "Basalt" tab of the models window, through llama-swap like all models – *new, not tested yet* |

- Search **Hugging Face** – with "fits into the graphics card?" before the download; an empty search shows the top list (trending, downloads, likes, newest); the **Image** / **Video** / **Audio** checkboxes show only matching models
- Capabilities at a glance: **Image**, **Video**, **Audio**, tools, thinking – "Video" according to Hugging Face (tags, chat template) or guessed from the mmproj file (Qwen-VL, GLM-4V, InternVL, MiniCPM-V, Gemma 4), llama.cpp gets ffmpeg for it; "Audio" according to the mmproj file (the chat does not send audio yet)
- **LoRA** for llama.cpp models: find matching add-on files (GGUF) on Hugging Face, download them, set the strength – optionally as a separate entry next to the original
- Choose the **mode**: VRAM only · RAM + VRAM · CPU only, rated green/yellow/red
- **Test** measures VRAM, RAM and speed (8k prompt; fast models also 12k + 1k answer) for every mode
- **Several models at once** in VRAM (NVIDIA): a model is only unloaded when a new one no longer fits; ComfyUI stays loaded (~200 MB) and frees its image models only when needed, after the running image – *new, not tested yet*
- **Request parameters** (temperature, thinking …) and **aliases** (the same model with other settings)

### ComfyUI

<img src="docs/images/manager-comfyui-en.png" alt="ComfyUI window" width="900">

- **Recipes** (model + workflow + settings) with a traffic light: does it fit into the VRAM?
- Download missing models with one button, checked by SHA256
- **Characters and styles** as LoRA, also straight from Civitai
- **VS Code configuration** with all set-up models, ready to copy

### Web search (SearXNG)

- Optional, installed like the other tools (**Versions** in the status window), with update and rollback
- Queries several search engines at once, no account; runs with the Manager (port 9296, changeable under **Settings** → **Ports**)
- The chat searches through it automatically, otherwise through DuckDuckGo; the notebook uses it with the API key

## Local AI Chat

<img src="docs/images/chat-table-en.png" alt="Chat with a table and a diagram" width="800">

### Folders and permissions

Per chat you set under **🔐 Permissions** what the AI may do:

<img src="docs/images/chat-folders-en.png" alt="Folders for this chat" width="800">

- **Read only** or **Full access** per folder
- **Ask first**: for everything, for deletes and commands, only for commands, or YOLO – commands that delete something and browser downloads always ask
- Add folders right in the panel (**＋ Add folder …**); the AI can copy, move, zip and unzip
- **Allow terminal commands** – deleted files go to the recycle bin
- **Forbidden commands** (Settings → **Security**): e.g. formatting, mass deletion, shutdown, reading credentials – blocked in every mode, even YOLO; rules can be switched off one by one, own ones with `*` or `re:`
- **Git:** read (status, diff, history) · commit (also create a new repo) · push/pull (also set the server), each **Off**, **Ask** or **Allowed**

### Areas and projects

Your knowledge lives as Markdown in a folder. The AI reads and maintains it itself. The sidebar has an icon column on the left:

| Icon | What                                                                      |
| ---- | ------------------------------------------------------------------------- |
| Chat | chats without knowledge – the AI knows nothing about you and stores nothing |
| Code | code view of the open chat (editor, terminal, files) |
| ComfyUI | create images (only when the image MCP is running)                    |
| Project | project without an area: folder on the PC with its own `AGENTS.md`    |
| Area | any number, e.g. Work, Private: knowledge folder, projects, chats; each with its own icon (line icons for code, docs, servers …) |
| ＋ New | new area or new project                                                |

- **Area:** name, icon, knowledge folder (not set: `hub\<area>` in the data folder), models (**Local AI only** or **Incl. external providers**), memory (**AI suggests, I confirm** or **AI writes itself**)
- **Project:** folder (new or existing) in an area or without one; a Git repo in it is detected
- **＋ New chat** creates the chat where you currently are
- Right-click a chat, project or area: rename, move, settings, delete. You are only asked if content from “Local AI only” could reach external providers
- Right-click a project → **Open in VS Code** (only if VS Code is installed): opens a `.code-workspace` in the project folder, otherwise the folder
- Deleting an area or project: type its name; only the chats are deleted, the folders stay
- Switching from Work/Private/Anonymous (older chat): close the chat, run `Chat\migrate-areas.bat`

| Location in an area   | Contents                                                                         |
| --------------------- | -------------------------------------------------------------------------------- |
| `AGENTS.md`           | entry point: rules and knowledge about you, sent with every chat of the area     |
| more `.md` files      | details the AI reads and extends when needed                                     |
| `.agents\skills`      | skills for this area only                                                        |
| Project               | any folder with its own `AGENTS.md`; the project wins                            |

- **Skills:** general ones (for all chats, including free ones; not set: `hub\.agents\skills`), per area, plus project and user folder (`.agents\skills`, `.claude\skills`)
- If `AGENTS.md` is missing, the AI offers to set it up with you – with a question to click:

<img src="docs/images/chat-ask-en.png" alt="Question with choices" width="800">

### Code view

**Code** in the left rail or button **</> Code** (in a project next to ⚙, at the bottom next to **⌨ Terminal**, or in the file view): a VS Code style editor inside the chat. Works offline.

<img src="docs/images/chat-code-en.png" alt="Code view: editor with before and after, files and chat on the right" width="900">

| What | How |
|---|---|
| Layout | editor in the middle, terminal below, files and chat on the right; draggable splitters, **💬 Chat only** closes it |
| Tabs | preview tabs as in VS Code, `*` = unsaved, **… more** when there are many; right-click a file → **🗂 Open as new tab** |
| AI changes | before and after in the tab: **Allow** / **Deny** before writing, afterwards **↶ Undo all** or single blocks in the margin |
| Git | changed file: compared with the last commit; commit in the history: one tab per file |
| Viewing | images, PDF, Word, Excel as tabs; Markdown and AsciiDoc rendered with **👁 View** |
| Completion | status bar bottom right **✦**: choose a model (local or external provider). Grey suggestion after a typing pause, **Tab** accepts, **Esc** dismisses, **Alt+\\** right away. Local models with FIM tokens (e.g. Qwen Coder) use `/infill`, all others the chat endpoint |
| Comments | type a comment marker (`//`, `#` …) and wait: after code the AI explains that line, alone on a line the function below; doc markers (`///`, `/**`, `"""`) give a full doc comment. Same language as the other comments in the file. The **✦** menu also offers **Automatically: comments only** |

### Features

| Feature            | In short                                                                                                                                                  |
| ------------------ | --------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Display            | Markdown, tables, highlighted code, Mermaid diagrams, light/dark, progress bar while the prompt is read (local models)                                                                                          |
| Long conversations | context usage next to **Send**; from 80 % the model summarizes older history (also in the middle of its work), or manually with the **ring button** next to it; everything stays visible |
| Tools              | web search (the Manager's SearXNG, otherwise DuckDuckGo), read web pages (with links and tables, long pages in parts, PDFs, JavaScript pages via a windowless Edge/Chromium), create images |
| Browser            | **Browser** button: a real browser window with its own profile (cookies, logins) – the AI opens, reads, follows links, scrolls, takes screenshots; typing and buttons only after confirmation, you enter passwords and captchas yourself. Ad blocker uBlock Origin Lite (against malicious ads, updated daily; can be switched off and configured under **Settings → Browser**). Notice at startup if WebView2 is outdated. Windows: WebView2, Linux: Chromium (untested) |
| Protection         | Against hidden instructions on web pages: keys and passwords redacted as [SECRET], nothing secret leaves the PC, web content counts as data only, browser downloads only after confirmation (saved to **Output**) |
| Files              | share folders, read/write with confirmation and diff, terminal commands; in the file panel create folders/files, drag (also from Explorer), edit Markdown in the rendered view (click checkboxes); in the **Changed** tab **↶ Undo** any single step of the AI (later changes stay)|
| Terminal           | **⌨ Terminal** button or the arrow at the bottom (Ctrl+`): a real console as in VS Code – PowerShell, cmd, Git Bash (Linux: bash), several as tabs, colors and tab completion; the **AI** tab shows the AI's commands live and highlighted (Linux untested) |
| Git                | **Git** tab: stage changes per file, commit, fetch/pull/push, history; accounts per server (SSH key, also with passphrase, or token in Git Credential Manager)                   |
| Documents          | PDF, Word, Excel, PowerPoint, OpenDocument: layout-preserving text, tables, pages and charts as images (with vision models); attachments deleted on request; size: images up to 50 MB, videos up to 200 MB, otherwise up to 1 GB |
| Animations         | GIF, animated WebP, MP4, WebM: models with video (🎞) get a video (GIF/WebP converted with ffmpeg, otherwise recorded in the chat), models with image understanding (👁) 12 frames in order |
| Creating files     | Word, Excel (real numbers) and PDF from text and tables; each file as a card in the chat (**Open**, **Save as**, **Show in folder**); stored in the chat's **Output** folder, deleted with the chat |
| Areas              | any number, each with knowledge as Markdown with `AGENTS.md`, maintained by the AI; per area local AI only or also external providers; plus “Chat” without knowledge |
| Projects           | folders with their own `AGENTS.md`, bundle chats and folder shares; remove from the list only or delete with their chats (the folder always stays)        |
| Titles             | the AI names each chat after the first answer (titles you renamed yourself stay)                                                                         |
| Skills             | open format (`SKILL.md`), as in Claude Code, Codex and Cursor; general or per area                                                |
| Helper             | sub-agent in the background (read only): researches, searches folders, evaluates long documents; own model (also an external provider) under **Settings → Sub-agent** |
| Tool loops         | if the AI repeats the same call, it answers without tools; local models get their thinking back, Qwen4 an empty message (**Settings → Local AI Manager**, can be turned off) |
| Questions          | up to 4 questions with choices, a recommendation and a custom answer                                                                                      |
| External providers | also OpenRouter, Ollama, LM Studio and others                                                                                                             |
| Network            | also runs alone on a laptop (just the one exe)                                                                                                            |

## Image generator

**ComfyUI** in the left rail: build the prompt with a few clicks, no prompt writing needed.

<img src="docs/images/image-generator-en.png" alt="Image generator with prompt cards" width="900">

| Step                     | How                                                                                                                              |
| ------------------------ | -------------------------------------------------------------------------------------------------------------------------------- |
| 1. Tap cards             | about 8,000 cards with preview pictures, searchable in German and English (hair, clothes, pose, place, light, style, animals …) |
| 2. Colors and patterns   | put them on a piece of clothing: kimono + red = red kimono                                                                       |
| 3. Characters and styles | your own characters (LoRA) with their own cards per character                                                                    |
| 4. **Create**            | the result lands in the gallery                                                                                                  |

<table>
<tr>
<td width="50%"><img src="docs/images/image-gallery-en.png" alt="Gallery" width="440"></td>
<td width="50%"><img src="docs/images/examples.jpg" alt="Example images" width="440"></td>
</tr>
</table>

- **58 recipes** for anime, scenes, backgrounds, manga, photo and text in images – with a traffic light whether they fit into the graphics card
- **Stickers** with an outline and **animated stickers** (WebP, WEBM, GIF) for WhatsApp and Telegram
- **Telegram stickers as TGS** (vector animation with OmniLottie, from text or an image; not tested yet)
- **Own recipes** entirely in one folder: `recipe.json`, `workflow.json`, optionally `recipe.py` with its own tool (guide: `ComfyUI-MCP/recipes/README.md`, German)
- **Edit, colorize, upscale, paint by numbers** (A5–A3)
- Right click on an image → **Show prompt** restores prompt, seed and cards
- Every PNG carries its generation data (prompt, model, seed, LoRAs) in the common `parameters` entry – readable in other programs; an attached image passes it to the AI in the chat. `ComfyUI-MCP\png-parameters.bat` adds it to older images
- All recipes are also in ComfyUI under **Workflows → Local AI** – to open and build on
- Also via chat: "Create an anime image …" – the model calls the image tools itself

## Local AI Translate

### Live translation – in any program

<img src="docs/images/translate-live-en.png" alt="Select text, Ctrl+C+C, small translation window" width="900">

- The small window stays open, can be moved and has **Copy**, **Replace** (swaps the selection for the translation) and **Open in window**
- **Next selection** and **Live**: every new selection is translated immediately

### Main window

<img src="docs/images/translate-en.png" alt="Main window" width="900">

- The source language is detected, the target language is remembered
- Japanese also as rōmaji; text recognition with Windows OCR or an image model

## Requirements

|                | Windows                                                | Linux                                       |
| -------------- | ------------------------------------------------------ | ------------------------------------------- |
| System         | Windows 10/11 x64                                      | Ubuntu / Debian, amd64                      |
| Graphics       | NVIDIA (CUDA 13) or AMD/Intel (Vulkan), current driver | NVIDIA (CUDA 13/12) or AMD/Intel (Vulkan)   |
| NPU (optional) | AMD Ryzen AI 300/400, driver 32.0.203.311 or newer     | AMD Ryzen AI 300/400, Ubuntu 24.04 or newer |
| Disk space     | about 300 GB, depending on models                      | same                                        |

**What runs on which hardware:**

| Hardware                                                  | What runs                                                |
| --------------------------------------------------------- | -------------------------------------------------------- |
| NVIDIA graphics card                                      | everything: llama.cpp (CUDA), Strata, exllamav3, ComfyUI |
| NVIDIA Blackwell (RTX 50)                                 | additionally Basalt                                      |
| AMD or Intel graphics, also integrated (e.g. Radeon 860M) | llama.cpp with Vulkan; Strata with Radeon RX 7000/9000   |
| AMD Ryzen AI 300/400                                      | additionally small models on the NPU (FastFlowLM)        |
| no suitable graphics                                      | llama.cpp on the CPU                                     |

## Installation

|         | Guide                                             |
| ------- | ------------------------------------------------- |
| Windows | [docs/install-windows.md](docs/install-windows.md) |
| Linux   | [docs/install-linux.md](docs/install-linux.md)     |

## Notes

- Models and LoRAs are covered by their own licenses.
- Third-party components: [docs/third-party-license.md](docs/third-party-license.md) (German)
- License of the own code: [MIT](LICENSE)
- Project on GitHub: [Raychan87/LocalKI_Manager](https://github.com/Raychan87/LocalKI_Manager) · Author's website: [fototour-und-technik.de](https://fototour-und-technik.de/)
