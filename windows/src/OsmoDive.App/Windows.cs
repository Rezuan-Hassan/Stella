using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using OsmoDive.Core;
using static OsmoDive.App.Native;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace OsmoDive.App;

internal static class Look
{
    public static readonly Brush Ink = Frozen(Color.FromRgb(0xF2, 0xF2, 0xF2));
    public static readonly Brush Soft = Frozen(Color.FromRgb(0xA8, 0xA8, 0xA8));
    public static readonly Brush Panel = Frozen(Color.FromArgb(0xEE, 0x16, 0x16, 0x18));
    public static readonly Brush Ground = Frozen(Color.FromRgb(0x16, 0x16, 0x18));
    public static readonly Brush Card = Frozen(Color.FromRgb(0x1F, 0x1F, 0x23));
    public static readonly Brush Line = Frozen(Color.FromRgb(0x2E, 0x2E, 0x34));
    public static readonly Brush Accent = Frozen(Color.FromRgb(0xE8, 0x8A, 0x3C));
    public static readonly Brush Good = Frozen(Color.FromRgb(0x6F, 0xCF, 0x97));
    public static readonly Brush Warn = Frozen(Color.FromRgb(0xF0, 0xB4, 0x6A));
    public static readonly FontFamily Font = new("Segoe UI Variable Text, Segoe UI");

    private static SolidColorBrush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    /// <summary>
    /// Only the pill is left out of screenshots and screen recordings, so the AI and recordings never see it. Settings and the
    /// typed box stay visible, so the owner can share them when asking for help. A refusal (older Windows) changes nothing.
    /// </summary>
    public static void Protect(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd != 0) _ = SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
    }

    private const string StylesXaml = """
        <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Style TargetType="Button">
            <Setter Property="Foreground" Value="#F2F2F2"/>
            <Setter Property="Background" Value="#2A2A2E"/>
            <Setter Property="BorderBrush" Value="#3A3A40"/>
            <Setter Property="Padding" Value="14,6"/>
            <Setter Property="Cursor" Value="Hand"/>
            <Setter Property="Template">
              <Setter.Value>
                <ControlTemplate TargetType="Button">
                  <Border x:Name="b" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="1" CornerRadius="8" Padding="{TemplateBinding Padding}">
                    <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                  </Border>
                  <ControlTemplate.Triggers>
                    <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="b" Property="Background" Value="#38383E"/></Trigger>
                    <Trigger Property="IsPressed" Value="True"><Setter TargetName="b" Property="Background" Value="#44444A"/></Trigger>
                    <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="b" Property="BorderBrush" Value="#E88A3C"/></Trigger>
                    <Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.5"/></Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
              </Setter.Value>
            </Setter>
          </Style>
          <Style x:Key="Chip" TargetType="RadioButton">
            <Setter Property="Foreground" Value="#D8D8D8"/>
            <Setter Property="Margin" Value="0,0,6,6"/>
            <Setter Property="Cursor" Value="Hand"/>
            <Setter Property="Template">
              <Setter.Value>
                <ControlTemplate TargetType="RadioButton">
                  <Border x:Name="b" Background="#242428" BorderBrush="#3A3A40" BorderThickness="1" CornerRadius="14" Padding="12,5">
                    <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                  </Border>
                  <ControlTemplate.Triggers>
                    <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="b" Property="Background" Value="#303036"/></Trigger>
                    <Trigger Property="IsChecked" Value="True">
                      <Setter TargetName="b" Property="Background" Value="#3A2A1E"/>
                      <Setter TargetName="b" Property="BorderBrush" Value="#E88A3C"/>
                      <Setter Property="Foreground" Value="#FFFFFF"/>
                    </Trigger>
                    <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="b" Property="BorderBrush" Value="#E88A3C"/></Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
              </Setter.Value>
            </Setter>
          </Style>
        </ResourceDictionary>
        """;

    private static ResourceDictionary? styles;
    private static bool stylesFailed;

    /// <summary>The dark button and chip styles. A parse failure is logged once and leaves the default look.</summary>
    public static ResourceDictionary? Styles()
    {
        if (styles is not null || stylesFailed) return styles;
        try { styles = (ResourceDictionary)XamlReader.Parse(StylesXaml); }
        catch (Exception e) { stylesFailed = true; Log("styles", e); }
        return styles;
    }

    /// <summary>The pill's colours for a normal window: dark ground, light text, a dark title bar.</summary>
    public static void Dark(Window w)
    {
        w.Background = Ground;
        w.Foreground = Ink;
        w.FontFamily = Font;
        w.FontSize = 13;
        if (Styles() is { } s) w.Resources.MergedDictionaries.Add(s);
        w.SourceInitialized += (_, _) =>
        {
            try { DarkTitle(new WindowInteropHelper(w).Handle); } catch (Exception e) { Log("dark title", e); }
        };
    }

    public static Style? Chip => Styles()?["Chip"] as Style;
}

/// <summary>
/// The pill at the bottom centre: listening, thinking, the current step, the result. One fixed window spans the bottom of the
/// work area, so a new text never resizes or moves it; the pill sits centred inside. It never takes focus. It lets clicks
/// through, except on Yes and No while it asks (the clear part around the pill always lets clicks through).
/// </summary>
internal sealed class Overlay : Window
{
    private const double StripDip = 170;
    private readonly TextBlock text = new() { Foreground = Look.Ink, FontSize = 15, TextWrapping = TextWrapping.Wrap, MaxWidth = 560, VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.Font };
    private readonly Ellipse dot = new() { Width = 9, Height = 9, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel buttons = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 0, 0, 0), Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
    private nint hwnd;
    private bool clickable;
    /// <summary>The monitor's work area and DPI while a request runs, so the pill does not jump between screens mid-job.</summary>
    private (RECT Work, uint Dpi)? locked;
    private (RECT Work, uint Dpi)? last;

