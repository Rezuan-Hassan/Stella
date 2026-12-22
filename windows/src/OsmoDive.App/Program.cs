using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using OsmoDive.Core;
using static OsmoDive.App.Native;

namespace OsmoDive.App;

internal static class Program
{
    private const string MutexName = "Local\\Stella.Windows.SingleInstance";
    private const string ShowName = "Local\\Stella.Windows.ShowSettings";
    private static Main? running;

    [STAThread]
    public static int Main()
    {
        DebugLog.Write($"Main entered (baseDir={AppContext.BaseDirectory}, cwd={Environment.CurrentDirectory})");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) { Log("crash", ex); DebugLog.Exception($"AppDomain.UnhandledException terminating={e.IsTerminating}", ex); Usage.Error(ex, "crash", true); }
            else DebugLog.Write($"EXCEPTION [AppDomain.UnhandledException terminating={e.IsTerminating}]: {e.ExceptionObject}");
            // The process ends now. Without this the tray keeps a dead icon until the mouse passes over it.
            running?.RemoveTray();
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log("task", e.Exception);
            DebugLog.Exception("TaskScheduler.UnobservedTaskException", e.Exception);
            Usage.Error(e.Exception, "task", false);
            e.SetObserved();
        };

        using var mutex = new Mutex(true, MutexName, out var first);
        DebugLog.Write($"SingleInstance mutex: first={first}");
        if (!first)
        {
            // Stella runs already. Started again, it opens the settings of the running one. This process was just started
            // by the owner, so it may hand the right to come to the front over to the running one.
            DebugLog.Write("Second instance detected; signaling running instance and exiting 0");
            try
            {
                AllowSetForegroundWindow(ASFW_ANY);
                using var show = EventWaitHandle.OpenExisting(ShowName);
                show.Set();
            }
            catch (Exception e) { Log("second start", e); DebugLog.Exception("second start signal", e); }
            return 0;
        }
        AppLog.Info("start", $"Stella {typeof(Program).Assembly.GetName().Version} on {Environment.OSVersion.VersionString}, {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
        GeminiSession.Diagnostics = text => { AppLog.Info("gemini", text); DebugLog.Write(text); };
        OllamaSession.Diagnostics = text => { AppLog.Info("ollama", text); DebugLog.Write(text); };
        using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowName);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var main = running = new Main(app.Dispatcher);
        app.DispatcherUnhandledException += (_, e) =>
        {
            Log("ui", e.Exception);
            DebugLog.Exception("DispatcherUnhandledException", e.Exception);
            Usage.Error(e.Exception, "ui", false);
            e.Handled = true;
            main.Oops();
        };
        app.Startup += (_, _) => { DebugLog.Write("Application.Startup"); main.Start(); };
        app.Exit += (_, e) => { DebugLog.Write($"Application.Exit (exitCode={e.ApplicationExitCode})"); main.Dispose(); };
        var waiter = new Thread(() =>
        {
            while (signal.WaitOne()) { DebugLog.Write("Second-start signal received"); app.Dispatcher.BeginInvoke(main.OpenSettings); }
        }) { IsBackground = true, Name = "Stella second start" };
        waiter.Start();
        var code = app.Run();
        DebugLog.Write($"app.Run returned {code}");
        return code;
    }
}

/// <summary>Wires the parts together on the UI thread.</summary>
internal sealed class Main(Dispatcher ui) : IDisposable
{
    private const int TypeHotkey = 1;
    public Settings Settings { get; } = Settings.Load();
    public Engine Engine { get; private set; } = null!;
    private Overlay? overlay;
    private ConfirmPopup? confirmPopup;
    private AskBox? ask;
    private SettingsWindow? window;
    private Tray? tray;
    private Hooks? hooks;
    private Speech speech = null!;
    private HandsFreeListener? handsFree;
    private HwndSource? messages;
    private Desktop.Combo? typeCombo;
    private string? typeComboTaken;

