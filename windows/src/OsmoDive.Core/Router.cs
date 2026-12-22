using System.Text;
using System.Text.RegularExpressions;

namespace OsmoDive.Core;

public enum WindowAction { SnapLeft, SnapRight, Maximize, Minimize, Restore, Center }

/// <summary>Commands that run with no model call. Grammar ported from Freefall (instant.py) and OpenSky (commands.js), both MIT.</summary>
public abstract record Local
{
    public sealed record Steps(IReadOnlyList<Step> Items) : Local
    {
        public bool Equals(Steps? other) => other is not null && Core.Text.SeqEq(Items, other.Items);
        public override int GetHashCode() => Core.Text.SeqHash(Items);
    }
    public sealed record ClickLabel(string Label) : Local;
    public sealed record ClickPointer(int Count, bool Right) : Local;
    public sealed record WindowOp(WindowAction Action, string? TargetName = null) : Local;
    public sealed record Stop : Local;

    internal static Local One(Step s) => new Steps(new[] { s });
}

public sealed class Router
{
    private (double At, int Lines)? lastScroll;

    private static string Strip(string s, string pattern) => Regex.Replace(s, pattern, "", RegexOptions.CultureInvariant);
    private static bool Hit(string s, string pattern) => Regex.IsMatch(s, pattern, RegexOptions.CultureInvariant);

    public static string Clean(string raw)
    {
        var s = raw.Trim().Replace("’", "'");
        while (s.Length > 0 && ".!?,".Contains(s[^1])) s = s[..^1];
        return Strip(Strip(s, @"(?i)^(?:(?:please|hey|okay|ok|can you|could you|now)[, ]+)+"), @"(?i),? please$");
    }

    /// <summary>Words that mark a longer task, which belongs to the model.</summary>
    private static bool Tasky(string s) =>
        Hit(s, @"(?i)\b(and|then|in|into|on|onto|to|with|for|from|at|about|after|before|until|so|that|which|if)\b|[,;:!?]");

    // Mac original: cmd shortcuts. Windows uses ctrl, and redo is ctrl+y.
    private static readonly Dictionary<string, string[]> Fixed = new()
    {
        ["next tab"] = new[] { "ctrl", "tab" }, ["previous tab"] = new[] { "ctrl", "shift", "tab" }, ["new tab"] = new[] { "ctrl", "t" },
        ["zoom in"] = new[] { "ctrl", "=" }, ["zoom out"] = new[] { "ctrl", "-" }, ["copy"] = new[] { "ctrl", "c" }, ["paste"] = new[] { "ctrl", "v" },
        ["undo"] = new[] { "ctrl", "z" }, ["redo"] = new[] { "ctrl", "y" }, ["select all"] = new[] { "ctrl", "a" },
        ["page down"] = new[] { "pagedown" }, ["page up"] = new[] { "pageup" },
    };

    private static readonly string[] Gliding =
    {
        "keep scrolling", "start scrolling", "scroll slowly", "scroll down slowly", "slowly scroll down", "auto scroll", "autoscroll", "scroll continuously",
        "keep scrolling down", "start scrolling down", "scroll through this", "scroll through the page", "scroll through this page", "continue scrolling",
    };

    public Local? Match(string raw, double now)
    {
        var text = Clean(raw); var low = text.ToLowerInvariant();
        if (text.Length == 0) return null;
        if (new[] { "stop", "cancel", "stop it", "never mind", "nevermind" }.Contains(low)) return new Local.Stop();
        if (MatchWindowOp(low) is { } winOp) return winOp;
        string? Rest(string verb) => low.StartsWith(verb + " ", StringComparison.Ordinal) ? Core.Text.TrimSpaces(text[(verb.Length + 1)..]) : null;

        if (lastScroll is { } last && now - last.At < 15)
        {
            var half = new[] { "a little more", "a bit more", "little more" }.Contains(low);
            if (half || new[] { "again", "more", "scroll more" }.Contains(low))
            {
                lastScroll = (now, last.Lines);
                return Local.One(new Step.Scroll(half && Math.Abs(last.Lines) > 1 ? last.Lines / 2 : last.Lines));
            }
        }
        if (Gliding.Contains(low) || (low == "keep going" && lastScroll is { } l2 && now - l2.At < 15)) return Local.One(new Step.Glide(true, false));
        if (new[] { "keep scrolling up", "start scrolling up", "scroll up slowly" }.Contains(low)) return Local.One(new Step.Glide(false, false));
        if (Hit(low, @"^(scroll|go) (all the way )?(down )?to the (very )?(bottom|end)( of (the|this) page)?$|^scroll all the way down$")) return Local.One(new Step.Glide(true, true));
        if (Hit(low, @"^(scroll|go) (all the way )?(back )?(up )?to the (very )?top( of (the|this) page)?$|^scroll all the way up$")) return Local.One(new Step.Glide(false, true));
        if (Hit(low, @"^(open|show)( me)?( the| my)? notifications?( cent(er|re))?$")) return Local.One(new Step.Notifications());
        if (Rest("scroll")?.ToLowerInvariant() is { } what)
        {
            var words = Core.Text.Split(what, ' ');
            var amounts = new Dictionary<string, int> { [""] = 12, ["more"] = 12, ["a little"] = 4, ["a bit"] = 4, ["a little bit"] = 4, ["a lot"] = 40 };
            if (words.Count == 0 || (words[0] != "up" && words[0] != "down")) return null;
            if (!amounts.TryGetValue(string.Join(" ", words.Skip(1)), out var amount)) return null;
            var lines = words[0] == "down" ? amount : -amount;
            lastScroll = (now, lines);
            return Local.One(new Step.Scroll(lines));
        }
        lastScroll = null;
        if (Fixed.TryGetValue(low, out var keys)) return Local.One(new Step.Key(keys));
        if (Rest("press") is { } key && Keys.Parse(Strip(key, "(?i)^the ")) is { } pressed) return Local.One(new Step.Key(pressed));
        if (Sites.Match(text) is { } web) return Local.One(web);
        if (Rest("open") is { } name)
        {
            var app = Strip(name, @"(?i)^(the|my) | (app|application)$");
            if (Core.Text.Split(app, ' ').Count > 4 || Tasky(app) ||
                new[] { "it", "this", "tab", "window", "new tab", "a new tab" }.Contains(app.ToLowerInvariant())) return null;
            return Local.One(new Step.Open(app));
        }
        if (Rest("type") is { } body)
        {
            if (Step.Unquote(body) is { } quoted) return Local.One(new Step.Type(null, quoted));
            var article = Hit(body, @"(?i)^(a|an|the|my|some|this|that)\b");
            return article || Tasky(body) ? null : Local.One(new Step.Type(null, body));
        }
        switch (low)
        {
            case "click": case "click here": case "click it": case "click that": case "click this": case "click on this": case "click on that": case "click there":
                return new Local.ClickPointer(1, false);
            case "double click": case "double-click": return new Local.ClickPointer(2, false);
            case "right click": case "right-click": return new Local.ClickPointer(1, true);
        }
        foreach (var verb in new[] { "click on", "click", "tap", "press", "hit", "choose", "select" })
            if (Rest(verb) is { } label) return new Local.ClickLabel(label);
        return null;
    }

