using System.IO;
using System.Text;

namespace OsmoDive.App;

/// <summary>
/// %LOCALAPPDATA%\Stella\logs\app.log: what failed and where (type, message, stack). It never holds what the user
/// said or typed. At 1 MB it moves to app.1.log and starts again, so it never grows past about 2 MB.
/// </summary>
internal static class AppLog
{
    private static readonly object Gate = new();
    private const long Most = 1_000_000;

    public static string Folder => Path.Combine(Settings.LocalFolder, "logs");
    public static string FilePath => Path.Combine(Folder, "app.log");

    public static void Info(string what, string text) => Write($"{what}: {Clip(text, 600)}");

    public static void Error(string what, Exception e)
    {
        var sb = new StringBuilder();
        sb.Append(what).Append(": ").Append(e.GetType().FullName).Append(": ").Append(Clip(e.Message, 300));
        for (var inner = e.InnerException; inner is not null; inner = inner.InnerException)
            sb.Append(" <- ").Append(inner.GetType().FullName).Append(": ").Append(Clip(inner.Message, 200));
        if (e.StackTrace is { Length: > 0 } stack) sb.Append('\n').Append(stack);
        Write(sb.ToString());
    }

    private static string Clip(string s, int n) => s.Length <= n ? s : s[..n] + "...";

    private static void Write(string line)
    {
        System.Diagnostics.Debug.WriteLine("Stella " + line);
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Folder);
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length > Most) File.Move(FilePath, Path.Combine(Folder, "app.1.log"), true);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.CurrentManagedThreadId}] {line}\n");
            }
        }
        catch (Exception) { /* A log that cannot be written must never break the app. */ }
    }
}

/// <summary>
/// Lightweight diagnostic log written to windows/stella-debug.log (falls back to %LOCALAPPDATA%\Stella\logs\stella-debug.log)
/// capturing startup steps, lifecycle events, and unhandled exceptions without showing MessageBox popups.
/// </summary>
internal static class DebugLog
{
    private static readonly object Gate = new();
    private static string? cachedPath;

    public static string FilePath => cachedPath ??= ResolvePath();

    private static string ResolvePath()
    {
        try
        {
            var dir = AppContext.BaseDirectory;
            for (int depth = 0; depth < 7 && !string.IsNullOrEmpty(dir); depth++)
            {
                if (File.Exists(Path.Combine(dir, "OsmoDive.Windows.slnx")))
                    return Path.Combine(dir, "stella-debug.log");
                var winDir = Path.Combine(dir, "windows");
                if (File.Exists(Path.Combine(winDir, "OsmoDive.Windows.slnx")))
                    return Path.Combine(winDir, "stella-debug.log");
                dir = Path.GetDirectoryName(dir) ?? "";
            }
            var cwd = Environment.CurrentDirectory;
            if (File.Exists(Path.Combine(cwd, "OsmoDive.Windows.slnx")))
                return Path.Combine(cwd, "stella-debug.log");
        }
        catch { }
        return Path.Combine(AppLog.Folder, "stella-debug.log");
    }

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                var path = FilePath;
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [pid={Environment.ProcessId}] {message}{Environment.NewLine}");
            }
        }
        catch { }
    }

    public static void Exception(string source, Exception? ex)
    {
        if (ex is null) { Write($"EXCEPTION [{source}]: (null)"); return; }
        Write($"EXCEPTION [{source}]: {ex.GetType().FullName}: {ex.Message}{Environment.NewLine}{ex.StackTrace}");
    }
}
