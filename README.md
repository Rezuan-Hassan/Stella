# Stella — Windows Voice & AI Desktop Assistant

Stella is a lightweight Windows desktop assistant that listens locally, understands what is on your screen, and performs desktop actions using either **Google Gemini** (free tier) or local **Ollama**.

Based on [OsmoDive](https://github.com/shreyvaughn/osmodive) (MIT License).

---

## Key Features

- **Live Gemini ↔ Ollama Switch:** Flip between **Gemini** and local **Ollama** anytime from the Settings window or the system tray — no restart needed. Preference is saved to `windows/.env`.
- **Hands-Free Mode (`"stella"` wake word):** Adaptive room-noise calibration with local voice activity detection (VAD). Supports:
  - **One-shot:** `"stella, open notepad"` → runs immediately.
  - **Two-step wake:** `"stella"` → subtle chime + `"Listening..."` pill + 6-second window for your next command.
  - Automatically pauses while Stella is acting or notifying so system audio does not re-trigger it.
- **Push-to-Talk & Typed Box:** Hold **Right Ctrl** to speak without a wake word, or press **Ctrl+Alt+Space** to type a command directly.
- **Local Speech-to-Text:** Uses **NVIDIA Parakeet TDT** (via `sherpa-onnx`, default) or optional **Whisper** on your PC. Audio never leaves your computer.
- **Instant Local Router & Win32 Window Snapping:** Fast built-in commands like `open notepad`, `open calculator`, `snap left`, `snap right`, `maximize`, `minimize`, `restore`, and `center` run instantly with zero AI call.
- **On-Demand Screenshot Vision:** Captures the active window or primary display (downscaled to max 1280 px, JPEG ~75%) when controls cannot be read or you ask what is on screen. Password managers are never captured.
- **Safety Confirmations:** Compact confirmation popup (`Enter` / `Esc` / click) before risky or irreversible actions (closing windows, deleting files, sending messages, etc.). Password fields and dangerous shell commands are always blocked.
- **No Telemetry & No Upstream Auto-Update:** Upstream update checks and analytics are disabled so your fork stays private and untouched.

---

## Requirements

- **Windows 10 (2004+) or Windows 11** (`x64` or `ARM64`)
- **.NET 10 Desktop Runtime / SDK** (`net10.0-windows10.0.19041.0`, SDK pinned in `windows/global.json`)
- **AI Backend (choose one or both):**
  - **Gemini API key** (free tier from [Google AI Studio](https://aistudio.google.com/apikey)), or
  - **Local Ollama** (e.g., `qwen2.5:7b` or `qwen3:4b`) running at `http://localhost:11434`
- **Microphone** enabled for desktop apps in Windows Privacy Settings

---

## Quick Setup

1. **Clone the repository:**
   ```powershell
   git clone https://github.com/Rezuan-Hassan/Stella.git
   cd Stella\windows
   ```
2. **Create your local `.env`:**
   ```powershell
   copy .env.example .env
   ```
   Open `windows\.env` and fill in either your `GEMINI_API_KEY` or Ollama settings:
   ```env
   AI_PROVIDER=gemini
   GEMINI_API_KEY=your_gemini_api_key_here
   GEMINI_MODEL=gemini-3.5-flash-lite
   GEMINI_FALLBACK_MODEL=gemini-3.8-flash

   OLLAMA_BASE_URL=http://localhost:11434
   OLLAMA_MODEL=qwen2.5:7b

   STELLA_WAKE_WORD=stella
   ```
3. **Build and run:**
   ```powershell
   dotnet build -c Release
   dotnet test -c Release
   ```
   Run `src\OsmoDive.App\bin\Release\net10.0-windows10.0.19041.0\Stella.exe` with working directory set to `windows\`.
   On first launch, set up local **Parakeet** speech from the Welcome/Settings window (or switch to Whisper).

---

## Controls & Shortcuts

| Action | Trigger | Notes |
| :--- | :--- | :--- |
| **Hands-Free Mode** | Say `"stella, <command>"` or `"stella"` | Toggle On/Off or Pause/Resume in Settings or tray |
| **Push-to-Talk** | Hold **Right Ctrl** (configurable) | No wake word required; release to send |
| **Typed Command Box** | **Ctrl+Alt+Space** (configurable) | Also available from the system tray menu |
| **Switch AI Provider** | **Use Gemini** / **Use Ollama** | Instant switch in Settings or tray menu |
| **Instant Stop** | **Esc**, any mouse click, or say `"stop"` | Cancels active listening or running actions |

---

## Credits & License

Stella builds on [OsmoDive](https://github.com/shreyvaughn/osmodive) (MIT License).
See [LICENSE](LICENSE) for full copyright and license terms.