    // The talk key: the microphone starts at once, the pill only after the key was held alone for a moment.
    private DispatcherTimer? talkTimer;
    private bool talkShown, micOn, warnedApi;

    /// <summary>The active microphones for the settings window.</summary>
    public List<MicDevice> MicDevices() => speech.Devices();

    /// <summary>The owner picked a microphone (null: follow the Windows default).</summary>
    public void SetMic(string? id)
    {
        Settings.MicDevice = id;
        speech.DeviceId = id;
        handsFree?.RestartDevice();
        Settings.Save();
    }

    public void SetHandsFree(bool on)
    {
        Settings.HandsFree = on;
        Settings.Save();
        handsFree?.SetEnabled(on);
        UpdateTray();
    }

    public void ToggleHandsFree() => SetHandsFree(!Settings.HandsFree);

    public void TogglePauseHandsFree()
    {
        if (handsFree is null || !Settings.HandsFree) return;
        handsFree.SetUserPaused(!handsFree.UserPaused);
        UpdateTray();
    }

    public void SwitchProvider(string provider)
    {
        Engine?.SwitchProvider(provider);
        UpdateTray();
        window?.Refresh();
    }

    public void UpdateHandsFreeConfig()
    {
        handsFree?.UpdateConfig();
        Settings.Save();
    }
    public string? HooksProblem => hooks?.Problem;

    /// <summary>What settings say about the typed-box hotkey.</summary>
    public string TypeComboText => typeCombo is null
        ? "No hotkey is free right now. Use Type a request in the tray menu."
        : typeComboTaken is null ? $"{typeCombo.Name} opens the typed box." : $"{typeComboTaken} is used by another app, so {typeCombo.Name} opens the typed box.";

