using System.Diagnostics;
using System.Runtime.InteropServices;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.Core.Identifiers;
using FlaUI.UIA3;
using OsmoDive.Core;

namespace OsmoDive.App;

internal sealed record Item(Target Target, AutomationElement Element);

internal sealed record Shot(Front Front, RectD Window, IReadOnlyList<Item> Items, bool Complete, double Ms)
{
    public int Pid => Front.Pid;
    public string App => Front.Name;
    public string Bundle => Front.Exe;
    public IReadOnlyList<Target> Targets { get; } = Items.Select(i => i.Target).ToList();
    /// <summary>
    /// False when only the title bar and window buttons answered. Browsers and Electron apps count only once a web page
    /// Document with children is there: before that, the page has not turned on UI Automation yet.
    /// </summary>
    public bool HasPage => Web ? WebReady : Items.Any(i => i.Target.Role != "menu" && i.Target.Role != "window button");
    /// <summary>Chrome or Gecko parts were seen: a browser, an Electron app or a web view.</summary>
    public bool Web { get; init; }
    /// <summary>A web page Document with at least one child was seen.</summary>
    public bool WebReady { get; init; }
    /// <summary>The app runs as administrator, so Windows hides and blocks it.</summary>
    public bool Blocked { get; init; }
}

/// <summary>
/// Reads the front window through UI Automation (the Windows twin of Screen.swift).
/// Every call is blocking and must run off the UI thread: UI Automation may call back into OsmoDive's own windows.
/// </summary>
internal sealed class Screen : IDisposable
{
    // Mac: 300 ms, 3000 nodes, 260 controls. UI Automation costs one cross-process call per node with children,
    // so the time budget is longer here.
    public const int ScanBudgetMs = 600, MostNodes = 3000, MostItems = 260;

    /// <summary>
    /// UI Automation limits. A hung app must not hang OsmoDive: one call waits at most this long, and a read stops after
    /// <see cref="MostTimeouts"/> calls ran out of time.
    /// </summary>
    public const int TransactionMs = 400, ConnectionMs = 500, MostTimeouts = 2;

    private readonly UIA3Automation automation = new();
    private readonly CacheRequest cache;
    /// <summary>Only what the quick settle check needs: three properties, so each call to the app carries less.</summary>
    private readonly CacheRequest light;
    private readonly ConditionBase controls;
    private readonly ITreeWalker walker;
    private readonly int self = Environment.ProcessId;
    private readonly PropertyId toggleState, isSelected, valueId;

    /// <summary>Time-outs in the read that runs on this thread. Every read runs on one worker thread from start to end.</summary>
    [ThreadStatic] private static int timeouts;

    private static readonly HashSet<string> WindowButtons = new(StringComparer.OrdinalIgnoreCase)
    {
        "Minimize", "Maximize", "Restore", "Close", "MinimizeButton", "MaximizeButton", "RestoreButton", "CloseButton",
    };

    // Children of these are never controls of their own, so reading them only costs time.
    private static readonly HashSet<ControlType> Leaves = new()
    {
        ControlType.Text, ControlType.Edit, ControlType.Hyperlink, ControlType.CheckBox, ControlType.RadioButton, ControlType.Button,
        ControlType.Image, ControlType.ScrollBar, ControlType.Thumb, ControlType.ProgressBar, ControlType.Slider, ControlType.Separator,
    };

