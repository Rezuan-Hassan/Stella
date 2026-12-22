using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text.RegularExpressions;
using OsmoDive.Core;

namespace OsmoDive.App;

/// <summary>
/// Captures the active window or primary display for Gemini Vision,
/// downscaled to max 1280 px wide and JPEG-compressed at ~75% quality to keep Free-Tier token usage small.
/// </summary>
internal static class ScreenCapture
{
    public const int MaxWidth = 1280;
    public const long JpegQuality = 75L;

    private static readonly Regex VisionIntent = new(
        @"(?i)\b(what(?:'s| is) on (?:my|the) screen|look at (?:this|the screen|my screen|that)|see (?:this|the screen|my screen)|describe (?:this|the screen|what(?:'s| is) on)|read (?:the|this) (?:image|picture|screenshot|chart)|analyze (?:the|this) (?:image|picture|screenshot|chart)|screenshot)\b",
        RegexOptions.CultureInvariant);

    public static bool WantsVision(string request) => VisionIntent.IsMatch(request);

    public static Glimpse? Capture(Front? front, bool wholeScreen)
    {
        if (!wholeScreen && front is not null && (Safety.IsPasswordApp(front.Name) || Safety.IsPasswordApp(front.Exe)))
            return null;

        try
        {
            Native.RECT rect;
            if (wholeScreen || front is null || !Native.IsWindow(front.Hwnd))
            {
                var mon = Native.MonitorFromPoint(default, Native.MONITOR_DEFAULTTOPRIMARY);
                var info = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
                rect = Native.GetMonitorInfoW(mon, ref info)
                    ? info.rcMonitor
                    : new Native.RECT { Left = 0, Top = 0, Right = 1280, Bottom = 800 };
                wholeScreen = true;
            }
            else
            {
                rect = Native.Rect(front.Hwnd);
            }

            int srcW = rect.Right - rect.Left;
            int srcH = rect.Bottom - rect.Top;
            if (srcW <= 4 || srcH <= 4) return null;

            double scale = srcW > MaxWidth ? (double)MaxWidth / srcW : 1.0;
            int dstW = Math.Max(1, (int)Math.Round(srcW * scale));
            int dstH = Math.Max(1, (int)Math.Round(srcH * scale));

            using var raw = new Bitmap(srcW, srcH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(raw))
                g.CopyFromScreen(rect.Left, rect.Top, 0, 0, new Size(srcW, srcH), CopyPixelOperation.SourceCopy);

            Bitmap target = raw;
            Bitmap? scaled = null;
            if (dstW != srcW || dstH != srcH)
            {
                scaled = new Bitmap(dstW, dstH, PixelFormat.Format24bppRgb);
                using var gs = Graphics.FromImage(scaled);
                gs.InterpolationMode = InterpolationMode.HighQualityBicubic;
                gs.PixelOffsetMode = PixelOffsetMode.HighQuality;
                gs.DrawImage(raw, 0, 0, dstW, dstH);
                target = scaled;
            }

            try
            {
                using var ms = new MemoryStream();
                var encoder = GetJpegEncoder();
                if (encoder is not null)
                {
                    using var ep = new EncoderParameters(1);
                    ep.Param[0] = new EncoderParameter(Encoder.Quality, JpegQuality);
                    target.Save(ms, encoder, ep);
                }
                else
                {
                    target.Save(ms, ImageFormat.Jpeg);
                }

                var area = new RectD(rect.Left, rect.Top, srcW, srcH);
                return new Glimpse(ms.ToArray(), dstW, dstH, area, wholeScreen, "image/jpeg");
            }
            finally
            {
                scaled?.Dispose();
            }
        }
        catch (Exception e)
        {
            Native.Log("screen capture", e);
            return null;
        }
    }

    private static ImageCodecInfo? GetJpegEncoder() =>
        ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
}