    public void Start()
    {
        Usage.Start(Settings);
        // Speech comes first so the warm-up starts at once, with the saved choices.
        Try("speech", () =>
        {
            SpeechSetup.Preferred = Settings.Engine == "whisper" ? SpeechEngine.Whisper : SpeechEngine.Parakeet;
            SpeechSetup.WhisperModel = Settings.Speech;
            speech = new Speech { DeviceId = Settings.MicDevice };
        });
        speech ??= new Speech();
        Screen.EnableAppAccessibility();
        // The tray comes first: whatever fails after it, the owner can still open settings, read the log or quit.
        Try("tray", () => tray = new Tray(
            () => ui.BeginInvoke(OpenAsk, DispatcherPriority.ApplicationIdle),
            OpenSettings,
            OpenLogs,
            () => ui.BeginInvoke(ToggleHandsFree),
            () => ui.BeginInvoke(TogglePauseHandsFree),
            provider => ui.BeginInvoke(() => SwitchProvider(provider)),
            () => Application.Current.Shutdown()));
        Try("engine", () =>
        {
            Engine = new Engine(Settings);
            Engine.Changed += () =>
            {
                overlay?.Show(Engine);
                confirmPopup?.ShowQuestion(Engine.Question);
                window?.Refresh();
                var busy = Engine.Running || Engine.Listening || Engine.Phase is Phase.Thinking or Phase.Acting or Phase.Asking;
                handsFree?.SetBusy(busy, cooldownMs: busy ? 0 : 600);
                UpdateTray();
            };
            Engine.Halted += () => { CancelTalk(); speech.Stop(); };
            Engine.AppsLoaded += names => ui.BeginInvoke(() => speech.Vocabulary = names);
            Engine.Notify += msg => ui.BeginInvoke(() => { handsFree?.SetBusy(true); tray?.Notify("Stella", msg); handsFree?.SetBusy(false, 1200); });
            GeminiSession.QuotaAlert = msg => ui.BeginInvoke(() => { handsFree?.SetBusy(true); tray?.Notify("Stella — Free limit reached", msg); handsFree?.SetBusy(false, 1200); });
        });
        Try("hands-free", () =>
        {
            handsFree = new HandsFreeListener(speech, Settings);
            handsFree.CommandHeard += cmd => ui.BeginInvoke(() =>
            {
                if (!Engine.ApiReady) { tray?.Notify("Stella", Engine.ApiStatus); return; }
                Engine.Heard(cmd);
            });
            handsFree.WakeTriggered += () => ui.BeginInvoke(() =>
            {
                Engine.Finish("Listening...", longer: false);
            });
            handsFree.StateChanged += () => ui.BeginInvoke(UpdateTray);
            handsFree.Error += msg => ui.BeginInvoke(() => tray?.Notify("Stella Hands-Free", msg));
            if (Settings.HandsFree) handsFree.SetEnabled(true);
        });
        if (Engine is null) { UpdateTray(); return; }
        Try("overlay", () =>
        {
            overlay = new Overlay();
            overlay.Answered += yes => Engine.Reply(yes);
            confirmPopup = new ConfirmPopup();
            confirmPopup.Answered += yes => Engine.Reply(yes);
        });
        Try("typed box", () =>
        {
            ask = new AskBox();
            ask.Sent += (text, app) =>
            {
                // Give the request back to its app before the box goes, so the request never lands on Stella.
                if (app != 0) Raise(app);
                ask.Hide();
                Engine.StepAside();
                Engine.Handle(text);
            };
        });
        Try("hooks", () =>
        {
            hooks = new Hooks(ui, Settings.Hotkey);
            hooks.Talk += (down, alone) => { if (down) TalkDown(); else _ = TalkUp(alone); };
            hooks.TalkJoined += TalkJoined;
            hooks.Touched += escape => Engine.Touched(escape);
            hooks.Front += hwnd => Engine.LastApp = hwnd;
            hooks.Health += _ => { UpdateTray(); window?.Refresh(); };
            if (Front.Current() is { } f) Engine.LastApp = f.Hwnd;
        });
        Try("messages", () =>
        {
            // A hidden top-level window gets the typed-box hotkey, the session lock and sleep. Message-only windows miss broadcasts.
            var p = new HwndSourceParameters("Stella messages") { Width = 0, Height = 0, WindowStyle = 0, ExtendedWindowStyle = (int)WS_EX_TOOLWINDOW };
            messages = new HwndSource(p);
            messages.AddHook(OnMessage);
            RegisterTypeHotkey();
            if (!WTSRegisterSessionNotification(messages.Handle, NOTIFY_FOR_THIS_SESSION)) AppLog.Info("session", "lock notifications are off");
        });
        UpdateTray();
        DebugLog.Write($"Startup complete; Welcomed={Settings.Welcomed}, Provider={Engine.Config.Provider}, Model={Engine.Config.ActiveModelName}, Ready={Engine.Config.IsReady}");
        _ = Engine.StartAsync();
        if (!Settings.Welcomed || !Engine.Config.IsReady)
        {
            DebugLog.Write("Scheduling OpenWelcome");
            ui.BeginInvoke(OpenWelcome, DispatcherPriority.ApplicationIdle);
        }
    }

    private static void Try(string part, Action a)
    {
        try
        {
            DebugLog.Write($"step '{part}' start");
            a();
            DebugLog.Write($"step '{part}' ok");
        }
        catch (Exception e) { Log("start " + part, e); DebugLog.Exception("start " + part, e); }
    }

    /// <summary>An unexpected failure on the UI thread. It is logged; the user sees a short line, and Stella keeps running.</summary>
    public void Oops()
    {
        try { Engine?.Finish("Something went wrong. Try again."); } catch (Exception e) { Log("oops", e); }
    }

