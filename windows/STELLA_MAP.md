# Stella (Windows) Codebase Map

Read-only analysis of `windows/` only (parent macOS/Swift, `bin/`, `obj/`, `.git/`, and assets ignored).

## 1. Solution & Target
- **Solution**: `windows/OsmoDive.Windows.slnx` (SDK pinned to `10.0.405`, `latestPatch` in `windows/global.json`).
- **Shared build props**: `windows/Directory.Build.props` (`Nullable=enable`, `LangVersion=latest`, `ImplicitUsings=enable`, `NuGetAudit=true`, `NU1901–NU1904` as errors).
- **Projects & Targets**:
  - `windows/src/OsmoDive.App/OsmoDive.App.csproj` — `WinExe`, `net10.0-windows10.0.19041.0`, WPF + WinForms (`NotifyIcon` only), `EnableWindowsTargeting=true`, RIDs `win-x64;win-arm64`, `AssemblyName=OsmoDive`, `Product=OsmoDive`, `Version` read from root `VERSION`, `ApplicationIcon=OsmoDive.ico`, `app.manifest`.
  - `windows/src/OsmoDive.Core/OsmoDive.Core.csproj` — `net10.0`, zero NuGet packages, `InternalsVisibleTo` `OsmoDive.Core.Tests`.
  - `windows/tests/OsmoDive.Core.Tests/OsmoDive.Core.Tests.csproj` — `net10.0`, xUnit (`Microsoft.NET.Test.Sdk 17.14.1`, `xunit 2.9.3`, `xunit.runner.visualstudio 3.1.4`).
  - `windows/tests/OsmoDive.WindowsCheck/OsmoDive.WindowsCheck.csproj` — `net10.0-windows10.0.19041.0` (`System.Speech 10.0.16`), desktop functional check.
- **App NuGet Packages** (`OsmoDive.App.csproj`):
  - `FlaUI.UIA3 5.0.0` (UI Automation)
  - `NAudio.Wasapi 3.4.0` (WASAPI mic capture)
  - `org.k2fsa.sherpa.onnx 2.0.4` (Parakeet TDT speech engine)
  - `SharpCompress 1.0.0` (`.tar.bz2` extraction for Parakeet model)
  - `Whisper.net 1.9.1` + `Whisper.net.Runtime 1.9.1` (optional Whisper fallback)
- **Build / Test / Publish Commands** (from `windows/`):
  - `dotnet build -c Release`
  - `dotnet test -c Release`
  - `dotnet publish src/OsmoDive.App -c Release -r win-x64 --self-contained false -o out/win-x64`
  - `dotnet publish src/OsmoDive.App -c Release -r win-arm64 --self-contained false -o out/win-arm64`
  - Run: `out/win-x64/OsmoDive.exe` (lives in notification area).

## 2. AI Layer (`OsmoDive.Core`)
- **Interface**: `IBrain` in `windows/src/OsmoDive.Core/ClaudeSession.cs`
  - `IAsyncEnumerable<string> Lines(string turn, Glimpse? picture = null, CancellationToken cancellationToken = default)`
  - `void Warm()`, `void Stop()`, `void Forget()` (default no-op)
  - `BrainError` exception class in same file.
- **Providers**:
  - `ClaudeSession : IBrain, IDisposable` (`windows/src/OsmoDive.Core/ClaudeSession.cs`): spawns warm `claude.exe` with `-p --input-format stream-json --output-format stream-json --verbose --include-partial-messages --tools "" --strict-mcp-config --setting-sources "" --disable-slash-commands --no-session-persistence --system-prompt-file <file>`.
    - Discovery: `Candidates()`, `NativeBesideShim()`, `Locate()`, `Executable()` (never runs `claude.cmd`).
    - Env sanitization: `Drops()` strips `CLAUDE*`/`ANTHROPIC*` except `CLAUDE_CODE_GIT_BASH_PATH` and `CLAUDE_CONFIG_DIR`; `GitBash()`.
    - Diagnostics: `ClaudeSession.Diagnostics` callback + `Tail` error-line ring buffer.
    - Note: `PromptFile()` writes system prompt hash file under `prompts/`.
  - `ServerSession : IBrain, IDisposable` (`windows/src/OsmoDive.Core/ServerSession.cs`): already implemented OpenAI-compatible `/chat/completions` streaming client (supports OpenAI, OpenRouter, Gemini, Ollama, LM Studio, optional `Glimpse` image URL, `Models()` helper, `Reply` strips `<think>` blocks).
