# Installation – Linux

**English** · [Deutsch](install-linux.de.md) · [Windows](install-windows.md)

> The programs speak English and German: **Settings → General → Language** (automatic = system language).

> 🧪 **The Linux version is built but has not been tested on a Linux machine yet.** The manager can install and start everything; the *Models* and *ComfyUI* windows exist on Linux too.

<img src="images/install-steps-en.svg" alt="Steps: download, start, set up, load models" width="900">

## 1. Requirements

| What | Note |
|---|---|
| Ubuntu or Debian, amd64 | GNOME, KDE, XFCE, Cinnamon …; X11 and Wayland |
| NVIDIA driver (recommended) | the manager picks llama.cpp with CUDA 13 or 12.8, without NVIDIA with Vulkan (AMD, Intel), without graphics the CPU build |
| AMD Ryzen AI 300/400 (optional) | NPU for small models via **FastFlowLM**; installed with apt and sudo (NPU driver, XRT), Ubuntu 24.04 or newer |
| `git`, `python3`, `python3-venv` | for ComfyUI and the ComfyUI-MCP (`sudo apt install git python3 python3-venv`) |
| `ffmpeg` | for animated stickers and video with Basalt models (`sudo apt install ffmpeg`) |
| Disk space | about 300 GB with all models |

The packages include the .NET runtime. Nothing else has to be installed.

## 2. Install the packages