    /// <summary>Tries the saved combo, then the others, so a combo another app holds never leaves the box without a key.</summary>
    private void RegisterTypeHotkey()
    {
        if (messages is null) return;
        UnregisterHotKey(messages.Handle, TypeHotkey);
        typeCombo = null; typeComboTaken = null;
        foreach (var c in Desktop.TypeComboOrder(Settings.TypeHotkey))
        {
            if (RegisterHotKey(messages.Handle, TypeHotkey, c.Mods | MOD_NOREPEAT, c.Vk)) { typeCombo = c; break; }
            AppLog.Info("hotkey", $"{c.Name} is taken (error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
        }
        var wanted = Desktop.TypeCombo(Settings.TypeHotkey);
        if (typeCombo is not null && typeCombo != wanted) typeComboTaken = wanted.Name;
        UpdateTray();
    }

    private TrayState CurrentTrayState()
    {
        if (Engine is not null)
        {
            if (Engine.Listening || talkShown || micOn) return TrayState.Listening;
            if (Engine.Phase == Phase.Thinking) return TrayState.Thinking;
            if (Engine.Phase is Phase.Acting or Phase.Asking) return TrayState.Acting;
        }
        if (handsFree is { Enabled: true })
            return handsFree.UserPaused ? TrayState.Paused : TrayState.Listening;
        return TrayState.Idle;
    }

    private void UpdateTray() => tray?.SetText(
        Settings.HotkeyName,
        typeCombo?.Name,
        hooks?.Problem,
        CurrentTrayState(),
        Settings.HandsFree,
        handsFree?.UserPaused ?? false,
        Engine?.Config.IsOllama ?? false);

    private nint OnMessage(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_HOTKEY when wParam == TypeHotkey: OpenAsk(); handled = true; break;
            // Locked, switched user or asleep: nobody watches the screen, so everything stops.
            case WM_WTSSESSION_CHANGE when (int)wParam is WTS_SESSION_LOCK or WTS_CONSOLE_DISCONNECT or WTS_REMOTE_DISCONNECT:
            case WM_POWERBROADCAST when (int)wParam == PBT_APMSUSPEND:
                Engine?.Stop();
                break;
        }
        return 0;
    }

    /// <summary>Opens the typed box for the app that was in front.</summary>
    public void OpenAsk()
    {
        if (ask is null || Engine is null) return;
        if (ask.IsVisible) { ask.Open(Engine.LastApp); return; }
        var front = GetForegroundWindow();
        var app = front != 0 && Pid(front) != Environment.ProcessId && !Front.IsShell(front) ? front : Engine.LastApp;
        ask.Open(app);
    }

    public void OpenSettings() => Open(false);

    private void OpenWelcome() => Open(true);

    private void Open(bool welcome)
    {
        // The second-start signal can arrive before Start has built the parts.
        if (Engine is null) return;
        if (window is null)
        {
            window = new SettingsWindow(this, welcome);
            window.Closed += (_, _) => window = null;
        }
        window.Bring();
    }

    /// <summary>Saves the settings and applies them: the talk key, the typed-box hotkey, the tray text.</summary>
    public void Save()
    {
        Settings.Save();
        hooks?.SetKey(Settings.Hotkey);
        if (typeCombo?.Id != Settings.TypeHotkey || typeComboTaken is not null) RegisterTypeHotkey();
        UpdateTray();
        window?.Refresh();
    }