- **Provider Factory**: `ModelChoice` in `windows/src/OsmoDive.Core/Models.cs`
  - `ModelKind`: `Claude`, `ChatGpt` (throws not available), `Local`, `Api`.
  - `Brains(folder, apps, key)` returns `(IBrain Fast, IBrain Spare, IBrain Strong)` (`claude-sonnet-5-5` x2 + `claude-opus-5-5` for Claude; `ServerSession` for Local/Api).
  - `Settings.Load()` (`windows/src/OsmoDive.App/Settings.cs`) currently forces non-`Claude` choices back to `ModelKind.Claude`.
  - `ISecretStore` interface defined in `Models.cs` (no Windows implementation yet).
- **Prompts & Step Parsing** (`windows/src/OsmoDive.Core/Model.cs`):
  - `Prompt.System(Platform.Windows)` / `WindowsSystem` const: action vocabulary and rules (references `"OsmoDive window"` on line 234).
  - `Prompt.Instructions(apps)` appends sanitized installed app names (capped at `MostApps = 150`).
  - `Prompt.Turn(...)` formats `App`, numbered `Targets`, `talk` history, `others`, `past` steps, `seen` screen text, `windows` places, `Pictures: on|off`, optional `Mic()` always-on note, and `Request`.
  - `Step.Parse(string raw)` parses one output line into `Click`, `Type`, `Key`, `Scroll`, `Glide`, `Notifications`, `Back`, `Take`, `Open`, `Web`, `Look`, `Read`, `See`, `Windows`, `Window`, `Point`, `Note`, `Hard`, `Say`, `Done` (anything unknown returns `null`).
  - `Keys.Parse(string raw)` maps key aliases (including Mac `cmd`/`option` → `ctrl`/`alt`).
- **Engine Wiring**: `Engine` (`windows/src/OsmoDive.App/Engine.cs`) holds `IBrain? fast, spare, strong`, initialized in `UseBrains()` via `settings.Model.Brains(...)`.

## 3. Startup Gate ("Claude Code signed in")
- **Welcome trigger**: `Main.Start()` (`windows/src/OsmoDive.App/Program.cs`): if `!Settings.Welcomed`, opens `SettingsWindow(this, welcome: true)` via `OpenWelcome()`.
- **App startup & check**: `Engine.StartAsync()` → `UseBrains()` → `Engine.CheckClaude()` (`windows/src/OsmoDive.App/Engine.cs`):
  - Calls `ClaudeSession.Executable()`; if null sets `Claude = InstallText`, `ClaudeReady = false`.
  - Otherwise warms `fast` by sending `"App: none\nTargets:\n(none)\nRequest: reply done"`.
  - On success: `SetClaude("Claude Code for Windows, signed in", true)` (line 189).
  - On failure: `SetClaude(e.Message + " " + SignInText, false)`.
- **Talk-key gate**: `Main.ShowTalk()` (`windows/src/OsmoDive.App/Program.cs`): if `!warnedClaude && !Engine.ClaudeReady && !Engine.Claude.StartsWith("Checking")`, stops mic and finishes with `Engine.Claude`.
- **UI display**: `SettingsWindow` (`windows/src/OsmoDive.App/Windows.cs`) renders the `Claude Code` card with `claude` status text, install link (`https://code.claude.com/docs/en/setup`), and `Check again` button; `Done` button sets `settings.Welcomed = true` (not hard-blocked by `ClaudeReady`).
- **Typed/Run gate**: `Engine` checks `fast is null || strong is null` (line 305) before running a request.

## 4. Speech, Audio & Hotkeys (Hands-Free / Wake Word Targets)
- **Audio Capture**: `Mic` (`windows/src/OsmoDive.App/Mic.cs`)
  - Uses `NAudio.Wasapi.WasapiCapture` (event-driven 20 ms buffers) on MTA worker threads; device enumeration via `Devices()` + `MMDeviceNotificationClient`.
  - Supports `PreRoll` (300 ms ring buffer keeping mic open continuously while idle) — useful hook for always-on listening.
  - `Begin()` / `End()` (tail wait `ShortestTailMs=100` to `TailMs=250`, `AudioMath.TailQuiet` + `Resample` to 16 kHz mono) / `Abort()`.
