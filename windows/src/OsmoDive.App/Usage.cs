using System.Windows;
using OsmoDive.Core;

namespace OsmoDive.App;

/// <summary>Telemetry is disabled in Stella; all methods are no-ops.</summary>
internal static class Usage
{
    public static bool BlockedByEnvironment => true;
    public static void Start(Settings settings) { }
    public static void Finish() { }
    public static void Saved(Settings s) { }
    public static void Task(bool failed, bool stopped, int steps, double totalMs, double? firstMs, string errorKind, string lane) { }
    public static void Setup(string step, string status, string? kind = null, double? seconds = null) { }
    public static void Mic(bool ok) { }
    public static void Speech(SpeechEngine engine, double? installSeconds = null, double? loadMs = null) { }
    public static void Error(Exception e, string source, bool fatal) { }
    public static UIElement Notice(bool welcome) => new FrameworkElement { Visibility = Visibility.Collapsed };
}