    public Screen()
    {
        // Made on a worker (MTA) thread by Engine; every call after that also runs on worker threads.
        automation.ConnectionTimeout = TimeSpan.FromMilliseconds(ConnectionMs);
        automation.TransactionTimeout = TimeSpan.FromMilliseconds(TransactionMs);
        var lib = automation.PropertyLibrary;
        var e = lib.Element;
        controls = new PropertyCondition(e.IsControlElement, true);
        toggleState = lib.Toggle.ToggleState;
        isSelected = lib.SelectionItem.IsSelected;
        valueId = lib.Value.Value;
        // Element and Children: one cross-process call brings an element and its children's properties, so the walk
        // reads every second level from the cache.
        cache = new CacheRequest { TreeScope = TreeScope.Element | TreeScope.Children, AutomationElementMode = AutomationElementMode.Full, TreeFilter = controls };
        foreach (var p in new[]
        {
            e.ControlType, e.Name, e.BoundingRectangle, e.IsEnabled, e.IsOffscreen, e.HelpText, e.IsPassword, e.FrameworkId, e.AriaRole, e.AutomationId, e.ProcessId,
            toggleState, isSelected, lib.PatternAvailability.IsTogglePatternAvailable, lib.PatternAvailability.IsSelectionItemPatternAvailable,
            lib.PatternAvailability.IsInvokePatternAvailable,
        })
            cache.Add(p);
        walker = automation.TreeWalkerFactory.GetControlViewWalker();
        light = new CacheRequest { TreeScope = TreeScope.Element | TreeScope.Children, AutomationElementMode = AutomationElementMode.Full, TreeFilter = controls };
        foreach (var p in new[] { e.ControlType, e.Name, e.IsOffscreen, e.IsPassword, lib.Value.Value, toggleState, isSelected }) light.Add(p);
    }

    public void Dispose() => automation.Dispose();

    // ---- the screen reader flag ---------------------------------------------------------------------------------

    private const uint SPI_GETSCREENREADER = 0x0046, SPI_SETSCREENREADER = 0x0047, SPIF_SENDCHANGE = 0x0002;

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoGet(uint action, uint param, out int value, uint winIni);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoSet(uint action, uint param, nint value, uint winIni);

    /// <summary>1 while the flag is on because OsmoDive turned it on.</summary>
    private static int screenReaderOn;

    static Screen()
    {
        // A normal exit and a crash both put the flag back. A killed process cannot; the flag is set without
        // SPIF_UPDATEINIFILE, so it is not saved and ends with the Windows session at the latest.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RestoreAppAccessibility();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => RestoreAppAccessibility();
    }

