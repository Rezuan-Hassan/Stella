using System.Runtime.InteropServices;
using System.Windows.Threading;
using OsmoDive.Core;
using static OsmoDive.App.Native;

namespace OsmoDive.App;

/// <summary>
/// Low-level keyboard and mouse hooks on their own high-priority thread with its own message loop, so a busy UI thread
/// never delays the owner's typing (Windows drops hooks that answer slowly). Events go to the UI thread through the dispatcher.
/// Hold the talk key to speak. Any other key or click by the owner means they took over.
/// A 100 ms timer on the same thread ends a talk whose key-up was lost, and puts the hooks back if Windows dropped them.
/// </summary>
internal sealed class Hooks : IDisposable
{
    private readonly Dispatcher ui;
    private readonly Thread thread;
    private volatile uint threadId;
    private nint keyboard, mouse, foreground;
    private nuint timer;
    // Kept in fields: the garbage collector must not free a callback Windows still calls.
    private HookProc? keyProc, mouseProc;
    private WinEventProc? frontProc;
    private volatile Desktop.TalkKey talk = Desktop.Talk(null);

    // Hook-thread state. Only the hook thread reads or writes these.
    private bool holding, alone;
    private long downAt, lastDown;
    private uint lastSeen = (uint)Environment.TickCount;
    private long lastReinstall, lastWatch;

    /// <summary>The talk key went down (true) or up (false). False with alone=false means another key joined it.</summary>
    public event Action<bool, bool>? Talk;
    /// <summary>Another key went down while the talk key was held: a shortcut such as right Ctrl+C, not talk.</summary>
    public event Action? TalkJoined;
    /// <summary>A key or click by the owner. True for Escape.</summary>
    public event Action<bool>? Touched;
    /// <summary>A window of another app came to the front. Shell surfaces such as the taskbar never count.</summary>
    public event Action<nint>? Front;
    /// <summary>The hooks failed to start, or came back. Null means they work.</summary>
    public event Action<string?>? Health;

    /// <summary>Null when both hooks work, else what to tell the owner.</summary>
    public string? Problem { get; private set; }

    public const uint RightAlt = 0xA5;

    /// <summary>Input sent from inside a hook callback re-enters the hooks, so it goes out a moment later from a worker thread.</summary>
    private static void Later(Action send) => ThreadPool.UnsafeQueueUserWorkItem(_ =>
    {
        try { send(); } catch (Exception e) { Native.Log("hook input", e); }
    }, null);

    public Hooks(Dispatcher ui, string hotkey)
    {
        this.ui = ui;
        SetKey(hotkey);
        thread = new Thread(Loop) { IsBackground = true, Name = "Stella hooks", Priority = ThreadPriority.Highest };
        thread.Start();
    }

    /// <summary>A new talk key. A talk in progress is dropped, so the old key's release cannot be missed forever.</summary>
    public void SetKey(string hotkey)
    {
        talk = Desktop.Talk(hotkey);
        var id = threadId;
        // The hook thread owns 'holding'. Ask it to reset; before it runs, nothing is held anyway.
        if (id != 0) PostThreadMessageW(id, WM_RESET, 0, 0);
    }

    private const uint WM_RESET = 0x8000 + 3;