Download the `.deb` files from the [release](https://github.com/Raychan87/LocalKI_Manager/releases) (or build them: `Manager/build.sh`, `Chat/build.sh`, `Translate/build.sh`) and install:

```bash
sudo apt install ./local-ai-manager_<version>_amd64.deb
sudo apt install ./local-ai-chat_<version>_amd64.deb         # optional
sudo apt install ./local-ai-translate_<version>_amd64.deb    # optional
```

| Package | Program | Installed to | Recommended extras |
|---|---|---|---|
| `local-ai-manager` | Manager | `/opt/local-ai-manager` | `git`, `python3-venv`, `ffmpeg`, `libnotify-bin` |
| `local-ai-chat` | Chat | `/opt/local-ai-chat` | `libwebkit2gtk-4.1-0`, `fonts-noto-color-emoji`; recommended `chromium` (**Browser** button), `git` (**Git** tab; HTTPS tokens need a `credential.helper`, untested) |
| `local-ai-translate` | Translate | `/opt/local-ai-translate` | `tesseract-ocr`, `tesseract-ocr-deu`, `tesseract-ocr-eng`, `fonts-noto-cjk`, `libnotify-bin` |

All three then appear in the start menu and as a command (`local-ai-manager` …).

## 3. First start of the manager

Run `local-ai-manager`.

| Step | Result |
|---|---|
| Data folder | prompt, default `~/Local_AI` |
| Configuration | `Config/llama-swap/config.yaml` from the Linux template |
| API key | random key, shown once; stored in `Data/keys.json` (mode 600) |
| Setup dialog | tick boxes, the manager downloads the programs |

The setup dialog offers:

| Program | Required | Purpose |
|---|:-:|---|
| **llama-swap** | ✅ | one address for all models |
| **llama.cpp** | | GGUF models (variant chosen by driver) |
| **ComfyUI** | | images and stickers (`git clone` with its own Python environment, PyTorch with CUDA) |
| **Strata** | | code and agent models (via its `install.sh`) |
| **exllamav3** | | EXL3 models, NVIDIA only |
| **FastFlowLM** | | small models on the NPU, AMD Ryzen AI 300/400 only |
| **Basalt** | | .basalt models, NVIDIA Blackwell (RTX 50) only; also downloads cuBLAS 13 and Python (uv) – *not tested yet* |
| **SearXNG** | | web search for the chat without an account (own Python environment via uv; untested on Linux) |

Add or update later: status window → **Versions**.

> Without a tray icon (GNOME on Debian) the status window is the main window; **☰ Menu** opens the tray menu, closing only minimizes. To quit: **Quit (AI is stopped)**.

## 4. Models

Status window → **Models** (or menu → **Models …**): like on Windows, one tab per engine (llama.cpp, Strata, exllamav3).
Search and download models from Hugging Face, take over GGUF files or EXL3 folders, set context, KV cache and placement
(VRAM only, RAM + VRAM, CPU only), see the estimated memory and measure it with **Test**.

Status window → **ComfyUI** (or menu → **ComfyUI – Recipes …**, only with ComfyUI installed): recipes, image models, characters
and extras of the ComfyUI-MCP, like on Windows. Download missing image models, verify checksums, add LoRAs from Civitai as a character
or extra. **+ LoRA file …** sets up a character from your own LoRA; the script asks for name and trigger words in a terminal window.

| What | Where | How |
|---|---|---|
| GGUF models | `~/Local_AI/Data/Models/llama.cpp/<model>/` | **Models** window → llama.cpp |
| EXL3 models | `~/Local_AI/Data/Models/exl3/` | **Models** window → exllamav3 |
| Strata models | Strata launcher | save a preset, the manager adds it |
| NPU models | **Models …** → tab **FastFlowLM** (or menu → **NPU models (FastFlowLM) …**) | "+ Load model …" shows the FastFlowLM catalog; pick a size, "Download & add". The manager adds the model to llama-swap as "[FLM-NPU] …", reachable through the same API as every model. Name, context, unload time and request parameters can be set there; "Test" measures the speed. |
| Basalt models | **Models …** → tab **Basalt** (NVIDIA Blackwell only) | "+ Load model …" searches Hugging Face for Basalt repos from all providers (or by address); pick a repo, a .basalt file and the context – the list shows up to which context each file fits –, download. The file is then stored in `Data/Models/basalt`, the manager adds it to llama-swap as "[Basalt] …". Name, image, context and unload time can be set there – *not tested yet* |
| LoRA for a GGUF model | **Models …** → tab *llama.cpp* → row **LoRA** | **search …** lists LoRAs (GGUF) for the base model and whether they fit; "Download as separate entry" leaves the original unchanged. Stored in `Data/Models/llama.cpp/lora` |
| Image models | `~/Local_AI/Tools/ComfyUI/ComfyUI/models/` | **ComfyUI** window → Models (sources in `ComfyUI-MCP/models.json`) |

Deleted files go to the trash via `gio trash`.

## 5. Chat and Translate

| Program | Start | First setting |
|---|---|---|
| **Chat** | start menu or `local-ai-chat` | server `127.0.0.1`, key from the manager (**Copy API key**) |
| **Translate** | start menu or `local-ai-translate` | choose a model (Settings → *Model & languages*) |

Differences to Windows: Translate reads images only via **Ctrl+V** or drag and drop into the window (text recognition with Tesseract), and there is no shortcut for selected text.

## 6. Clients

| Client | Setting |
|---|---|
| VS Code Copilot | menu → **VS Code configuration …** shows the model entries; address `http://127.0.0.1:9292/v1`, key from the manager |
| Image tools | MCP address `http://127.0.0.1:9294/mcp` – same entry as in the [Windows guide](install-windows.md#6-vs-code-and-other-clients) |

> The ComfyUI-MCP for Linux is not finished yet (see the note at the top).

## 7. Access from another computer

```bash
sudo ufw allow 9292/tcp   # llama-swap (models)
sudo ufw allow 9294/tcp   # ComfyUI-MCP
sudo ufw allow 9296/tcp   # SearXNG (chat web search)
```

On the other computer: server = IP of the PC, key = the same.

Port in use? Manager → **Settings** → **Ports** (llama-swap, ComfyUI-MCP, SearXNG; untested). Chat and Translate on the PC follow automatically; adjust VS Code, other computers and `ufw` by hand.

## 8. Test

| Test | Expected |
|---|---|
| `local-ai-manager` | status window, LED green |
| Browser: `http://127.0.0.1:9292/ui` | llama-swap interface (sign in with the API key; the tray menu puts it in the clipboard for 60 s) |
| Chat: "Translate to German: good morning" | answer within seconds |

## Problems

| Problem | Solution |
|---|---|
| No tray icon | GNOME needs the AppIndicator extension (Ubuntu has it, Debian does not) – use **☰ Menu** instead |
| Chat does not start | install `libwebkit2gtk-4.1-0` and `libgtk-3-0` |
| Chat: "No browser found" | `sudo apt install chromium` (Debian) or `sudo snap install chromium` (Ubuntu) |
| Translate cannot read an image | install `tesseract-ocr` and the language packs |
| Programs do not get the key | in the manager: **Settings …** → *Access keys* or **Copy API key** |
| No access to a Hugging Face repo although the token is set | the repo is gated: request access / accept the licence on its page. With a *fine-grained* token also enable "Read access to contents of all public gated repos you can access" |
| Finding errors | logs in the data folder under `Data/Logs` (default `~/Local_AI/Data/Logs`): `manager.log`, `chat.log`, `translate.log` (only on warnings and errors, with the steps before them; `manager.log` also records adding/removing models and moves to the trash) |
| Upgrading from "Local KI" (packages `local-ki-*`) | Close the programs, run `./migrate-to-local-ai.sh` from the repo (no sudo), then install the new packages – apt removes the old ones. Moves settings, chats and keys to `~/.config/Local_AI` and the data folder `~/LocalKI` to `~/Local_AI`; recreate Strata presets with the old path (the script lists them) |