    public event Action<bool>? Answered;

    public Overlay()
    {
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent; Topmost = true;
        ShowInTaskbar = false; ShowActivated = false; ResizeMode = ResizeMode.NoResize; SizeToContent = SizeToContent.Manual;
        Width = 10; Height = 10; Left = -32000; Top = -32000;
        Title = "Stella";
        if (Look.Styles() is { } s) Resources.MergedDictionaries.Add(s);
        Button Make(string label, bool yes)
        {
            var b = new Button { Content = label, Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(6, 0, 0, 0), Focusable = false };
            b.Click += (_, _) => Answered?.Invoke(yes);
            return b;
        }
        buttons.Children.Add(Make("Yes", true));
        buttons.Children.Add(Make("No", false));
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(dot); row.Children.Add(text); row.Children.Add(buttons);
        var pill = new Border
        {
            Background = Look.Panel, CornerRadius = new CornerRadius(20), Padding = new Thickness(18, 10, 18, 10), Child = row,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 24), MaxWidth = 720,
        };
        Content = new Grid { Background = Brushes.Transparent, Children = { pill } };
        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Restyle(false);
            Look.Protect(this);
            HwndSource.FromHwnd(hwnd)?.AddHook(OnMessage);
        };
    }

    /// <summary>WPF resizes the window itself when it moves to a screen with another scale. Put it back afterwards.</summary>
    private nint OnMessage(nint h, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_DPICHANGED) Dispatcher.BeginInvoke(() => { if (last is { } a) Place(a, true); });
        return 0;
    }

    /// <summary>Click-through unless it asks a question. Never activates, never shows in Alt+Tab.</summary>
    private void Restyle(bool click)
    {
        clickable = click;
        if (hwnd == 0) return;
        var ex = (long)GetWindowLongPtr(hwnd, GWL_EXSTYLE) | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
        ex = click ? ex & ~WS_EX_TRANSPARENT : ex | WS_EX_TRANSPARENT;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, (nint)ex);
    }

    /// <summary>The screen of the app being worked on: the front app, else the last app, else the one under the pointer.</summary>
    private static (RECT Work, uint Dpi) AreaFor(Engine e)
    {
        var target = GetForegroundWindow();
        if (target == 0 || Pid(target) == Environment.ProcessId || Front.IsShell(target)) target = e.LastApp;
        nint mon;
        if (target != 0 && IsWindow(target)) mon = MonitorFromWindow(target, MONITOR_DEFAULTTONEAREST);
        else { GetCursorPos(out var p); mon = MonitorFromPoint(p, MONITOR_DEFAULTTONEAREST); }
        var info = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        var work = GetMonitorInfoW(mon, ref info) ? info.rcWork : new RECT { Right = 1280, Bottom = 800 };
        uint dpi = 96;
        try { if (GetDpiForMonitor(mon, MDT_EFFECTIVE_DPI, out var x, out _) == 0 && x > 0) dpi = x; } catch (Exception ex) { Log("dpi", ex); }
        return (work, dpi);
    }

    /// <summary>Across the bottom of the work area, above the taskbar. Physical pixels, so every monitor scale works.</summary>
    private void Place((RECT Work, uint Dpi) area, bool force = false)
    {
        if (hwnd == 0) return;
        last = area;
        var w = area.Work;
        var height = (int)Math.Ceiling(StripDip * area.Dpi / 96.0);
        int x = w.Left, y = w.Bottom - height, width = w.Right - w.Left;
        var me = Rect(hwnd);
        if (!force && me.Left == x && me.Top == y && me.Right - me.Left == width && me.Bottom - me.Top == height)
        {
            // Same place: only make sure it is still above other top-most windows.
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            return;
        }
        SetWindowPos(hwnd, HWND_TOPMOST, x, y, width, height, SWP_NOACTIVATE);
    }

    public void Show(Engine e)
    {
        if (!e.Visible)
        {
            Hide();
            if (!e.Running) locked = null;
            return;
        }
        text.Text = e.Status;
        dot.Fill = e.Listening ? Brushes.IndianRed : e.Phase == Phase.Idle ? Look.Soft : Look.Accent;
        var asking = e.Question is not null && !e.Listening;
        buttons.Visibility = asking ? Visibility.Visible : Visibility.Collapsed;
        if (hwnd == 0) new WindowInteropHelper(this).EnsureHandle();
        if (asking != clickable) Restyle(asking);
        (RECT, uint) area;
        if (e.Running && locked is { } l) area = l;
        else
        {
            area = AreaFor(e);
            locked = e.Running ? area : null;
        }
        Place(area);
        if (!IsVisible) Show();
    }
}

/// <summary>
/// Compact, non-intrusive confirmation popup shown before destructive or irreversible steps.
/// Supports Enter (confirm), Esc (cancel), or clicking the buttons.
/// </summary>
internal sealed class ConfirmPopup : Window
{
    private readonly TextBlock message = new() { Foreground = Look.Ink, FontSize = 14, TextWrapping = TextWrapping.Wrap, MaxWidth = 360, Margin = new Thickness(0, 0, 0, 12), FontFamily = Look.Font };
    public event Action<bool>? Answered;