    /// <summary>
    /// Turns on the Windows "screen reader present" flag while OsmoDive runs. Chrome, Edge, Electron apps and some others
    /// build their full UI Automation tree only when it is on. Does nothing when it was on already (a real screen reader),
    /// and then <see cref="RestoreAppAccessibility"/> leaves it on too. Program calls this once at start; any thread.
    /// </summary>
    public static void EnableAppAccessibility()
    {
        try
        {
            if (!SystemParametersInfoGet(SPI_GETSCREENREADER, 0, out var on, 0) || on != 0) return;
            if (Interlocked.CompareExchange(ref screenReaderOn, 1, 0) != 0) return;
            // SPIF_SENDCHANGE tells running apps through WM_SETTINGCHANGE, so open browsers switch too.
            if (!SystemParametersInfoSet(SPI_SETSCREENREADER, 1, 0, SPIF_SENDCHANGE))
            {
                Interlocked.Exchange(ref screenReaderOn, 0);
                Native.Log("screen reader flag", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
            }
        }
        catch (Exception e) { Native.Log("screen reader flag", e); }
    }

    /// <summary>Puts the flag back if OsmoDive turned it on. Program calls this on exit; exit and crash handlers call it too. Safe to call twice.</summary>
    public static void RestoreAppAccessibility()
    {
        if (Interlocked.Exchange(ref screenReaderOn, 0) != 1) return;
        try { SystemParametersInfoSet(SPI_SETSCREENREADER, 0, 0, SPIF_SENDCHANGE); }
        catch (Exception e) { Native.Log("screen reader flag", e); }
    }

    private readonly record struct Info(ControlType Type, string Name, RectD Box, bool Enabled, bool Offscreen, string Help, bool Password, string Framework, string Aria, string Id);

    /// <summary>One element's properties: from the cache inside a cache scope, else live.</summary>
    private static Info? Read(AutomationElement el)
    {
        try
        {
            var p = el.Properties;
            var r = p.BoundingRectangle.ValueOrDefault;
            return new Info(p.ControlType.ValueOrDefault, p.Name.ValueOrDefault ?? "", new RectD(r.X, r.Y, r.Width, r.Height),
                p.IsEnabled.ValueOrDefault, p.IsOffscreen.ValueOrDefault, p.HelpText.ValueOrDefault ?? "", p.IsPassword.ValueOrDefault,
                p.FrameworkId.ValueOrDefault ?? "", p.AriaRole.ValueOrDefault ?? "", p.AutomationId.ValueOrDefault ?? "");
        }
        catch (Exception e) { Failed("read", e); return null; }
    }

    /// <summary>UIA_E_TIMEOUT and TimeoutException share the HRESULT 0x80131505.</summary>
    private static void Failed(string what, Exception e)
    {
        if (unchecked((uint)e.HResult) == 0x80131505 || e is TimeoutException) timeouts++;
        Native.Log(what, e);
    }

    private static bool TimedOut => timeouts >= MostTimeouts;

    /// <summary>
    /// Cleared if a window root ever has no cached children while a live read finds some. That would mean this Windows
    /// build does not cache children as documented, and every read then asks the app directly (slower, still right).
    /// </summary>
    private volatile bool cachedKidsWork = true;

    private void CheckCachedKids(AutomationElement root)
    {
        if (!cachedKidsWork) return;
        try
        {
            if (root.CachedChildren is { Length: > 0 }) return;
            if (root.FindAllChildren(controls).Length > 0)
            {
                cachedKidsWork = false;
                Native.Log("cached children", new NotSupportedException("UI Automation did not cache children; reading live"));
            }
        }
        catch (Exception e) { Native.Log("cached children check", e); }
    }

    /// <summary>
    /// An element's control children. <paramref name="cached"/> says the element came with its children in the cache
    /// (from FromHandle or FindAll while the cache is on), so no call to the app is needed. The flag in the answer says
    /// the same for the children: true when they were fetched with the cache on.
    /// </summary>
    private (AutomationElement[] Kids, bool Cached) Kids(AutomationElement el, bool cached)
    {
        if (cached && cachedKidsWork)
        {
            try { if (el.CachedChildren is { } c) return (c, false); }
            catch (Exception e) { Native.Log("cached children", e); }
        }
        if (TimedOut) return (Array.Empty<AutomationElement>(), false);
        try { return (el.FindAllChildren(controls), CacheRequest.IsCachingActive); }
        catch (Exception e) { Failed("children", e); return (Array.Empty<AutomationElement>(), false); }
    }

    private static bool Intersects(RectD a, RectD b) => a.MinX < b.MaxX && b.MinX < a.MaxX && a.MinY < b.MaxY && b.MinY < a.MaxY;
    private static bool Empty(RectD r) => r.Width <= 0 || r.Height <= 0;

    /// <summary>Web pages are a Document that holds the page's controls, not a text area.</summary>
    private static bool IsPage(Info i) => i.Framework is "Chrome" or "Gecko" || i.Aria is "document" or "application";

    private static string? Role(Info i, ControlType parent) => i.Type switch
    {
        ControlType.Button or ControlType.SplitButton => parent == ControlType.TitleBar || WindowButtons.Contains(i.Id) ? "window button" : "button",
        ControlType.CheckBox => "checkbox",
        ControlType.RadioButton => "radio",
        ControlType.Hyperlink => "link",
        ControlType.ComboBox => "popup",
        ControlType.MenuItem => parent == ControlType.MenuBar ? "menu" : "menuitem",
        // The search role comes from the app or page's own role, never from a label. Safety relies on that.
        ControlType.Edit => i.Password ? "password" : i.Aria is "searchbox" ? "search" : "field",
        ControlType.Document => IsPage(i) ? null : i.Password ? "password" : "textarea",
        ControlType.TabItem => "tab",
        ControlType.ListItem => "listitem",
        ControlType.DataItem => "row",
        ControlType.TreeItem => "treeitem",
        _ => null,
    };

    private static bool IsFieldRole(string role) => role is "field" or "textarea" or "search" or "password";

    /// <summary>Mac: title, description, then placeholder and help for fields. Never what is written inside a field.</summary>
    /// <param name="deep">False: name and help only, no calls to the app (the read is out of time).</param>
    private string Label(AutomationElement el, Info i, string role, bool kidsCached = false, bool deep = true)
    {
        var label = new[] { i.Name, i.Help }.Select(s => s.Trim()).FirstOrDefault(s => s.Length > 0) ?? "";
        if (label.Length == 0 && deep && !IsFieldRole(role))
        {
            var left = 8;
            label = TextInside(Kids(el, kidsCached), ref left);
        }
        return Native.Prefix(label, 120);
    }

    private string TextInside((AutomationElement[] Kids, bool Cached) nodes, ref int left)
    {
        foreach (var node in nodes.Kids)
        {
            if (left-- <= 0 || TimedOut) break;
            if (Read(node) is not { } i || i.Type == ControlType.Edit || i.Password) continue;
            if (i.Name.Trim() is { Length: > 0 } s) return s;
            var deeper = TextInside(Kids(node, nodes.Cached), ref left);
            if (deeper.Length > 0) return deeper;
        }
        return "";
    }

    /// <summary>The check mark, from the cache inside a cache scope (ToggleState and IsSelected are cached), else live.</summary>
    private bool? Checked(AutomationElement el, string role)
    {
        try
        {
            var f = el.FrameworkAutomationElement;
            if (role == "checkbox" && el.Patterns.Toggle.IsSupported && f.TryGetPropertyValue<ToggleState>(toggleState, out var t))
                return t switch { ToggleState.On => true, ToggleState.Off => false, _ => null };
            if (role == "radio" && el.Patterns.SelectionItem.IsSupported && f.TryGetPropertyValue<bool>(isSelected, out var on)) return on;
        }
        catch (Exception e) { Failed("checked", e); }
        return null;
    }

    private AutomationElement? Root(nint hwnd)
    {
        try { return automation.FromHandle(hwnd); }
        catch (Exception e) { Failed("root", e); return null; }
    }

    /// <summary>
    /// The numbered control list, as the AI sees it. Open menus and drop-downs of the same app come first.
    /// One clock covers the walk and the labels: the walk keeps a little time for labels, and labels that need a look
    /// inside a control stop when the budget is spent (they keep their name and help).
    /// </summary>
    public Shot? Scan(Front front, int budgetMs = ScanBudgetMs)
    {
        var clock = Stopwatch.StartNew();
        timeouts = 0;
        var found = new List<(AutomationElement El, Info Info, string Role, bool KidsCached)>();
        RectD frame;
        int index = 0, total;
        bool web = false, webReady = false;
        var items = new List<Item>();
        var walkMs = budgetMs * 85 / 100;
        using (cache.Activate())
        {
            if (Root(front.Hwnd) is not { } root || Read(root) is not { } top) return null;
            frame = Empty(top.Box) ? new RectD(-1e6, -1e6, 2e6, 2e6) : top.Box;
            CheckCachedKids(root);
            var queue = new List<(AutomationElement El, bool InWindow, ControlType Parent, bool IsRoot, bool KidsCached)>();
            foreach (var popup in front.Popups())
                if (Root(popup) is { } p) queue.Add((p, false, ControlType.Window, false, true));
            queue.Add((root, true, ControlType.Unknown, true, true));
            while (index < queue.Count && index < MostNodes && found.Count < MostItems && clock.ElapsedMilliseconds < walkMs && !TimedOut)
            {
                var (node, inWindow, parent, isRoot, kidsCached) = queue[index++];
                if ((isRoot ? top : Read(node)) is not { } info) continue;
                var box = info.Box;
                // Scrolled away or outside the window: skip it and everything in it. Menus may hang outside.
                if (inWindow && !isRoot && !Empty(box) && !Intersects(box, frame) && info.Type != ControlType.Menu) continue;
                if (info.Framework is "Chrome" or "Gecko") web = true;
                if (Role(info, parent) is { } role && box.Width > 2 && box.Height > 2 && info.Enabled && !info.Offscreen)
                    found.Add((node, info, role, kidsCached));
                if (Leaves.Contains(info.Type) || (info.Type == ControlType.Document && !IsPage(info))) continue;
                var kids = Kids(node, kidsCached);
                if (info.Type == ControlType.Document && IsPage(info))
                {
                    web = true;
                    if (kids.Kids.Length > 0) webReady = true;
                }
                foreach (var k in kids.Kids.Take(400)) queue.Add((k, inWindow && info.Type != ControlType.Menu, info.Type, false, kids.Cached));
            }
            total = queue.Count;
            // Labels may need the text inside a control; check marks come from the cache. Both inside the same clock.
            foreach (var (el, info, role, kidsCached) in found)
            {
                var deep = clock.ElapsedMilliseconds < budgetMs && !TimedOut;
                var label = Label(el, info, role, kidsCached, deep);
                items.Add(new Item(new Target(role, label, role is "checkbox" or "radio" ? Checked(el, role) : null, info.Box), el));
            }
        }
        return new Shot(front, frame, items, index == total && !TimedOut, clock.Elapsed.TotalMilliseconds) { Web = web, WebReady = webReady };
    }

    /// <summary>The control that has the keyboard, when it belongs to this app.</summary>
    public (Target Target, AutomationElement Element)? Focus(Front front)
    {
        timeouts = 0;
        try
        {
            var el = automation.FocusedElement();
            if (el is null || Read(el) is not { } info) return null;
            var pid = el.Properties.ProcessId.ValueOrDefault;
            if (pid != front.Pid && pid != front.AppPid) return null;
            var role = Role(info, ControlType.Unknown) ?? info.Type.ToString().ToLowerInvariant();
            return (new Target(role, Label(el, info, role), Checked(el, role), info.Box), el);
        }
        catch (Exception e) { Native.Log("focus", e); return null; }
    }

    /// <summary>The same control read again, so a stale or renamed control never gets a click.</summary>
    public Target? Current(AutomationElement el)
    {
        timeouts = 0;
        if (Read(el) is not { } info) return null;
        var role = Role(info, ControlType.Unknown) ?? info.Type.ToString().ToLowerInvariant();
        return new Target(role, Label(el, info, role), Checked(el, role), info.Box);
    }

    public enum Hit { Clear, Covered, OtherApp }

    /// <summary>What a real click at this point would hit.</summary>
    public Hit HitTest(AutomationElement el, PointD at, Front front)
    {
        try
        {
            var found = automation.FromPoint(new System.Drawing.Point((int)Math.Round(at.X), (int)Math.Round(at.Y)));
            if (found is null) return Hit.Covered;
            var pid = found.Properties.ProcessId.ValueOrDefault;
            if (pid == self) return Hit.Covered;
            if (pid != front.Pid && pid != front.AppPid) return Hit.OtherApp;
            AutomationElement? walk = found;
            for (int n = 0; n < 12 && walk is not null; n++)
            {
                if (walk.Equals(el)) return Hit.Clear;
                walk = walker.GetParent(walk);
            }
            return Hit.Covered;
        }
        catch (Exception e) { Native.Log("hit", e); return Hit.Covered; }
    }

    /// <summary>
    /// Uses the control without the mouse: Toggle for check boxes, Invoke for buttons and links, then Select or Expand.
    /// Invoke can wait until a dialog it opened is closed, so it gets a short time and then counts as done.
    /// </summary>
    public bool Press(Item it)
    {
        var el = it.Element;
        try
        {
            if (it.Target.Role == "checkbox" && el.Patterns.Toggle.TryGetPattern(out var toggle)) { toggle.Toggle(); return true; }
            if (el.Patterns.Invoke.TryGetPattern(out var invoke))
            {
                var run = Task.Run(invoke.Invoke);
                try { run.Wait(1500); } catch (AggregateException) { return false; }
                return true;
            }
            if (el.Patterns.SelectionItem.TryGetPattern(out var select)) { select.Select(); return true; }
            if (el.Patterns.ExpandCollapse.TryGetPattern(out var expand))
            {
                if (expand.ExpandCollapseState.ValueOrDefault == ExpandCollapseState.Expanded) expand.Collapse(); else expand.Expand();
                return true;
            }
            if (el.Patterns.Toggle.TryGetPattern(out var other)) { other.Toggle(); return true; }
        }
        catch (Exception e) { Native.Log("press", e); }
        return false;
    }

    /// <summary>
    /// Puts text into an empty native field in one go. Never on web pages and Electron apps: their scripts may not notice.
    /// Returns false to fall back to typing.
    /// </summary>
    public bool SetEmpty(AutomationElement el, string text)
    {
        try
        {
            if (Read(el) is not { } info || info.Type != ControlType.Edit || info.Password || IsPage(info) || info.Framework is "Chrome" or "Gecko" or "") return false;
            if (!el.Patterns.Value.TryGetPattern(out var value) || value.IsReadOnly.ValueOrDefault || (value.Value.ValueOrDefault ?? "").Length > 0) return false;
            value.SetValue(text);
            if (value.Value.ValueOrDefault == text) return true;
            value.SetValue("");
            return false;
        }
        catch (Exception e) { Native.Log("set value", e); return false; }
    }

    /// <summary>The cursor is in a search field that still holds an earlier search.</summary>
    public bool OldSearch(Front front)
    {
        if (Focus(front) is not { } f || f.Target.Role != "search") return false;
        try { return f.Element.Patterns.Value.TryGetPattern(out var v) && (v.Value.ValueOrDefault ?? "").Length > 0; }
        catch (Exception e) { Native.Log("old search", e); return false; }
    }

    /// <summary>Nodes and time the quick settle check may use.</summary>
    public const int CheckNodes = 400, CheckMs = 150;

    /// <summary>
    /// A quick check of what the window shows: one hash per control (type, name, visibility, field value, check mark) for up to 400 controls,
    /// breadth first like <see cref="Scan"/>, popups of the same app included. It changes when the content changes, and
    /// it is never stored or sent. Cheaper than a full read: a node cap of 400 instead of 3000, seven cached properties
    /// instead of sixteen, and no labels from inside controls or check marks. Null when the window could not be read.
    /// </summary>
    public Glance? Check(Front front)
    {
        var clock = Stopwatch.StartNew();
        timeouts = 0;
        var nodes = new List<int>();
        int i = 0;
        var queue = new List<(AutomationElement El, bool Cached)>();
        using (light.Activate())
        {
            if (Root(front.Hwnd) is not { } root) return null;
            foreach (var popup in front.Popups()) if (Root(popup) is { } p) queue.Add((p, true));
            queue.Add((root, true));
            while (i < queue.Count && i < CheckNodes && clock.ElapsedMilliseconds < CheckMs && !TimedOut)
            {
                var (node, cached) = queue[i++];
                ControlType type;
                try
                {
                    var p = node.Properties;
                    type = p.ControlType.ValueOrDefault;
                    // Field text and check marks change without a new control. Password fields give no value.
                    var f = node.FrameworkAutomationElement;
                    var value = p.IsPassword.ValueOrDefault ? "" : f.TryGetPropertyValue<string>(valueId, out var v) ? v ?? "" : "";
                    var toggled = f.TryGetPropertyValue<ToggleState>(toggleState, out var t) ? (int)t : -1;
                    var selected = f.TryGetPropertyValue<bool>(isSelected, out var sel) && sel;
                    nodes.Add(HashCode.Combine((int)type, p.Name.ValueOrDefault ?? "", p.IsOffscreen.ValueOrDefault, value, toggled, selected));
                }
                catch (Exception e) { Failed("check", e); nodes.Add(0); continue; }
                if (Leaves.Contains(type)) continue;
                var kids = Kids(node, cached);
                foreach (var k in kids.Kids.Take(120)) queue.Add((k, kids.Cached));
            }
        }
        if (TimedOut || nodes.Count < 2) return null;
        // Whole only when the walk reached the end of the tree. Stopped by the clock or the node limit: only a prefix.
        var whole = i >= queue.Count;
        return new Glance(nodes, whole);
    }

    /// <summary>Where things are in the window. It changes when the page moves, and says nothing about the content.</summary>
    public int? Layout(Front front)
    {
        var clock = Stopwatch.StartNew();
        using (cache.Activate())
        {
            if (Root(front.Hwnd) is not { } root) return null;
            timeouts = 0;
            var queue = new List<(AutomationElement El, bool Cached)> { (root, true) };
            var hash = new HashCode();
            int i = 0;
            while (i < queue.Count && i < 500 && clock.ElapsedMilliseconds < 120 && !TimedOut)
            {
                var (node, cached) = queue[i++];
                if (Read(node) is { } info) { hash.Add((int)info.Box.X); hash.Add((int)info.Box.Y); }
                var kids = Kids(node, cached);
                queue.AddRange(kids.Kids.Take(60).Select(k => (k, kids.Cached)));
            }
            return i > 3 ? hash.ToHashCode() : null;
        }
    }

    /// <summary>
    /// What the window says, in reading order, for a request that needs an answer. Never what is inside text fields.
    /// Documents with no parts of their own (Notepad, Word) give their visible text through the Text pattern.
    /// </summary>
    public List<string> Words(Front front)
    {
        var clock = Stopwatch.StartNew();
        var output = new List<string>();
        var seen = new HashSet<string>();
        var documents = new List<AutomationElement>();
        void Add(string s) { s = s.Trim(); if (s.Length > 1 && output.Count < 90 && seen.Add(s)) output.Add(s); }
        using (cache.Activate())
        {
            if (Root(front.Hwnd) is not { } root || Read(root) is not { } top) return output;
            var frame = Empty(top.Box) ? new RectD(-1e6, -1e6, 2e6, 2e6) : top.Box;
            timeouts = 0;
            var stack = new Stack<(AutomationElement El, bool Cached)>();
            stack.Push((root, true));
            int count = 0;
            while (stack.Count > 0 && count < 2500 && output.Count < 90 && clock.ElapsedMilliseconds < ScanBudgetMs && !TimedOut)
            {
                var (node, cached) = stack.Pop();
                count++;
                if (Read(node) is not { } info || info.Password || info.Type is ControlType.Edit or ControlType.ComboBox or ControlType.Menu) continue;
                if (count > 1 && !Empty(info.Box) && !Intersects(info.Box, frame)) continue;
                Add(info.Name); Add(info.Help);
                var kids = Kids(node, cached);
                if (kids.Kids.Length == 0 && info.Type == ControlType.Document && documents.Count < 2) documents.Add(node);
                foreach (var k in kids.Kids.Take(300).Reverse()) stack.Push((k, kids.Cached));
            }
        }
        foreach (var doc in documents)
        {
            try
            {
                if (!doc.Patterns.Text.TryGetPattern(out var text)) continue;
                foreach (var range in text.GetVisibleRanges())
                    foreach (var line in (range.GetText(4000) ?? "").Split('\n')) Add(line);
            }
            catch (Exception e) { Native.Log("text", e); }
        }
        return output;
    }
}