    /// <summary>Matches fast Win32 window placement commands ("snap left", "maximize chrome", "center window", etc.).</summary>
    private static Local.WindowOp? MatchWindowOp(string low)
    {
        static string? CleanTarget(string raw)
        {
            var t = Strip(raw.Trim(), @"(?i)^(?:the |this |my |active |current )+");
            t = Strip(t, @"(?i)\s+(?:window|app)$").Trim();
            return t.Length == 0 || t is "it" or "this" or "that" or "window" ? null : t;
        }

        if (Regex.Match(low, @"^(?:snap|move|dock|put)(?: (.+?))? (?:to the )?left(?: half| side)?$", RegexOptions.CultureInvariant) is { Success: true } sl)
            return new Local.WindowOp(WindowAction.SnapLeft, CleanTarget(sl.Groups[1].Value));
        if (Regex.Match(low, @"^(?:snap|move|dock|put)(?: (.+?))? (?:to the )?right(?: half| side)?$", RegexOptions.CultureInvariant) is { Success: true } sr)
            return new Local.WindowOp(WindowAction.SnapRight, CleanTarget(sr.Groups[1].Value));
        if (Regex.Match(low, @"^(?:maximize|full ?screen)(?: (.+))?$", RegexOptions.CultureInvariant) is { Success: true } mx)
            return new Local.WindowOp(WindowAction.Maximize, CleanTarget(mx.Groups[1].Value));
        if (Regex.Match(low, @"^minimize(?: (.+))?$", RegexOptions.CultureInvariant) is { Success: true } mn)
            return new Local.WindowOp(WindowAction.Minimize, CleanTarget(mn.Groups[1].Value));
        if (Regex.Match(low, @"^(?:restore|unmaximize)(?: (.+))?$", RegexOptions.CultureInvariant) is { Success: true } rs)
            return new Local.WindowOp(WindowAction.Restore, CleanTarget(rs.Groups[1].Value));
        if (Regex.Match(low, @"^center(?: (.+))?$", RegexOptions.CultureInvariant) is { Success: true } ct)
            return new Local.WindowOp(WindowAction.Center, CleanTarget(ct.Groups[1].Value));
        return null;
    }

    /// <summary>Lower case letters and digits only, with digit words turned into digits.</summary>
    public static string Key(string s)
    {
        var sb = new StringBuilder();
        foreach (var r in s.ToLowerInvariant().EnumerateRunes()) sb.Append(Core.Text.Alnum(r) ? r.ToString() : " ");
        return string.Join(" ", Core.Text.Split(sb.ToString(), ' ').Select(w => Digits.TryGetValue(w, out var d) ? d : w));
    }

    /// <summary>Speech writes "seven" where a button may be named "7".</summary>
    private static readonly Dictionary<string, string> Digits = new()
    {
        ["zero"] = "0", ["one"] = "1", ["two"] = "2", ["three"] = "3", ["four"] = "4", ["five"] = "5",
        ["six"] = "6", ["seven"] = "7", ["eight"] = "8", ["nine"] = "9", ["ten"] = "10",
    };

    /// <summary>Only a single exact match clicks locally. Two matches go to the model. Returns the index or null.</summary>
    public static int? Find(string spoken, IReadOnlyList<Target> targets)
    {
        var full = Key(spoken); var noArticle = Strip(full, "^the ");
        var bare = Strip(noArticle, " (button|link|tab|checkbox|box|icon|menu|field)$");
        foreach (var wanted in new[] { full, noArticle, bare })
        {
            if (wanted.Length == 0) continue;
            var hits = Enumerable.Range(0, targets.Count).Where(i => Key(targets[i].Label) == wanted).ToList();
            if (hits.Count == 1) return hits[0];
            if (hits.Count > 1) return null;
        }
        return null;
    }
}