    public ConfirmPopup()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Title = "Stella — Confirm";
        if (Look.Styles() is { } s) Resources.MergedDictionaries.Add(s);

        var title = new TextBlock { Text = "Confirm action", Foreground = Look.Warn, FontWeight = FontWeights.SemiBold, FontSize = 13, Margin = new Thickness(0, 0, 0, 4), FontFamily = Look.Font };
        var confirmBtn = new Button { Content = "Confirm (Enter)", Padding = new Thickness(12, 5, 12, 5), BorderBrush = Look.Accent };
        var cancelBtn = new Button { Content = "Cancel (Esc)", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8, 0, 0, 0) };
        confirmBtn.Click += (_, _) => Answered?.Invoke(true);
        cancelBtn.Click += (_, _) => Answered?.Invoke(false);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(confirmBtn);
        buttons.Children.Add(cancelBtn);

        var body = new StackPanel();
        body.Children.Add(title);
        body.Children.Add(message);
        body.Children.Add(buttons);

        Content = new Border
        {
            Background = Look.Panel,
            BorderBrush = Look.Warn,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 12, 16, 12),
            Child = body,
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; Answered?.Invoke(true); }
            else if (e.Key == Key.Escape) { e.Handled = true; Answered?.Invoke(false); }
        };
    }

    public void ShowQuestion(string? question)
    {
        if (string.IsNullOrEmpty(question))
        {
            if (IsVisible) Hide();
            return;
        }
        message.Text = question;
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - 420;
        Top = wa.Bottom - 150;
        if (!IsVisible) Show();
        Activate();
        Focus();
    }
}

/// <summary>The typed request box (the typed-box hotkey or the tray). It hands the request back to the app that was in front.</summary>
internal sealed class AskBox : Window
{
    private readonly TextBox box = new() { FontSize = 16, Padding = new Thickness(8), BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = Look.Ink, CaretBrush = Look.Ink, FontFamily = Look.Font };
    private readonly TextBlock hint = new() { Foreground = Look.Soft, FontSize = 12, Margin = new Thickness(8, 0, 8, 6), FontFamily = Look.Font };
    private nint target;

    /// <summary>The words and the app that was in front when the box opened.</summary>
    public event Action<string, nint>? Sent;

    public AskBox()
    {
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent; Topmost = true;
        ShowInTaskbar = false; ResizeMode = ResizeMode.NoResize; Width = 620; SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; Title = "Type a request";
        hint.Text = "Type a request, then press Enter. Esc closes.";
        var stack = new StackPanel();
        stack.Children.Add(box); stack.Children.Add(hint);
        Content = new Border { Background = Look.Panel, CornerRadius = new CornerRadius(14), Padding = new Thickness(10), Child = stack };
        Deactivated += (_, _) => Hide();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { Hide(); e.Handled = true; }
            else if (e.Key == Key.Enter && box.Text.Trim().Length > 0)
            {
                var t = box.Text.Trim();
                box.Clear();
                e.Handled = true;
                Sent?.Invoke(t, target);
            }
        };
    }

    /// <summary>Opens in front with the cursor in the box. <paramref name="app"/> is the app the request is for.</summary>
    public void Open(nint app)
    {
        target = app;
        Show();
        Activate();
        var me = new WindowInteropHelper(this).Handle;
        if (!IsActive && me != 0) Raise(me);
        box.Focus();
        Keyboard.Focus(box);
    }
}