- **Speech Facade**: `Speech` (`windows/src/OsmoDive.App/Speech.cs`)
  - Owns `Mic` and single active `IRecognizer` serialized by `SemaphoreSlim busy`.
  - `Start()`, `Finish()`, `Stop()`, `Transcribe(float[] audio, string model, CancellationToken)`, `WarmUp()`.
  - `Loaded()` picks `SpeechSetup.Status.Active` (Parakeet default, Whisper fallback); `Clean()` strips bracketed Whisper noise tags.
- **Recognizers**: `windows/src/OsmoDive.App/Recognizers.cs`
  - `IRecognizer` interface (`Engine`, `Transcribe(audio, prompt, token)`).
  - `Parakeet : IRecognizer` — `SherpaOnnx.OfflineRecognizer` (`nemo_transducer`, `encoder/decoder/joiner.int8.onnx`, `tokens.txt`, `greedy_search`, CPU).
  - `WhisperEngine : IRecognizer` — `Whisper.net.WhisperFactory` (`.WithLanguage("en")`, optional app-name prompt, pads <1.1 s audio).
- **Model Download/Status**: `SpeechSetup` (`windows/src/OsmoDive.App/SpeechSetup.cs`)
  - `Preferred`, `WhisperModel`, `ModelsFolder` (`%LOCALAPPDATA%\OsmoDive\models`), `Installed()`, `Status`, `StartInstall()`, `Cancel()`, `MarkBroken()`, `RuntimeMessage`.
- **Existing Core Helpers for Hands-Free / Wake Word** (ported, not yet wired in `OsmoDive.App`):
  - `RoomEar` (`windows/src/OsmoDive.Core/RoomEar.cs`): adaptive noise-floor VAD (`Hear(level, seconds, end)` → `Edge.Began`/`Edge.Ended`).
  - `OpenTalk` (`windows/src/OsmoDive.Core/OpenTalk.cs`): filler/stop/off filter (`Kind()`), wake-word regex `Name` (currently matches `osmo|ozmo|asmo|osmos dive|drive` / `dive`), `Calls()`, `Direct()`, `Pause()`, `Refuses()`.
  - `Prompt.Mic(Platform.Windows)` (`windows/src/OsmoDive.Core/Model.cs`): always-on mic system instruction.
- **Hotkeys & Global Hooks**:
  - `Hooks` (`windows/src/OsmoDive.App/Hooks.cs`): dedicated thread (`"OsmoDive hooks"`) with `WH_KEYBOARD_LL`, `WH_MOUSE_LL`, `SetWinEventHook` (`EVENT_SYSTEM_FOREGROUND`), 100 ms watchdog timer. Raises `Talk(down, alone)`, `TalkJoined`, `Touched(escape)`, `Front(hwnd)`, `Health(problem)`.
  - `Main.TalkDown()` / `ShowTalk()` / `TalkJoined()` / `TalkUp()` (`windows/src/OsmoDive.App/Program.cs`): push-to-talk flow + `RegisterHotKey` for typed-box (`TypeHotkey`, `OnMessage` handles `WM_HOTKEY`, lock, suspend).

## 5. Branding & UI (OsmoDive → Stella)
- **Project/Binary/Icon**:
  - `windows/src/OsmoDive.App/OsmoDive.App.csproj`: `RootNamespace`, `AssemblyName`, `Product`, `StartupObject`, `ApplicationIcon=OsmoDive.ico`, `EmbeddedResource` `LogicalName="OsmoDive.ico"`, `OsmoDivePostHogKey` metadata.
  - `windows/src/OsmoDive.App/app.manifest`: `assemblyIdentity name="OsmoDive.App"`.
  - `windows/src/OsmoDive.App/OsmoDive.ico` (tray/app icon; fallback vector mark in `Tray.Draw()`).
