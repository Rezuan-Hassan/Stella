<div align="center">

# ✨ Stella

**A fast, minimalist, Windows-native voice & AI desktop assistant.**

Control apps, snap windows, navigate the web, and automate everyday desktop workflows using natural voice or keyboard commands — powered by **Google Gemini** or **100% local Ollama** models with offline speech recognition.

![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D6?style=flat-square&logo=windows)
![Framework](https://img.shields.io/badge/.NET-WPF%20%7C%20C%23-512BD4?style=flat-square&logo=dotnet)
![AI](https://img.shields.io/badge/AI-Gemini%20%7C%20Ollama-10B981?style=flat-square)
![Speech](https://img.shields.io/badge/STT-Local%20Parakeet-F59E0B?style=flat-square)
![License](https://img.shields.io/badge/License-MIT-blue?style=flat-square)

</div>

---

## Overview

**Stella** is a lightweight, Windows-exclusive AI desktop assistant forked from [OsmoDive](https://github.com/shreyvaughn/osmodive) and re-engineered for speed, reliability, and local-first flexibility. Instead of locking you into cloud quotas, Stella lets you switch live between **Gemini** and **local Ollama** models directly from the app or Windows system tray — automatically managing the Ollama background service and RAM allocation for you.

---

## Key Features

- **Live AI Provider Switching (Gemini ↔ Ollama)**
  Switch between cloud **Gemini API** and local **Ollama** (`qwen3:4b`, `qwen2.5:7b`, etc.) in one click from the Settings window or system tray. Switching to Ollama automatically starts `ollama serve` if needed and preloads the model into RAM; switching back to Gemini unloads the model to free memory immediately.
- **Three Input Modes**
  - **Hands-Free Mode:** Always-on ambient listening with adaptive noise calibration and `"stella"` wake-word detection — supports both one-shot commands (*"Stella, open Notepad"*) and two-step wake (*"Stella"* → *Listening...* → *"open Notepad"*).
  - **Push-to-Talk:** Hold **Right Ctrl** to speak without false triggers (standard shortcuts like `Ctrl+C` continue working normally).
  - **Typed Command Box:** Press **Ctrl + Alt + Space** for instant silent control.
- **Offline Speech Recognition (Parakeet)**
  Runs locally on your PC (~482 MB one-time download) with warm in-memory persistence for low-latency transcription and zero audio sent to third-party speech servers.
- **Fast Windows UI Automation & Win32 Control**
  - Instant local routing for common commands (`open <app>`, direct browser URL launch, window snapping, maximize/minimize, scrolling) without waiting on an AI round-trip.
  - Filtered, time-budgeted UI Automation (UIA) tree scanning so heavy apps like Chrome and YouTube stay responsive.
  - Focus-safe floating status pill (`WS_EX_NOACTIVATE`) that tracks your last active window and never steals focus.
- **On-Demand Screen Vision**
  Screenshots are never captured or uploaded on standard commands — vision is triggered only when explicitly requested or when UIA cannot locate a visual element.
- **Built-In Safety & Instant Halt**
  Asks for confirmation before risky actions (deleting files, sending messages, closing unsaved windows), refuses password fields, and stops immediately on any click, key press (`Esc`), `"stop"` command, or screen lock (`Win + L`).

---

## How It Works

```text
Voice (Hands-Free / Right Ctrl) ──► Local Parakeet STT ──┐
                                                         ├──► Local Fast Router (Instant Win32 / App / URL)
Typed Command (Ctrl + Alt + Space) ──────────────────────┘              │
                                                                        ▼ (Complex / UI commands)
                                                           UIA Tree Scan + Context
                                                                        │
                                                        ┌───────────────┴───────────────┐
                                                        ▼                               ▼
                                                  Local Ollama                    Google Gemini
                                             (qwen3:4b / qwen2.5:7b)         (Flash-Lite + Vision)
                                                        └───────────────┬───────────────┘
                                                                        ▼
                                                        Safety Gate & Action Executor
```

---

## Requirements

| Component | Requirement |
| :--- | :--- |
| **OS** | Windows 10 or Windows 11 (64-bit) |
| **Runtime / SDK** | .NET Desktop Runtime / SDK (matches `windows/src/OsmoDive.App/*.csproj`) |
| **AI Backend (Choose One or Both)** | **Local:** [Ollama](https://ollama.com) with `qwen3:4b` or `qwen2.5:7b` (16 GB+ RAM recommended)<br>**Cloud:** Free or paid API key from [Google AI Studio](https://aistudio.google.com) |
| **Microphone** | Any standard Windows input device (for Push-to-Talk & Hands-Free Mode) |

---

## Quick Start

### 1. Clone the Repository

```powershell
git clone https://github.com/Rezuan-Hassan/Stella.git
cd Stella/windows
```

### 2. Configure Environment Variables

Copy the example config and add your preferred AI settings:

```powershell
copy .env.example .env
```

Edit `windows/.env`:

```env
# Choose default provider: ollama | gemini
AI_PROVIDER=ollama

# Local Ollama Settings
OLLAMA_BASE_URL=http://localhost:11434
OLLAMA_MODEL=qwen3:4b

# Google Gemini Settings (Optional if using Ollama only)
GEMINI_API_KEY=your_gemini_api_key_here
GEMINI_MODEL=gemini-3.5-flash-lite

# Voice Wake Word
STELLA_WAKE_WORD=stella
```

> **Security Note:** `windows/.env` is excluded via `.gitignore`. Never commit your real API key.

### 3. Pull a Local Model (If Using Ollama)

```powershell
# Recommended for fast CPU / laptop inference
ollama pull qwen3:4b

# Optional: higher reasoning accuracy (heavier)
ollama pull qwen2.5:7b
```

### 4. Build & Run

```powershell
dotnet build -c Release
```

Launch `Stella.exe` with the working directory set to `windows\` so it loads `windows/.env`:

```powershell
Start-Process -FilePath ".\src\OsmoDive.App\bin\Release\net10.0-windows10.0.19041.0\Stella.exe" -WorkingDirectory (Get-Location)
```

*(Adjust the `net10.0-windows10.0.19041.0` path segment if your `.csproj` targets a newer .NET version.)*

### 5. First-Time Setup in Stella

1. Click **Test Connection / Test Key** in the Welcome window to verify Gemini or Ollama.
2. Click **Set up Parakeet speech** to download the local speech model (~482 MB, one-time).
3. Close the Welcome window (`X`) — Stella stays active in the **Windows System Tray**.

---

## Controls & Shortcuts

| Action | Trigger | Description |
| :--- | :--- | :--- |
| **Hands-Free Wake** | Say `"Stella, [command]"` or `"Stella"` | Always-on voice control (toggle from tray menu) |
| **Push-to-Talk** | Hold **Right Ctrl** | Speak while held, release to execute |
| **Typed Command** | **Ctrl + Alt + Space** | Opens the quick command input bar |
| **Switch AI Engine** | Tray Menu / Settings | Live toggle between **Gemini** and **Ollama** |
| **Instant Stop** | `Esc` / Click / `"stop"` / `Win + L` | Immediately cancels the active command |

### Example Commands

- **Apps & Browser:** *"Open Notepad"*, *"Open Chrome and go to YouTube"*
- **Window Management:** *"Snap Chrome to the left"*, *"Maximize Notepad"*, *"Minimize Calculator"*
- **Page & UI Actions:** *"Scroll down"*, *"Click Settings"*, *"Type hello world"*
- **Visual Commands (Gemini):** *"Look at the screen and click the download button"*

---

## Project Structure

```text
windows/
├── src/
│   ├── OsmoDive.App/          # WPF tray app, Welcome/Settings UI, hotkeys, Hands-Free loop
│   └── OsmoDive.Core/         # AI clients (Gemini & Ollama), UIA scanner, Win32 executor, router
├── .env.example               # Safe environment template
└── stella-debug.log           # Runtime diagnostics & stage timings (gitignored)
```

---

## Troubleshooting

- **Commands feel slow on CPU with Ollama:** Switch `OLLAMA_MODEL=qwen3:4b` in `windows/.env` (ensuring thinking mode is disabled) and verify `ollama ps` shows the model loaded in memory.
- **Stella cannot click inside an elevated window:** Windows blocks UI automation on Administrator apps (like Task Manager) unless `Stella.exe` is also run as Administrator.
- **Check exact timings or errors:** Right-click the Stella tray icon → **Open log folder** and inspect `windows/stella-debug.log`.

---

## Credits & License

**Stella** is a Windows-focused fork and customization built on top of [OsmoDive](https://github.com/shreyvaughn/osmodive), originally released under the MIT License.

- Original work © OsmoDive contributors (see [`LICENSE`](LICENSE))
- Stella Windows modifications © 2026 Rezuan

Distributed under the **MIT License**. See [`LICENSE`](LICENSE) for full details.