    public void OpenLogs()
    {
        try
        {
            Directory.CreateDirectory(AppLog.Folder);
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { AppLog.Folder }, UseShellExecute = false });
        }
        catch (Exception e) { Log("open logs", e); }
    }

    // ---- the talk key ----------------------------------------------------------------------------------------------

    private void TalkDown()
    {
        CancelTalk();
        handsFree?.SetBusy(true);
        // Recording starts now so no word is lost. Nothing shows yet: this may be right Ctrl+C.
        micOn = SpeechSetup.Status.Ready && speech.Start();
        talkTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(Desktop.TalkShowMs), DispatcherPriority.Input, (_, _) => ShowTalk(), ui);
        talkTimer.Start();
    }

    /// <summary>The key was held alone long enough: this is talk.</summary>
    private void ShowTalk()
    {
        talkTimer?.Stop(); talkTimer = null;
        if (!SpeechSetup.Status.Ready)
        {
            // The talk key never starts a download. Setup happens in the window.
            Engine.Finish(SpeechSetup.Status.Error ?? "Speech is not set up yet. Open Stella settings to set up Parakeet.", true);
            if (Settings.Welcomed) OpenSettings(); else OpenWelcome();
            return;
        }
        if (!micOn)
        {
            Engine.Finish("No microphone. Check Windows Settings, Privacy, Microphone, and let desktop apps use it.", true);
            return;
        }
        // Once, say plainly if GEMINI_API_KEY is missing, instead of failing after transcription.
        if (!warnedApi && !Engine.ApiReady)
        {
            warnedApi = true;
            speech.Stop(); micOn = false;
            Engine.Finish(Engine.ApiStatus, true);
            OpenSettings();
            return;
        }
        talkShown = true;
        Engine.BeginListening();
    }

    /// <summary>Another key joined the talk key: a shortcut. Before the pill shows, drop it without a trace.</summary>
    private void TalkJoined()
    {
        if (talkShown) return;
        CancelTalk();
    }

    private void CancelTalk()
    {
        talkTimer?.Stop(); talkTimer = null;
        if (!talkShown && micOn) speech.Stop();
        micOn = false;
        handsFree?.SetBusy(Engine?.Running == true, 300);
    }

    private async Task TalkUp(bool alone)
    {
        talkTimer?.Stop(); talkTimer = null;
        if (!talkShown)
        {
            // A tap or a shortcut: nothing showed, so nothing to undo.
            if (micOn) speech.Stop();
            micOn = false;
            return;
        }
        talkShown = false; micOn = false;
        // A stop already ended the listening and dropped the microphone.
        if (!speech.Recording) return;
        // Right Ctrl with another key is a shortcut, not talk.
        if (!alone) { speech.Stop(); Engine.EndListening(null); return; }
        // Read before any await: a Stop during the mic wait must also drop these words.
        var generation = Engine.Generation;
        var released = Stopwatch.StartNew();
        if (await speech.Finish() is not { } got) { Engine.EndListening(null); return; }
        if (Engine.Generation != generation) return;
        if (got.Why is not null) { Engine.EndListening(got.Why); return; }
        Engine.Transcribing();
        try
        {
            var text = await speech.Transcribe(got.Audio, Settings.Speech, CancellationToken.None);
            DebugLog.Write($"[STT Raw Transcript] mode=push-to-talk text=\"{text}\"");
            // Stop, the session lock and sleep all go through Engine.Stop: words heard before it must not run after it.
            if (Engine.Generation != generation) return;
            if (text.Length == 0) Engine.EndListening("I did not catch that. Try again.");
            else
            {
                DebugLog.Write($"[WakeWord Accepted] mode=push-to-talk (wake word not required) command=\"{text}\"");
                Engine.Heard(text, released.Elapsed.TotalMilliseconds, got.TailMs);
            }
        }
        catch (Exception e)
        {
            Log("transcribe", e);
            if (Engine.Generation != generation) return;
            Engine.EndListening("Speech to text failed. Try the typed box: " + (typeCombo?.Name ?? "the tray menu") + ".");
        }
    }

    public void RemoveTray()
    {
        try { tray?.Dispose(); tray = null; } catch (Exception) { }
    }

    public void Dispose()
    {
        SpeechSetup.Cancel();
        handsFree?.Dispose();
        try { confirmPopup?.Close(); overlay?.Close(); ask?.Close(); } catch { }
        Screen.RestoreAppAccessibility();
        try { Engine?.Shutdown(); } catch (Exception e) { Log("shutdown", e); }
        hooks?.Dispose();
        speech?.Dispose();
        if (messages is not null)
        {
            UnregisterHotKey(messages.Handle, TypeHotkey);
            WTSUnRegisterSessionNotification(messages.Handle);
            messages.Dispose();
        }
        RemoveTray();
        Usage.Finish();
    }
}
