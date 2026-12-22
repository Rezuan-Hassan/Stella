using System.Text.RegularExpressions;

namespace OsmoDive.Core;

/// <summary>
/// One picture of a window or a screen, taken only when a request needs to see.
/// The size limit and JPEG quality follow Freefall's capture (MIT).
/// </summary>
public sealed class Glimpse
{
    public const double Longest = 1280.0, Quality = 0.7;
    /// <summary>Each request can ask for this many.</summary>
    public const int Most = 8;

    public byte[] Jpeg { get; }
    public int Width { get; }
    public int Height { get; }
    /// <summary>The part of the desktop it shows, in pixels of the desktop.</summary>
    public RectD Area { get; }
    /// <summary>The whole screen, so a place in it can belong to any app.</summary>
    public bool Whole { get; }
    /// <summary>Image MIME type for multimodal API requests (e.g. "image/jpeg" or "image/png").</summary>
    public string MimeType { get; }

    public Glimpse(byte[] jpeg, int width, int height, RectD area, bool whole, string mimeType = "image/jpeg")
    {
        Jpeg = jpeg; Width = width; Height = height; Area = area; Whole = whole;
        MimeType = string.IsNullOrWhiteSpace(mimeType) ? "image/jpeg" : mimeType;
    }

    /// <summary>Small windows get more pixels so their text stays readable, and nothing gets longer than the limit.</summary>
    public static (int Width, int Height) Size(RectD area)
    {
        var scale = Math.Min(2, Longest / Math.Max(Math.Max(area.Width, area.Height), 1));
        static int R(double v) => (int)Math.Round(v, MidpointRounding.AwayFromZero);
        return (Math.Max(1, R(area.Width * scale)), Math.Max(1, R(area.Height * scale)));
    }

    /// <summary>A place in the picture as a place on the desktop. Null outside the picture.</summary>
    public PointD? Place(int x, int y)
    {
        if (x < 0 || x >= Width || y < 0 || y >= Height) return null;
        return new PointD(Area.MinX + (x + 0.5) * Area.Width / Width, Area.MinY + (y + 0.5) * Area.Height / Height);
    }

    public string Base64 => Convert.ToBase64String(Jpeg);
    public string Link => $"data:{MimeType};base64,{Base64}";
}

/// <summary>Open windows with their places, front to back. This needs no picture and no extra permission.</summary>
public sealed record Place(string App, RectD Rect, int Pid, int Id = 0)
{
    /// <summary>The window that shows at a point. <paramref name="all"/> is front to back.</summary>
    public static Place? Top(PointD point, IReadOnlyList<Place> all) => all.FirstOrDefault(p => p.Rect.Contains(point));

    /// <summary>Words about where things are. The window list costs about 15 tokens per window, so other requests go without it.</summary>
    public static bool Asked(string words) => Regex.IsMatch(words,
        @"(?i)\b(windows?|above|below|beneath|underneath|behind|beside|next to|on top|(top|bottom|left|right|upper|lower|other)[ -]?(hand )?(side|corner|half|one|app|window|screen)|on the (left|right)|to the (left|right)|(which|what) apps?|(apps?|everything|all) (that are |that is )?(open|running|visible)|open apps|on (my|the) screen|monitor|desktop)\b",
        RegexOptions.CultureInvariant);

    /// <summary>Words that point at one window. General words such as "windows" or "desktop" do not.</summary>
    internal static bool Pointed(string words) => Regex.IsMatch(words,
        @"(?i)\b((window|app) ?(is|that is|that's)? ?(above|below|beneath|underneath|under|behind|beside|next to|on top|(on|to|at|in) the (far )?(left|right|top|bottom|upper|lower))|(top|bottom|left|right|upper|lower|other)[ -]?(hand |most )?(app|window))\b",
        RegexOptions.CultureInvariant);

    internal static string Lines(IReadOnlyList<Place> all, IReadOnlyList<RectD> screens)
    {
        static string N(double v) => ((long)Math.Round(v, MidpointRounding.AwayFromZero)).ToString();
        var rows = all.Select((p, i) => $"{i + 1} {Prompt.Quote(p.App, 40)} left {N(p.Rect.MinX)} top {N(p.Rect.MinY)} width {N(p.Rect.Width)} height {N(p.Rect.Height)}").ToList();
        var size = string.Join(" and ", screens.Select(s => $"left {N(s.MinX)} top {N(s.MinY)} width {N(s.Width)} height {N(s.Height)}"));
        return $"\nOpen windows, front to back (a smaller top is higher up; screen: {size}):\n" + (rows.Count == 0 ? "(none)" : string.Join("\n", rows));
    }
}