    private void Loop()
    {
        // Makes sure this thread has a message queue before anyone posts to it.
        PeekMessageW(out _, 0, 0, 0, PM_NOREMOVE);
        threadId = GetCurrentThreadId();
        keyProc = OnKey; mouseProc = OnMouse; frontProc = OnFront;
        Install();
        foreground = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, frontProc, 0, 0, WINEVENT_OUTOFCONTEXT);
        timer = SetTimer(0, 0, 100, 0);
        while (GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            if (msg.hwnd == 0)
            {
                switch (msg.message)
                {
                    case WM_TIMER when (nuint)msg.wParam == timer: Tick(); continue;
                    case WM_RESET:
                        if (holding) { holding = false; Post(() => Talk?.Invoke(false, false)); }
                        continue;
                }
            }
            TranslateMessage(ref msg); DispatchMessageW(ref msg);
        }
        if (timer != 0) KillTimer(0, timer);
        Uninstall();
        if (foreground != 0) UnhookWinEvent(foreground);
    }

    private void Install()
    {
        var module = GetModuleHandleW(null);
        keyboard = SetWindowsHookExW(WH_KEYBOARD_LL, keyProc!, module, 0);
        var keyError = keyboard == 0 ? Marshal.GetLastWin32Error() : 0;
        mouse = SetWindowsHookExW(WH_MOUSE_LL, mouseProc!, module, 0);
        var mouseError = mouse == 0 ? Marshal.GetLastWin32Error() : 0;
        string? problem = null;
        if (keyboard == 0) problem = $"The talk key does not work: Windows refused the keyboard hook (error {keyError}). Quit Stella and open it again.";
        else if (mouse == 0) problem = $"Clicks do not stop requests: Windows refused the mouse hook (error {mouseError}). Quit Stella and open it again.";
        if (problem is not null) AppLog.Info("hooks", problem);
        lastSeen = (uint)Environment.TickCount;
        if (problem != Problem)
        {
            Problem = problem;
            Post(() => Health?.Invoke(problem));
        }
    }

    private void Uninstall()
    {
        if (keyboard != 0) { UnhookWindowsHookEx(keyboard); keyboard = 0; }
        if (mouse != 0) { UnhookWindowsHookEx(mouse); mouse = 0; }
    }

    private void Post(Action a) => ui.BeginInvoke(a, DispatcherPriority.Input);

    private static bool IsModifier(uint vk) => vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C or 0x14;

    private static bool Down(uint vk) => (GetAsyncKeyState((int)vk) & 0x8000) != 0;

    /// <summary>Every 100 ms on the hook thread.</summary>
    private void Tick()
    {
        var now = Environment.TickCount64;
        var key = talk;
        // A lost key-up would leave the microphone on. Keys that the hook keeps from Windows never show as down, so only the others are checked.
        if (holding && !key.Swallow && now - downAt > 150 && !Down(key.Vk))
        {
            holding = false;
            var only = alone;
            AppLog.Info("hooks", "the talk key was up without a key-up event");
            Post(() => Talk?.Invoke(false, only));
        }
        if (now - lastWatch < 1000) return;
        lastWatch = now;
        // Windows silently removes a low-level hook that answered too slowly. Input that the hooks never saw gives that away.
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return;
        var missed = unchecked((int)(info.dwTime - lastSeen));
        if ((missed > 5000 || keyboard == 0 || mouse == 0) && now - lastReinstall > 30_000)
        {
            lastReinstall = now;
            AppLog.Info("hooks", $"reinstalling the hooks (input {missed} ms after the last hook call)");
            Uninstall();
            Install();
        }
    }

    private nint OnKey(int code, nint wParam, nint lParam)
    {
        lastSeen = (uint)Environment.TickCount;
        if (code < 0) return CallNextHookEx(keyboard, code, wParam, lParam);
        var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
        var msg = (int)wParam;
        var down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
        var up = msg is WM_KEYUP or WM_SYSKEYUP;
        // OsmoDive's own typing is not the owner. Keys other programs inject (PowerToys, AutoHotkey remaps) are.
        if (k.dwExtraInfo == Input.Tag) return CallNextHookEx(keyboard, code, wParam, lParam);
        var key = talk;
        if (k.vkCode == key.Vk)
        {
            if (down)
            {
                var now = Environment.TickCount64;
                if (!holding || Desktop.FreshPress(holding, lastDown, now))
                {
                    // A down long after the last one while "held" means the key-up was lost: end that talk first.
                    if (holding) Post(() => Talk?.Invoke(false, false));
                    holding = true; alone = true; downAt = now;
                    // The Copilot key holds Win and Shift. A blank key now keeps their release from opening Start.
                    if (key.Id == "copilot") Later(Input.Blank);
                    Post(() => Talk?.Invoke(true, true));
                }
                lastDown = now;
            }
            else if (up && holding)
            {
                holding = false;
                var only = alone;
                Post(() => Talk?.Invoke(false, only));
                // Releasing right Alt alone opens the menu bar in many apps. Keep this release from apps and send it again
                // after a blank key, from the hook thread's loop, never inside this callback.
                if (key.Vk == RightAlt) { Later(Input.ReleaseRightAlt); return 1; }
            }
            // Caps Lock, F13 to F24 and the Copilot key never reach apps.
            if (key.Swallow) return 1;
            return CallNextHookEx(keyboard, code, wParam, lParam);
        }
        if (down)
        {
            if (holding)
            {
                // Ctrl+C while holding right Ctrl is a shortcut, not talk.
                if (alone) { alone = false; Post(() => TalkJoined?.Invoke()); }
                Input.OwnerTouched();
            }
            // Typing in OsmoDive's own box or settings is not a takeover.
            else if (!IsModifier(k.vkCode) && Pid(GetForegroundWindow()) != Environment.ProcessId)
            {
                Input.OwnerTouched();
                var escape = k.vkCode == 0x1B;
                Post(() => Touched?.Invoke(escape));
            }
        }
        return CallNextHookEx(keyboard, code, wParam, lParam);
    }

    private nint OnMouse(int code, nint wParam, nint lParam)
    {
        lastSeen = (uint)Environment.TickCount;
        if (code >= 0 && (int)wParam is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN)
        {
            var m = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if (m.dwExtraInfo != Input.Tag)
            {
                // A click on OsmoDive's own windows (the settings, the typed box, the Yes button) is not a takeover,
                // and neither is one on the taskbar or the tray.
                var hit = GetAncestor(WindowFromPoint(m.pt), GA_ROOT);
                if (Pid(hit) != Environment.ProcessId && !App.Front.IsShell(hit))
                {
                    Input.OwnerTouched();
                    Post(() => Touched?.Invoke(false));
                }
            }
        }
        return CallNextHookEx(mouse, code, wParam, lParam);
    }

    private void OnFront(nint hook, uint ev, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (hwnd == 0 || Pid(hwnd) == Environment.ProcessId || App.Front.IsShell(hwnd)) return;
        Post(() => Front?.Invoke(hwnd));
    }

    public void Dispose()
    {
        var id = threadId;
        if (id != 0) PostThreadMessageW(id, WM_QUIT, 0, 0);
    }
}
