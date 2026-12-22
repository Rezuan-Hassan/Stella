# Stella (Windows)

Windows-only WPF assistant built on `net10.0-windows10.0.19041.0` (`Stella.exe`). See the root [README.md](../README.md) for full setup instructions and shortcuts.

## Projects

- `src/OsmoDive.Core` — Shared rules, `GeminiSession`, `OllamaSession`, `StellaConfig` (`.env` loader), `VadDetector`, `OpenTalk` wake-word matching, local `Router`, and `Safety` checks (`net10.0`).
- `src/OsmoDive.App` — WPF desktop app & tray icon (`Stella.exe`), `HandsFreeListener`, `Speech`/`SpeechSetup` (Parakeet/Whisper), `ScreenCapture`, `WindowManager`, and UI Automation engine.
- `tests/OsmoDive.Core.Tests` — xUnit unit tests (`147` tests).
- `tests/OsmoDive.WindowsCheck` — Optional real-desktop functional check.

## Build & Test

Run from `windows/`:

```powershell
dotnet build -c Release
dotnet test -c Release
dotnet publish src/OsmoDive.App -c Release -r win-x64 --self-contained false -o out/win-x64
```

Copy `.env.example` to `.env` before running (never commit `.env`).
Logs are written to `windows/stella-debug.log` and `%LOCALAPPDATA%\Stella\logs\app.log`.

## Credits & License

Based on [OsmoDive](https://github.com/shreyvaughn/osmodive) (MIT License). See [LICENSE](../LICENSE).
