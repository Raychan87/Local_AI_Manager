# Installation – Windows

**English** · [Deutsch](install-windows.de.md) · [Linux](install-linux.md)

> The programs speak English and German: **Settings → General → Language** (automatic = system language).

<img src="images/install-steps-en.svg" alt="Steps: download, start, set up, load models" width="900">

## 1. Requirements

| What | Note |
|---|---|
| Windows 10/11, 64-bit | |
| Graphics with a **current driver** | NVIDIA: llama.cpp with CUDA 13. AMD or Intel (also integrated, e.g. Radeon 860M): llama.cpp with Vulkan. Neither: CPU build. The manager detects this itself. |
| AMD Ryzen AI 300/400 (optional) | NPU for small models via **FastFlowLM**; NPU driver 32.0.203.311 or newer, admin rights for the installation |
| Disk space | about 300 GB with all models (Strata ~95 GB, image models ~80 GB) |
| Visual C++ Redistributable x64 | only if ComfyUI fails with a `c10.dll` error: <https://aka.ms/vc14/vc_redist.x64.exe> |
| WebView2 runtime | only for the chat, already part of Windows 10/11 |
| Git for Windows (optional) | only for Git in the chat (**Git** tab, the AI's Git tools): <https://git-scm.com/download/win>; HTTPS tokens are kept by its Git Credential Manager |

The programs are standalone `.exe` files. No .NET installation is needed.

## 2. Download

1. Create a folder, e.g. `D:\Local_AI` (any location, all paths are relative).
2. Put these files from the [release](https://github.com/Raychan87/LocalKI_Manager/releases) into it:

| File | Program |
|---|---|
| `Local_AI_Manager.exe` | Manager (required) |
| `Local_AI_Chat.exe` | Chat |
| `Local_AI_Translate.exe` | Translator |

3. That is all: the Manager brings the templates and the ComfyUI-MCP (`ComfyUI-MCP\`) with it and creates them on start. To update, replace the `.exe` files; your own characters, extras and `*.local.json` stay, replaced files are kept in `Data\Backup\`.

> Build it yourself: `Manager\build.bat`, `Chat\build.bat`, `Translate\build.bat` (need the .NET 10 SDK).

## 3. First start

Start `Local_AI_Manager.exe`. The manager does this automatically:

| Step | Result |
|---|---|
| Create folders | `Tools\`, `Data\Models`, `Data\Images`, `Data\Logs` … |
| Configuration | `Config\llama-swap\config.yaml` from the template |
| API key | random key as the environment variable `LLAMA_SWAP_KEY`, shown once and copied |
| Setup dialog | you tick boxes, the manager downloads the programs |

The setup dialog offers:

| Program | Required | Purpose |
|---|:-:|---|
| **llama-swap** | ✅ | one address for all models |
| **llama.cpp** | | GGUF models |
| **ComfyUI** | | images and stickers (about 2 GB) |
| **ffmpeg** | | animated stickers; video for Basalt models (the manager copies its DLLs to `Tools\basalt\bin`) |
| **Strata** | | code and agent models |
| **exllamav3** | | EXL3 models, NVIDIA only (about 6 GB) |
| **FastFlowLM** | | small models on the NPU, AMD Ryzen AI 300/400 only |
| **Basalt** | | .basalt models, NVIDIA Blackwell (RTX 50) only; also downloads cuBLAS 13 and Python (uv) – *not tested yet* |
| **SearXNG** | | web search for the chat without an account (about 150 MB), runs with the Manager |

The manager offers ComfyUI and exllamav3 only with an NVIDIA card, FastFlowLM only with a suitable NPU. GGUF models are stored in one folder per model under `Data\Models\llama.cpp` (the manager moves older loose files from `Data\Models` there at startup), FastFlowLM models in `Data\Models\flm\models` (user variable `FLM_MODEL_PATH` = `Data\Models\flm`); the manager offers to move existing models from `%USERPROFILE%\.flm\models`.
Add them later: status window → **Versions** → "missing → install".

<img src="images/manager-status-en.png" alt="Status window" width="480">

> Running programs (VS Code, Copilot CLI) only see a new key after a restart.

## 4. Load models

| What | Where | How |
|---|---|---|
| Language models (GGUF) | tray → **Models …** → tab *llama.cpp* | **+ Hugging Face …**: search, pick a variant, download – the manager adds the model |
| LoRA for a GGUF model | **Models …** → tab *llama.cpp* → row **LoRA** | **search …** lists LoRAs (GGUF) for the base model and whether they fit; "Download as separate entry" leaves the original unchanged. Stored in `Data/Models/llama.cpp/lora` |
| EXL3 models | tab *exllamav3* | same, one variant per bit level |
| Code models | tab *Strata* or tray → *Strata models …* | load a model in the Strata launcher and save it as a preset; the manager adds it automatically |
| NPU models | **Models …** → tab **FastFlowLM** (or tray → **NPU models (FastFlowLM) …**) | "+ Load model …" shows the FastFlowLM catalog; pick a size, "Download & add". The manager adds the model to llama-swap as "[FLM-NPU] …" or – families ending in "-oga-hipep", which run on the Radeon GPU – as "[FLM-GPU] …", reachable through the same API as every model. Name, context, unload time and request parameters can be set there; "Test" measures the speed. An NPU model stays loaded next to a GPU model; FLM GPU models share the graphics with llama.cpp and ComfyUI. |
| Basalt models | **Models …** → tab **Basalt** (NVIDIA Blackwell only) | "+ Load model …" searches Hugging Face for Basalt repos from all providers (or by address); pick a repo, a .basalt file and the context – the list shows up to which context each file fits –, download. The file is then stored in `Data/Models/basalt`, the manager adds it to llama-swap as "[Basalt] …". Name, image, context and unload time can be set there – *not tested yet* |
| Image models | tray → **ComfyUI - Recipes …** | **Load all missing** or per recipe |

<img src="images/manager-models-en.png" alt="Models window" width="800">

The manager shows before the download whether a model fits into the graphics card (green/yellow/red).
For downloads that need a login: tray → **Settings …** → *Access keys* (Hugging Face, Civitai).

## 5. Chat and Translate

| Program | Start | First setting |
|---|---|---|
| **Chat** | `Local_AI_Chat.exe` or tray → *Open Chat* | nothing needed on the PC |
| **Translate** | `Local_AI_Translate.exe` | choose a model (Settings → *Model & languages*) |

Translate shortcuts: **Ctrl+C+C** (text), **Ctrl+Alt+O** (screen region).

## 6. VS Code and other clients

| Client | Setting |
|---|---|
| VS Code Copilot | tray → **VS Code configuration …** shows the model entries to copy |
| Any OpenAI client | address `http://127.0.0.1:9292/v1`, key = `LLAMA_SWAP_KEY` |
| Image tools in VS Code | `Ctrl+Shift+P` → *MCP: Open User Configuration*, entry below |

```json
{
  "inputs": [
    { "type": "promptString", "id": "lokalki-key", "description": "API key (LLAMA_SWAP_KEY)", "password": true }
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

Template: `Config\VSCode\mcp.json.vorlage`. Copilot CLI: `%USERPROFILE%\.copilot\mcp-config.json` with `"headers": { "Authorization": "Bearer ${LLAMA_SWAP_KEY}" }`.

## 7. Access from a laptop

Once on the PC, as administrator (PowerShell):

```powershell
netsh advfirewall firewall add rule name="Local_AI llama-swap" dir=in action=allow protocol=TCP localport=9292
netsh advfirewall firewall add rule name="Local AI ComfyUI-MCP" dir=in action=allow protocol=TCP localport=9294
netsh advfirewall firewall add rule name="Local AI SearXNG" dir=in action=allow protocol=TCP localport=9296
```

| Port | Service |
|---|---|
| 9292 | llama-swap (models) |
| 9294 | ComfyUI-MCP |
| 9296 | SearXNG (chat web search; from the notebook only with the API key) |
| 9297 | “ComfyUI (Browser)” without sign-in, only on this PC (if taken: a free port) |

Port in use? Manager → **Settings** → **Ports** (llama-swap, ComfyUI-MCP, SearXNG). Chat and Translate on the PC follow automatically; adjust VS Code, laptop and firewall rules by hand.

If Windows asks about `python.exe`, allow **private networks** only.
On the laptop the matching `.exe` is enough: server = IP of the PC, key = the same as on the PC (`LLAMA_SWAP_KEY`).

## 8. Test

| Test | Expected |
|---|---|
| Start `Local_AI_Manager.exe` | LED green, status window says "ready" |
| Browser: `http://127.0.0.1:9292/ui` | llama-swap interface (sign in with the API key; the tray menu puts it in the clipboard for 60 s) |
| Browser: `http://127.0.0.1:9294/health` | `{"ok": true, …}` |
| Chat: "Translate to German: good morning" | answer within seconds |
| Chat with the **Images** switch: "Create an anime image: cat with a hat" | image after 1–5 minutes |

## Updates and problems

| Topic | Solution |
|---|---|
| Update | status window → **Versions** → click the red version |
| Go back to the old version | **Versions** → click the grey version "→ … (Downgrade)" – the current version is deleted; for ComfyUI, models and your own data stay |
| Remove old versions | **Versions** → "delete old" |
| Remove a program | **Versions** → ✕ |
| ComfyUI does not start (`c10.dll`) | install the Visual C++ Redistributable (link above) |
| Chat says "not connected" | is the manager running? Check server and key in the chat settings |
| Image functions greyed out | ComfyUI is not installed → setup dialog or **Versions** |
| No access to a Hugging Face repo although the token is set | the repo is gated: request access / accept the licence on its page. With a *fine-grained* token also enable "Read access to contents of all public gated repos you can access" |
| Finding errors | logs in `Data\Logs`: `manager.log`, `chat.log`, `translate.log` (only on warnings and errors, with the steps before them; no chat content; `manager.log` also records adding/removing models and moves to the recycle bin) |
| Moving the folder | works, all paths are relative; Strata remembers the old data folder – create the preset again with the new path (`--data-dir`) |
| Upgrading from "Local KI" (old names `Local_KI_*.exe`) | Close the programs, run `migrate-to-local-ai.bat` in the program folder, then `build-all.bat` or put the new exe files from the release there. Moves settings, chats and keys to `%APPDATA%\Local_AI`, updates autostart, Explorer menu and desktop shortcut, deletes the old exe files |