/// <summary>
/// The speech part of settings and the welcome window. Parakeet is the recommended default; Whisper is the smaller option.
/// Only the buttons here start a download, never the talk key. It follows <see cref="SpeechSetup.Changed"/> (worker threads).
/// </summary>
internal sealed class SpeechSetupPanel : StackPanel
{
    private readonly Main main;
    private readonly TextBlock state = new() { Foreground = Look.Soft, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock stage = new() { Foreground = Look.Soft, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar bar = new() { Height = 6, Minimum = 0, Maximum = 100, Margin = new Thickness(0, 8, 0, 0), Foreground = Look.Accent, Background = Look.Line, BorderThickness = new Thickness(0) };
    private readonly Button setup = new() { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(20, 10, 20, 10), FontWeight = FontWeights.SemiBold, Background = new SolidColorBrush(Color.FromRgb(0x5A, 0x3A, 0x1E)), BorderBrush = Look.Accent, Foreground = Brushes.White };
    private readonly Button retry = new() { Content = "Try again", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
    private readonly Button cancel = new() { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Button other = new() { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(10, 3, 10, 3), FontSize = 12 };
    private readonly WrapPanel whisperChips;
    private CancellationTokenSource? install;

    public SpeechSetupPanel(Main main)
    {
        this.main = main;
        var s = main.Settings;
        Children.Add(state);
        Children.Add(setup);
        Children.Add(retry);
        Children.Add(bar);
        Children.Add(stage);
        Children.Add(cancel);
        Children.Add(other);
        whisperChips = SettingsWindow.Chips("speech", new[] { "Whisper: fast (base.en)", "Whisper: more accurate (small.en)" }, s.Speech == "small.en" ? 1 : 0, i =>
        {
            s.Speech = i == 1 ? "small.en" : "base.en";
            SpeechSetup.WhisperModel = s.Speech;
            main.Save();
        });
        whisperChips.Margin = new Thickness(0, 10, 0, 0);
        Children.Add(whisperChips);
        Children.Add(SettingsWindow.Note("Speech is turned into text on this PC. Audio never leaves it."));
        setup.Click += (_, _) => Start(SpeechSetup.Preferred);
        retry.Click += (_, _) => Start(SpeechSetup.Preferred);
        cancel.Click += (_, _) => SpeechSetup.Cancel();
        other.Click += (_, _) =>
        {
            var next = SpeechSetup.Preferred == SpeechEngine.Parakeet ? SpeechEngine.Whisper : SpeechEngine.Parakeet;
            SpeechSetup.Preferred = next;
            s.Engine = next == SpeechEngine.Whisper ? "whisper" : "parakeet";
            main.Save();
            if (!SpeechSetup.Installed(next)) Start(next);
        };
        Loaded += (_, _) => { SpeechSetup.Changed -= OnChanged; SpeechSetup.Changed += OnChanged; Refresh(); };
        Unloaded += (_, _) => SpeechSetup.Changed -= OnChanged;
        Refresh();
    }

    /// <summary>Called on worker threads.</summary>
    private void OnChanged() => Dispatcher.BeginInvoke(Refresh);

    /// <summary>Stops listening for changes; the window calls this when it closes.</summary>
    public void Detach() => SpeechSetup.Changed -= OnChanged;

    private async void Start(SpeechEngine engine)
    {
        install?.Dispose();
        install = new CancellationTokenSource();
        try
        {
            await SpeechSetup.StartInstall(engine, new Progress<SpeechProgress>(_ => Refresh()), install.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is DiveError) { }
        catch (Exception e) { Log("speech setup", e); }
        Refresh();
    }

    private static string EngineName(SpeechEngine e) => e == SpeechEngine.Parakeet ? "Parakeet" : "Whisper";

    public void Refresh()
    {
        var st = SpeechSetup.Status;
        var pref = st.Preferred;
        var prefInstalled = pref == SpeechEngine.Parakeet ? st.ParakeetInstalled : st.WhisperInstalled;
        var busy = st.Installing is not null;
        var ready = st.Active == pref;
        var errorText = busy ? null : st.Error;

        state.Text = errorText ?? (busy ? $"Setting up {EngineName(st.Installing!.Engine)} speech." : ready ? $"{EngineName(pref)} speech is on."
            : st.Active is { } a ? $"{EngineName(a)} speech is on. {EngineName(pref)} is not set up yet."
            : "Speech is not set up yet. The talk key works once it is.");
        state.Foreground = errorText is not null ? Look.Warn : ready || (st.Active is not null && !busy) ? Look.Good : busy ? Look.Soft : Look.Warn;

        setup.Content = pref == SpeechEngine.Parakeet
            ? "Set up Parakeet speech (recommended, " + SpeechSetup.SizeText(SpeechEngine.Parakeet) + ")"
            : "Set up Whisper speech (" + SpeechSetup.SizeText(SpeechEngine.Whisper) + ")";
        setup.Visibility = !prefInstalled && !busy && errorText is null ? Visibility.Visible : Visibility.Collapsed;
        retry.Visibility = errorText is not null ? Visibility.Visible : Visibility.Collapsed;

        bar.Visibility = stage.Visibility = cancel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (st.Installing is { } p)
        {
            bar.IsIndeterminate = p.Stage != SpeechStage.Downloading;
            bar.Value = p.Fraction * 100;
            stage.Text = p.Stage switch
            {
                SpeechStage.Downloading => $"Downloading {(int)(p.Fraction * 100)}%",
                SpeechStage.Checking => "Checking",
                SpeechStage.Unpacking => "Unpacking",
                SpeechStage.Loading => "Loading",
                SpeechStage.Ready => "Ready",
                _ => "Working",
            };
        }

        other.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        other.Content = pref == SpeechEngine.Parakeet
            ? "Use Whisper instead" + (st.WhisperInstalled ? "" : " (smaller download, " + SpeechSetup.SizeText(SpeechEngine.Whisper) + ")")
            : "Use Parakeet instead (recommended)";
        whisperChips.Visibility = pref == SpeechEngine.Whisper ? Visibility.Visible : Visibility.Collapsed;
    }
}

/// <summary>
/// Settings, and on first launch the welcome window: Gemini API key, speech, microphone, talk key, and typed-box hotkey.
/// Dark, in the pill's colours.
/// </summary>
internal sealed class SettingsWindow : Window
{
    private readonly Main main;
    private readonly bool welcome;
    private readonly TextBlock apiState = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly PasswordBox apiBox = new() { Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(8, 6, 8, 6), Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2E)), Foreground = Look.Ink, BorderBrush = Look.Line };
    private readonly Button useGeminiBtn = new() { Content = "Use Gemini", Padding = new Thickness(12, 5, 12, 5) };
    private readonly Button useOllamaBtn = new() { Content = "Use Ollama", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8, 0, 0, 0) };
    private readonly Button saveKeyBtn = new() { Content = "Save key to .env", BorderBrush = Look.Accent };
    private readonly Button testKeyBtn = new() { Content = "Test", Margin = new Thickness(8, 0, 0, 0) };
    private readonly TextBlock apiNote = Note("");
    private readonly TextBlock aiStudioLink = new() { Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock mic = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
    private readonly ComboBox micPick = new() { Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 280 };
    private bool fillingMics;
    private readonly TextBlock typed = new() { TextWrapping = TextWrapping.Wrap, Foreground = Look.Soft, Margin = new Thickness(0, 2, 0, 0) };
    private readonly TextBlock hooks = new() { TextWrapping = TextWrapping.Wrap, Foreground = Look.Warn, Margin = new Thickness(0, 12, 0, 0) };
    private readonly SpeechSetupPanel speech;

    public SettingsWindow(Main main, bool welcome)
    {
        this.main = main; this.welcome = welcome;
        var settings = main.Settings;
        Look.Dark(this);
        Title = welcome ? "Welcome to Stella" : "Stella settings";
        Width = 520; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.CanMinimize;
        MaxHeight = SystemParameters.WorkArea.Height * 0.92;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        speech = new SpeechSetupPanel(main);
        var s = new StackPanel { Margin = new Thickness(24, 18, 24, 22) };

        if (welcome)
        {
            s.Children.Add(new TextBlock { Text = "Welcome to Stella", FontSize = 22, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
            s.Children.Add(Note(main.Engine.Config.IsOllama
                ? $"Hold a key (or turn on Hands-Free mode), say what you want done on this PC, and Stella handles it locally with Ollama ({main.Engine.Config.OllamaModel})."
                : "Hold a key (or turn on Hands-Free mode), say what you want done on this PC, and Stella handles it with Gemini."));
        }

        var apiCard = Card("AI Provider");
        var switchRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 4) };
        useGeminiBtn.Click += (_, _) => main.SwitchProvider("gemini");
        useOllamaBtn.Click += (_, _) => main.SwitchProvider("ollama");
        switchRow.Children.Add(useGeminiBtn);
        switchRow.Children.Add(useOllamaBtn);
        apiCard.Children.Add(switchRow);
        apiCard.Children.Add(apiState);
        apiCard.Children.Add(apiBox);
        var apiButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        saveKeyBtn.Click += (_, _) =>
        {
            var raw = apiBox.Password.Trim();
            if (!StellaConfig.IsValidKey(raw))
            {
                apiState.Text = "Please paste a valid Gemini API key first.";
                apiState.Foreground = Look.Warn;
                return;
            }
            var savedAt = main.Engine.SaveApiKey(raw);
            apiBox.Clear();
            apiState.Text = $"Saved to {System.IO.Path.GetFileName(savedAt)}. Gemini ready ({main.Engine.Config.Model}).";
            apiState.Foreground = Look.Good;
        };
        testKeyBtn.Click += (_, _) => _ = main.Engine.TestApiKeyAsync();
        apiButtons.Children.Add(saveKeyBtn);
        apiButtons.Children.Add(testKeyBtn);
        apiCard.Children.Add(apiButtons);
        var h = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("Get a free Gemini API key (Google AI Studio)")) { Foreground = Look.Accent };
        h.Click += (_, _) => Apps.Shell("https://aistudio.google.com/apikey");
        aiStudioLink.Inlines.Add(h);
        apiCard.Children.Add(aiStudioLink);
        apiCard.Children.Add(apiNote);
        s.Children.Add(apiCard.Parent as UIElement);

        var speechCard = Card("Speech");
        speechCard.Children.Add(speech);
        s.Children.Add(speechCard.Parent as UIElement);

        var micCard = Card("Microphone");
        micCard.Children.Add(mic);
        micCard.Children.Add(micPick);
        micPick.SelectionChanged += (_, _) =>
        {
            if (fillingMics || micPick.SelectedItem is not ComboBoxItem { Tag: var tag }) return;
            main.SetMic(tag as string);
        };
        var privacy = new Button { Content = "Open microphone privacy settings", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        privacy.Click += (_, _) => Apps.Shell("ms-settings:privacy-microphone");
        micCard.Children.Add(privacy);
        s.Children.Add(micCard.Parent as UIElement);


        var talkCard = Card("Talk key");
        var keys = Desktop.TalkKeys.ToList();
        var main4 = keys.Take(4).ToList();
        var fkeys = keys.Skip(4).ToList();
        var fPick = new ComboBox { Width = 120, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
        foreach (var k in fkeys) fPick.Items.Add(new ComboBoxItem { Content = k.Name, Tag = k.Id });
        var current = fkeys.FindIndex(k => k.Id == settings.Hotkey);
        fPick.SelectedIndex = Math.Max(0, current);
        fPick.Visibility = current >= 0 ? Visibility.Visible : Visibility.Collapsed;
        fPick.SelectionChanged += (_, _) =>
        {
            if (fPick.SelectedItem is ComboBoxItem { Tag: string id } && fPick.IsVisible) { settings.Hotkey = id; main.Save(); }
        };
        void PickTalk(Desktop.TalkKey k) { settings.Hotkey = k.Id; main.Save(); }
        var names = main4.Select(k => Capital(k.Name)).Append("Other key").ToArray();
        talkCard.Children.Add(Chips("talk", names, current >= 0 ? 4 : main4.FindIndex(k => k.Id == settings.Hotkey), i =>
        {
            if (i < 4) { fPick.Visibility = Visibility.Collapsed; PickTalk(main4[i]); }
            else { fPick.Visibility = Visibility.Visible; PickTalk(fkeys[Math.Max(0, fPick.SelectedIndex)]); }
        }));
        talkCard.Children.Add(fPick);
        talkCard.Children.Add(Note("Hold it and speak, let go to send. Caps Lock, the Copilot key and F13 to F24 stop doing their usual job while chosen."));
        s.Children.Add(talkCard.Parent as UIElement);

        var handsFreeCard = Card("Hands-Free Mode");
        handsFreeCard.Children.Add(Chips("handsfree", new[] { "Off", "On" }, settings.HandsFree ? 1 : 0, i =>
        {
            main.SetHandsFree(i == 1);
        }));
        handsFreeCard.Children.Add(new TextBlock { Text = "Wake word", Foreground = Look.Soft, Margin = new Thickness(0, 10, 0, 4) });
        handsFreeCard.Children.Add(Chips("wakeword", new[] { "stella", "hey stella" }, settings.WakeWord == "hey stella" ? 1 : 0, i =>
        {
            settings.WakeWord = i == 1 ? "hey stella" : "stella";
            main.Save();
        }));
        var sensLabel = new TextBlock { Text = $"Mic sensitivity threshold ({settings.VadThreshold:0.000})", Foreground = Look.Soft, Margin = new Thickness(0, 10, 0, 2) };
        var sensSlider = new Slider { Minimum = 0.005, Maximum = 0.10, Value = settings.VadThreshold, TickFrequency = 0.005, SmallChange = 0.005, LargeChange = 0.01 };
        sensSlider.ValueChanged += (_, e) =>
        {
            settings.VadThreshold = Math.Round(e.NewValue, 3);
            sensLabel.Text = $"Mic sensitivity threshold ({settings.VadThreshold:0.000})";
            main.UpdateHandsFreeConfig();
        };
        handsFreeCard.Children.Add(sensLabel);
        handsFreeCard.Children.Add(sensSlider);
        handsFreeCard.Children.Add(Note("All wake-word listening runs locally on this PC. Audio is only sent as text to Gemini after you say the wake word."));
        s.Children.Add(handsFreeCard.Parent as UIElement);

        var typeCard = Card("Typed box");
        var combos = Desktop.TypeCombos.ToList();
        typeCard.Children.Add(Chips("typed", combos.Select(c => c.Name).ToArray(), combos.FindIndex(c => c.Id == settings.TypeHotkey), i =>
        {
            settings.TypeHotkey = combos[i].Id;
            main.Save();
        }));
        typeCard.Children.Add(typed);
        s.Children.Add(typeCard.Parent as UIElement);

        if (!welcome)
        {
            var modeCard = Card("When to ask");
            modeCard.Children.Add(Chips("mode", new[] { "Ask before risky steps", "Never ask" }, settings.Asks ? 0 : 1, i => { settings.Asks = i == 0; main.Save(); }));
            modeCard.Children.Add(Note("Password fields and dangerous commands are refused in both modes."));
            s.Children.Add(modeCard.Parent as UIElement);

            var visionCard = Card("Look at pictures");
            visionCard.Children.Add(Chips("vision", new[] { "On", "Off" }, settings.LookAtPictures ? 0 : 1, i => { settings.LookAtPictures = i == 0; main.Save(); }));
            visionCard.Children.Add(Note("Lets Stella attach a small JPEG screenshot (max 1280 px) when controls can't be read or you ask what's on screen. Password managers are never captured."));
            s.Children.Add(visionCard.Parent as UIElement);
        }

        s.Children.Add(hooks);

        var bottom = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        if (!welcome)
        {
            var logs = new Button { Content = "Open logs folder" };
            logs.Click += (_, _) => main.OpenLogs();
            bottom.Children.Add(logs);
        }
        else
        {
            var done = new Button { Content = "Done", Padding = new Thickness(22, 7, 22, 7), BorderBrush = Look.Accent };
            done.Click += (_, _) => { settings.Welcomed = true; main.Save(); Close(); };
            bottom.Children.Add(done);
        }
        s.Children.Add(bottom);

        Content = new ScrollViewer { Content = s, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        // The microphone list changes rarely: read it when the window opens or comes back, not on every pill update.
        Loaded += (_, _) => DebugLog.Write($"SettingsWindow Loaded (welcome={welcome}, title='{Title}', visible={IsVisible})");
        IsVisibleChanged += (_, e) => DebugLog.Write($"SettingsWindow IsVisibleChanged: {e.NewValue} (welcome={welcome})");
        Deactivated += (_, _) => DebugLog.Write($"SettingsWindow Deactivated (welcome={welcome}, visible={IsVisible})");
        Closing += (_, _) => DebugLog.Write($"SettingsWindow Closing (welcome={welcome})");
        Activated += (_, _) => RefreshMic();
        Closed += (_, _) => { DebugLog.Write($"SettingsWindow Closed (welcome={welcome})"); speech.Detach(); };
        RefreshMic();
        Refresh();
    }

    private void RefreshMic()
    {
        List<MicDevice> devices = new();
        try { devices = main.MicDevices(); } catch (Exception ex) { Log("mic list", ex); }
        var count = devices.Count;
        fillingMics = true;
        try
        {
            micPick.Items.Clear();
            micPick.Items.Add(new ComboBoxItem { Content = "Windows default", Tag = null });
            foreach (var d in devices) micPick.Items.Add(new ComboBoxItem { Content = d.Name, Tag = d.Id });
            var saved = main.Settings.MicDevice;
            var at = saved is null ? 0 : micPick.Items.Cast<ComboBoxItem>().ToList().FindIndex(i => i.Tag as string == saved);
            micPick.SelectedIndex = Math.Max(0, at);
        }
        finally { fillingMics = false; }
        micPick.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        mic.Text = count switch
        {
            0 => "No microphone found. Plug one in, or let desktop apps use the microphone in Windows Settings, Privacy, Microphone.",
            1 => "1 microphone found.",
            _ => $"{count} microphones found.",
        };
        mic.Foreground = count == 0 ? Look.Warn : Look.Good;
    }

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>A rounded card with a heading. Returns the inner stack; its parent is the card.</summary>
    private static StackPanel Card(string head)
    {
        var inner = new StackPanel();
        inner.Children.Add(new TextBlock { Text = head, FontWeight = FontWeights.SemiBold, FontSize = 14, Margin = new Thickness(0, 0, 0, 8) });
        _ = new Border { Background = Look.Card, BorderBrush = Look.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(16, 12, 16, 14), Margin = new Thickness(0, 12, 0, 0), Child = inner };
        return inner;
    }

    public static TextBlock Note(string t) => new() { Text = t, Foreground = Look.Soft, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };

    /// <summary>One choice as a row of chips. Chips with the same group name share one selection, even across rows.</summary>
    public static WrapPanel Chips(string group, string[] items, int selected, Action<int> changed)
    {
        var panel = new WrapPanel();
        for (int i = 0; i < items.Length; i++)
        {
            var n = i;
            var r = new RadioButton { Content = items[i], GroupName = "stella-" + group, IsChecked = i == selected };
            if (Look.Chip is { } style) r.Style = style; else r.Margin = new Thickness(0, 0, 12, 6);
            if (Look.Chip is null) r.Foreground = Look.Ink;
            r.Checked += (_, _) => changed(n);
            panel.Children.Add(r);
        }
        return panel;
    }

    public void Refresh()
    {
        var e = main.Engine;
        var isOllama = e.Config.IsOllama;
        useGeminiBtn.BorderBrush = isOllama ? Look.Line : Look.Accent;
        useOllamaBtn.BorderBrush = isOllama ? Look.Accent : Look.Line;
        useGeminiBtn.IsEnabled = true;
        useOllamaBtn.IsEnabled = true;
        apiBox.Visibility = isOllama ? Visibility.Collapsed : Visibility.Visible;
        saveKeyBtn.Visibility = isOllama ? Visibility.Collapsed : Visibility.Visible;
        aiStudioLink.Visibility = isOllama ? Visibility.Collapsed : Visibility.Visible;
        testKeyBtn.Content = isOllama ? "Test Ollama" : "Test key";
        testKeyBtn.Margin = new Thickness(isOllama ? 0 : 8, 0, 0, 0);
        apiNote.Text = isOllama
            ? $"Using {e.Config.OllamaBaseUrl} with model '{e.Config.OllamaModel}'. Everything stays on this PC."
            : "Your key stays in a local .env file on this PC and is never committed to git.";
        apiState.Text = e.ApiStatus;
        apiState.Foreground = e.ApiReady ? Look.Good : e.ApiStatus.StartsWith("Testing", StringComparison.Ordinal) || e.ApiStatus.StartsWith("Checking", StringComparison.Ordinal) ? Look.Soft : Look.Warn;
        typed.Text = main.TypeComboText;
        hooks.Text = main.HooksProblem ?? "";
        hooks.Visibility = main.HooksProblem is null ? Visibility.Collapsed : Visibility.Visible;
        speech.Refresh();
    }

    /// <summary>Brings the window in front, even when another app has the focus.</summary>
    public void Bring()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        var me = new WindowInteropHelper(this).Handle;
        if (me != 0 && GetForegroundWindow() != me) Raise(me);
    }
}

internal enum TrayState { Idle, Listening, Thinking, Acting, Paused }

/// <summary>The icon in the notification area.</summary>
internal sealed class Tray : IDisposable
{
    private readonly Forms.NotifyIcon icon;
    private readonly Drawing.Icon baseImage;
    private Drawing.Icon? stateImage;
    private readonly Forms.ToolStripMenuItem hint, typeItem, problem, handsFreeItem, pauseItem, useGeminiItem, useOllamaItem;
    private TrayState currentState = TrayState.Idle;

    public Tray(Action type, Action settings, Action logs, Action toggleHandsFree, Action togglePause, Action<string> switchProvider, Action quit)
    {
        var menu = new Forms.ContextMenuStrip();
        hint = new Forms.ToolStripMenuItem("") { Enabled = false };
        problem = new Forms.ToolStripMenuItem("") { Enabled = false, Visible = false };
        menu.Items.Add(hint);
        menu.Items.Add(new Forms.ToolStripMenuItem("Any click or key press stops it") { Enabled = false });
        menu.Items.Add(problem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        useGeminiItem = new Forms.ToolStripMenuItem("Use Gemini", null, (_, _) => switchProvider("gemini"));
        useOllamaItem = new Forms.ToolStripMenuItem("Use Ollama", null, (_, _) => switchProvider("ollama"));
        menu.Items.Add(useGeminiItem);
        menu.Items.Add(useOllamaItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        handsFreeItem = new Forms.ToolStripMenuItem("Hands-Free Mode", null, (_, _) => toggleHandsFree()) { CheckOnClick = false };
        pauseItem = new Forms.ToolStripMenuItem("Pause Hands-Free", null, (_, _) => togglePause()) { Visible = false };
        menu.Items.Add(handsFreeItem);
        menu.Items.Add(pauseItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        typeItem = new Forms.ToolStripMenuItem("Type a request", null, (_, _) => type());
        menu.Items.Add(typeItem);
        menu.Items.Add("Open settings", null, (_, _) => settings());
        menu.Items.Add("Open logs", null, (_, _) => logs());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit Stella", null, (_, _) => quit());
        baseImage = Load();
        icon = new Forms.NotifyIcon { Text = "Stella — Idle", Icon = baseImage, ContextMenuStrip = menu, Visible = true };
        icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) settings(); };
    }

    /// <summary>Updates the menu with real keys, hands-free status, and current state tooltip/icon badge.</summary>
    public void SetText(string talkName, string? typeCombo, string? trouble, TrayState state = TrayState.Idle, bool handsFree = false, bool paused = false, bool isOllama = false)
    {
        useGeminiItem.Checked = !isOllama;
        useOllamaItem.Checked = isOllama;
        useGeminiItem.Enabled = true;
        useOllamaItem.Enabled = true;
        hint.Text = handsFree
            ? (paused ? $"Hands-Free paused (or hold {talkName})" : $"Listening for wake word (or hold {talkName})")
            : $"Hold {talkName} and speak";
        typeItem.Text = typeCombo is null ? "Type a request" : $"Type a request ({typeCombo})";
        handsFreeItem.Checked = handsFree;
        pauseItem.Visible = handsFree;
        pauseItem.Text = paused ? "Resume Hands-Free" : "Pause Hands-Free";
        problem.Text = trouble is null ? "" : Clip(trouble, 90);
        problem.Visible = trouble is not null;

        var label = state switch
        {
            TrayState.Listening => "Listening",
            TrayState.Thinking => "Thinking",
            TrayState.Acting => "Acting",
            TrayState.Paused => "Paused",
            _ => "Idle",
        };
        icon.Text = Clip(trouble is null ? $"Stella — {label}" : $"Stella — {label} (needs attention)", 63);
        if (state != currentState)
        {
            currentState = state;
            var old = stateImage;
            stateImage = Draw(state);
            icon.Icon = stateImage;
            old?.Dispose();
        }
    }

    public void Notify(string title, string message)
    {
        try { icon.ShowBalloonTip(5000, title, Clip(message, 200), Forms.ToolTipIcon.Info); }
        catch (Exception e) { Log("tray notify", e); }
    }

    private static string Clip(string s, int n) => s.Length <= n ? s : s[..(n - 3)] + "...";

    /// <summary>The app icon in every size Windows asks for. Drawn by hand only when the resource is missing.</summary>
    private static Drawing.Icon Load()
    {
        try
        {
            using var stream = typeof(Tray).Assembly.GetManifestResourceStream("OsmoDive.ico");
            if (stream is not null) return new Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
        }
        catch (Exception e) { Log("tray icon", e); }
        return Draw(TrayState.Idle);
    }

    /// <summary>The app mark with a small colored status dot for Idle/Listening/Thinking/Acting/Paused.</summary>
    private static Drawing.Icon Draw(TrayState state)
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            float S(float v) => (v - 100) * 32f / 824f;
            using (var tile = new Drawing.Drawing2D.GraphicsPath())
            {
                const float r = 7f;
                tile.AddArc(0, 0, r * 2, r * 2, 180, 90); tile.AddArc(32 - r * 2, 0, r * 2, r * 2, 270, 90);
                tile.AddArc(32 - r * 2, 32 - r * 2, r * 2, r * 2, 0, 90); tile.AddArc(0, 32 - r * 2, r * 2, r * 2, 90, 90);
                tile.CloseFigure();
                using var black = new Drawing.SolidBrush(Drawing.Color.FromArgb(12, 12, 12));
                g.FillPath(black, tile);
            }
            using var grey = new Drawing.SolidBrush(Drawing.Color.FromArgb(120, 120, 128));
            foreach (var (x, top, bottom) in new (float, float, float)[] { (216, 447, 576), (345, 370, 653), (473, 228, 512), (603, 370, 653), (731, 447, 576) })
            {
                float w = 77 * 32f / 824f;
                using var bar = new Drawing.Drawing2D.GraphicsPath();
                bar.AddArc(S(x), S(top), w, w, 180, 180); bar.AddArc(S(x), S(bottom) - w, w, w, 0, 180); bar.CloseFigure();
                g.FillPath(grey, bar);
            }
            var dotColor = state switch
            {
                TrayState.Listening => Drawing.Color.FromArgb(0x6F, 0xCF, 0x97), // green
                TrayState.Thinking => Drawing.Color.FromArgb(0xF2, 0xC9, 0x4C),  // amber
                TrayState.Acting => Drawing.Color.FromArgb(0xE8, 0x8A, 0x3C),    // orange
                TrayState.Paused => Drawing.Color.FromArgb(0xEB, 0x57, 0x57),    // muted red
                _ => Drawing.Color.FromArgb(0xF8, 0xF8, 0xF6),                   // white
            };
            using var dot = new Drawing.SolidBrush(dotColor);
            g.FillEllipse(dot, S(428), S(621), 168 * 32f / 824f, 168 * 32f / 824f);
        }
        var handle = bmp.GetHicon();
        try
        {
            using var borrowed = Drawing.Icon.FromHandle(handle);
            return (Drawing.Icon)borrowed.Clone();
        }
        finally { DestroyIcon(handle); }
    }

    public void Dispose()
    {
        try
        {
            icon.Visible = false;
            icon.Dispose();
            stateImage?.Dispose();
            baseImage.Dispose();
        }
        catch (Exception e) { Log("tray", e); }
    }
}
