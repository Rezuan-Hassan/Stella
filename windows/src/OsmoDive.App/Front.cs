using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using OsmoDive.Core;

namespace OsmoDive.App;

/// <summary>
/// The window in front and the program it belongs to. <see cref="Exe"/> is what Safety calls the "bundle".
/// Store apps run inside ApplicationFrameHost.exe, so <see cref="AppPid"/> and <see cref="Exe"/> name the real app inside.
/// </summary>
internal sealed record Front(nint Hwnd, int Pid, int AppPid, string Exe, string Name)
{
    private const string FrameHost = "applicationframehost.exe";
    private static readonly ConcurrentDictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Without a frame host, the whole app counts as the same place, as on the Mac.</summary>
    public bool Same(Front? o) => o is not null && Pid == o.Pid && (!IsFrameHost || Hwnd == o.Hwnd);

    private bool IsFrameHost => string.Equals(Path.GetFileName(ExePathOf(Pid) ?? ""), FrameHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>The window title. It is app text, so it never goes in the "App:" line.</summary>
    public string Title => Native.Title(Hwnd);

    /// <summary>The front window, or null when it is OsmoDive's own, a shell surface (taskbar, Start, search) or there is none.</summary>
    public static Front? Current() => Of(Native.GetForegroundWindow());

    /// <summary>Like <see cref="Current"/>, but a shell surface counts. For steps that open one on purpose, such as the notification panel.</summary>
    public static Front? CurrentAny() => Of(Native.GetForegroundWindow(), shell: true);

    /// <summary>
    /// True for the taskbar, the tray and its overflow, task view, Start, search, the action centre and other shell
    /// surfaces, and for invisible or cloaked windows. None of them is an app to control or return to.
    /// </summary>
    public static bool IsShell(nint hwnd)
    {
        if (hwnd == 0) return true;
        try
        {
            var cls = Native.ClassName(hwnd);
            var exe = cls == "Windows.UI.Core.CoreWindow" ? Native.ExePath(Native.Pid(hwnd)) : null;
            return Desktop.IsShell(cls, exe, Native.IsWindowVisible(hwnd), Native.Cloaked(hwnd));
        }
        catch (Exception e) { Native.Log("shell check", e); return false; }
    }

    public static Front? Of(nint hwnd, bool shell = false)
    {
        if (hwnd == 0) return null;
        if (!shell && IsShell(hwnd)) return null;
        int pid;
        try { pid = Native.Pid(hwnd); }
        catch (Exception e) { Native.Log("front pid", e); return null; }
        if (pid == 0 || pid == Environment.ProcessId) return null;
        var appPid = pid;
        string? path = null;
        try { path = ExePathOf(pid); }
        catch (Exception e) { Native.Log("front exe", e); }
        if (string.Equals(Path.GetFileName(path ?? ""), FrameHost, StringComparison.OrdinalIgnoreCase))
        {
            // The real Store app is a child window of another process.
            var inner = 0;
            try
            {
                Native.EnumChildWindows(hwnd, (child, _) =>
                {
                    var p = Native.Pid(child);
                    if (p != pid && p != 0) { inner = p; return false; }
                    return true;
                }, 0);
                if (inner != 0) { appPid = inner; path = ExePathOf(inner) ?? path; }
            }
            catch (Exception e) { Native.Log("front child", e); }
        }
        var exe = Path.GetFileName(path ?? "");
        return new Front(hwnd, pid, appPid, exe, NameOf(path, hwnd, appPid));
    }

    private static string? ExePathOf(int pid)
    {
        try { return Native.ExePath(pid); }
        catch { return null; }
    }

    /// <summary>The name people use for the app: file description, process name, or window title fallback for elevated windows.</summary>
    private static string NameOf(string? path, nint hwnd, int pid)
    {
        if (!string.IsNullOrEmpty(path))
        {
            return Names.GetOrAdd(path, p =>
            {
                try
                {
                    var d = FileVersionInfo.GetVersionInfo(p).FileDescription?.Trim();
                    if (!string.IsNullOrEmpty(d) && d.Length <= 40) return d;
                }
                catch (Exception e) { Native.Log("name", e); }
                return Path.GetFileNameWithoutExtension(p);
            });
        }
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!string.IsNullOrWhiteSpace(proc.ProcessName)) return proc.ProcessName;
        }
        catch { /* Elevated/protected process: fall back to window title below. */ }
        try
        {
            var title = Native.Title(hwnd);
            if (!string.IsNullOrWhiteSpace(title)) return Native.Prefix(title.Trim(), 40);
        }
        catch { }
        return "App";
    }

    /// <summary>
    /// Windows of the same program above this one that belong to it: owned by it, or a menu, a combo list or a Chromium
    /// popup. Shell windows, the desktop, tooltips and tool windows never count. A Store app's frame host holds every
    /// Store app, so it has none.
    /// </summary>
    public List<nint> Popups(int most = 4)
    {
        var found = new List<nint>();
        if (IsFrameHost) return found;
        var self = Hwnd;
        var pid = Pid;
        Native.EnumWindows((h, _) =>
        {
            // EnumWindows goes from the top of the Z order down, so everything before this window is above it.
            if (h == self) return false;
            try
            {
                if (Native.IsWindowVisible(h) && Native.Pid(h) == pid && !Native.Cloaked(h))
                {
                    var r = Native.Rect(h);
                    if (r.Right - r.Left > 4 && r.Bottom - r.Top > 4)
                    {
                        var style = (long)Native.GetWindowLongPtr(h, Native.GWL_STYLE);
                        var ex = (long)Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE);
                        if (Desktop.IsPopupOf(Native.ClassName(h), OwnedBy(h, self), (style & Native.WS_POPUP) != 0, (ex & Native.WS_EX_TOOLWINDOW) != 0, Exe))
                            found.Add(h);
                    }
                }
            }
            catch (Exception e) { Native.Log("popups", e); }
            return found.Count < most;
        }, 0);
        return found;
    }

    /// <summary>True when the owner chain of <paramref name="h"/> reaches <paramref name="top"/>.</summary>
    private static bool OwnedBy(nint h, nint top)
    {
        var owner = Native.GetWindow(h, Native.GW_OWNER);
        for (int n = 0; n < 8 && owner != 0; n++)
        {
            if (owner == top) return true;
            owner = Native.GetWindow(owner, Native.GW_OWNER);
        }
        return false;
    }
}