- **Tray, Windows & Visible UI Strings**:
  - `windows/src/OsmoDive.App/Windows.cs`:
    - `Overlay`: `Title = "OsmoDive"` (line 144).
    - `SettingsWindow`: `Title = welcome ? "Welcome to OsmoDive" : "OsmoDive settings"` (line 433), welcome heading `"Welcome to OsmoDive"` (line 442), radio group prefix `"osmodive-"` (line 592).
    - `Tray`: menu item `"Quit OsmoDive"` (line 650), `NotifyIcon.Text = "OsmoDive"` / `"OsmoDive: something needs a look"` (lines 652, 663), icon resource `"OsmoDive.ico"` (line 681).
  - `windows/src/OsmoDive.App/Updater.cs`: `UpdateCard` strings (`"OsmoDive asks GitHub..."`, `"OsmoDive {Updater.Current}."`, `"OsmoDive restarts..."`), `.osmodive-write-{pid}` probe, `"Update.cmd is missing next to OsmoDive.exe."`.
  - `windows/src/OsmoDive.App/Usage.cs`: `osmodive_*` event names, `OsmoDivePostHogKey` metadata key, `OSMODIVE_NO_ANALYTICS` text.
  - `windows/src/OsmoDive.App/Engine.cs`: `AdminText`, startup error & still-starting messages.
  - `windows/src/OsmoDive.App/Program.cs`: `MutexName = "Local\\OsmoDive.Windows.SingleInstance"`, `ShowName = "Local\\OsmoDive.Windows.ShowSettings"`, thread/window names, log start banner, speech setup prompt.
  - `windows/src/OsmoDive.App/Hooks.cs`: thread `"OsmoDive hooks"`, hook-error messages.
  - `windows/src/OsmoDive.App/Apps.cs`: thread `"OsmoDive apps"`.
  - `windows/src/OsmoDive.App/Speech.cs` & `SpeechSetup.cs`: setup/reload/VC++ runtime messages, User-Agent `"OsmoDive"`.
  - `windows/src/OsmoDive.App/Settings.cs`: `%AppData%\OsmoDive` and `%LocalAppData%\OsmoDive` folder names.
  - `windows/src/OsmoDive.App/Log.cs`: `Debug.WriteLine("OsmoDive " + line)`.
- **Core Strings**:
  - `windows/src/OsmoDive.Core/ClaudeSession.cs`: `ShimOnlyText`, missing exe & instructions-file errors.
  - `windows/src/OsmoDive.Core/Model.cs`: `WindowsSystem` line 234 (`"OsmoDive window"`).
  - `windows/src/OsmoDive.Core/Models.cs`: ChatGPT error message (line 106).
  - `windows/src/OsmoDive.Core/OpenTalk.cs`: wake-word regex (`Name`) & `Offs` phrases.
  - `windows/src/OsmoDive.Core/Analytics.cs`: `PrivacyLink`, `Notice`, `"app": "osmodive"`, `osmodive_*` allowlist, `OSMODIVE_NO_ANALYTICS`.

## 6. Auto-Update & Safety
- **Upstream Release Check & Stage**: `windows/src/OsmoDive.Core/Updates.cs`
  - `Updates.Repository = "shreyvaughn/osmodive"`, `Latest`, `ReleasesPage`, `Downloads`, `Interval = 24h`.
  - `AssetName(arch)`: `OsmoDive-win-x64.zip` / `OsmoDive-win-arm64.zip`; `FetchAsync()` GETs GitHub API with 5 s timeout and User-Agent `"OsmoDive-update-check"`.
  - `UpdateStage`: `Exe = "OsmoDive.exe"`, `Helper = "Update.cmd"`, `StageAsync()` validates URL prefix, exact byte size, SHA-256 digest, zip extraction; `SafePath()`, `HelperArguments()`.
- **Update Runner & UI**: `windows/src/OsmoDive.App/Updater.cs`
  - Checks on startup (`Updater.Start()`) and hourly timer once `Updates.Interval` elapses while `settings.CheckUpdates` is true (default `true`).
  - Launches `%LOCALAPPDATA%\OsmoDive\update\Update.cmd` and quits; falls back to opening `ReleasesPage` on failure.
- **Swap Script**: `windows/src/OsmoDive.App/Update.cmd`
  - Hardcodes `find /I "OsmoDive"`, `%~3\OsmoDive.exe`, and fallback URL `https://github.com/shreyvaughn/osmodive/releases`.
- **`.gitignore` Gaps for `.env`**:
  - Root `.gitignore` already ignores `.env*` (line 4), `*.log`, `*.p12`, `*.pem`.
  - `windows/.gitignore` only lists `bin/`, `obj/`, `.vs/`, `*.user` — no `.env` entry locally (safe while inside this git repo root, but a gap if `windows/` is ever extracted standalone).
  - Neither `.gitignore` explicitly lists `*.env`, `secrets.json`, or `out/` publish output folders (note: `README.md` publishes to `windows/out/`).
