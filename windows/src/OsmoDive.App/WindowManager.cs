using OsmoDive.Core;

namespace OsmoDive.App;

/// <summary>
/// Win32 window placement and listing helper respecting taskbar work-area bounds.
/// Uses SetWindowPos, ShowWindow, GetWindowRect, and monitor work areas.
/// </summary>
internal static class WindowManager
{
    private const int SW_MINIMIZE = 6;
    private const int SW_MAXIMIZE = 3;
    private const int SW_RESTORE = 9;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    public static List<(Place Place, nint Hwnd)> ListOpenWindows(int max = 30)
    {
        var list = new List<(Place, nint)>();
        var self = Environment.ProcessId;
        int id = 1;
        Native.EnumWindows((hwnd, _) =>
        {
            if (list.Count >= max) return false;
            try
            {
                if (!Native.IsWindowVisible(hwnd) || Native.Cloaked(hwnd)) return true;
                var pid = Native.Pid(hwnd);
                if (pid == 0 || pid == self) return true;
                if (Front.IsShell(hwnd)) return true;
                var title = Native.Title(hwnd);
                if (string.IsNullOrWhiteSpace(title)) return true;
                var r = Native.Rect(hwnd);
                int w = r.Right - r.Left, h = r.Bottom - r.Top;
                if (w < 80 || h < 50) return true;
                var front = Front.Of(hwnd);
                var label = front is null ? title : $"{front.Name} — {title}";
                var rect = new RectD(r.Left, r.Top, w, h);
                list.Add((new Place(label, rect, pid, id++), hwnd));
            }
            catch (Exception e) { Native.Log("enum windows", e); }
            return true;
        }, 0);
        return list;
    }

    public static List<RectD> ScreenBounds()
    {
        var work = Native.WorkArea(Native.GetForegroundWindow());
        return new List<RectD> { new(work.Left, work.Top, work.Right - work.Left, work.Bottom - work.Top) };
    }

    public static nint FindByName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            var fg = Native.GetForegroundWindow();
            return fg != 0 && Native.Pid(fg) != Environment.ProcessId && !Front.IsShell(fg) ? fg : 0;
        }
        var key = Router.Key(name);
        var open = ListOpenWindows();
        foreach (var (place, hwnd) in open)
        {
            var pKey = Router.Key(place.App);
            if (pKey == key || pKey.Contains(key, StringComparison.Ordinal))
                return hwnd;
        }
        return 0;
    }

    public static (bool Ok, string Message) Apply(WindowAction action, nint hwnd, string? name = null)
    {
        if (hwnd == 0 || !Native.IsWindow(hwnd))
            return (false, string.IsNullOrWhiteSpace(name) ? "No active window to move." : $"Could not find a window called {name}.");

        if (Native.Blocked(Native.Pid(hwnd)))
            return (false, Engine.AdminText);

        var work = Native.WorkArea(hwnd);
        int workW = work.Right - work.Left;
        int workH = work.Bottom - work.Top;
        if (workW <= 0 || workH <= 0) return (false, "Could not read screen bounds.");

        switch (action)
        {
            case WindowAction.Minimize:
                Native.ShowWindow(hwnd, SW_MINIMIZE);
                return (true, "Minimized window");

            case WindowAction.Maximize:
                Native.ShowWindow(hwnd, SW_MAXIMIZE);
                Native.Raise(hwnd);
                return (true, "Maximized window");

            case WindowAction.Restore:
                Native.ShowWindow(hwnd, SW_RESTORE);
                Native.Raise(hwnd);
                return (true, "Restored window");

            case WindowAction.SnapLeft:
                Native.ShowWindow(hwnd, SW_RESTORE);
                Native.SetWindowPos(hwnd, 0, work.Left, work.Top, workW / 2, workH, SWP_NOZORDER | SWP_SHOWWINDOW);
                Native.Raise(hwnd);
                return (true, "Snapped left");

            case WindowAction.SnapRight:
                Native.ShowWindow(hwnd, SW_RESTORE);
                Native.SetWindowPos(hwnd, 0, work.Left + workW / 2, work.Top, workW - workW / 2, workH, SWP_NOZORDER | SWP_SHOWWINDOW);
                Native.Raise(hwnd);
                return (true, "Snapped right");

            case WindowAction.Center:
            {
                Native.ShowWindow(hwnd, SW_RESTORE);
                var r = Native.Rect(hwnd);
                int w = r.Right - r.Left;
                int h = r.Bottom - r.Top;
                if (w <= 0 || w > workW) w = (int)(workW * 0.75);
                if (h <= 0 || h > workH) h = (int)(workH * 0.75);
                int x = work.Left + (workW - w) / 2;
                int y = work.Top + (workH - h) / 2;
                Native.SetWindowPos(hwnd, 0, x, y, w, h, SWP_NOZORDER | SWP_SHOWWINDOW);
                Native.Raise(hwnd);
                return (true, "Centered window");
            }

            default:
                return (false, "Unsupported window action.");
        }
    }
}
