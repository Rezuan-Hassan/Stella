using System.Formats.Tar;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using OsmoDive.Core;
using SharpCompress.Compressors.BZip2;

namespace OsmoDive.App;

internal enum SpeechStage { Downloading, Checking, Unpacking, Loading, Ready, Failed }

/// <summary>Where an install is. <see cref="Fraction"/> is 0 to 1 within the stage; bytes are for downloads.</summary>
internal sealed record SpeechProgress(SpeechEngine Engine, SpeechStage Stage, double Fraction, long Done = 0, long Total = 0);

/// <summary>A snapshot for the settings window. <see cref="Active"/> is the engine a transcription uses now; null means none is installed.</summary>
internal sealed record SpeechStatus(
    SpeechEngine Preferred,
    SpeechEngine? Active,
    bool ParakeetInstalled,
    bool WhisperInstalled,
    string WhisperModel,
    SpeechProgress? Installing,
    string? Error)
{
    public bool Ready => Active is not null;
}

/// <summary>
/// Downloads and installs the speech models into %LOCALAPPDATA%\Stella\models. Downloads resume (HTTP Range on a
/// .part file), are checked against the published size and SHA-256, and Parakeet's .tar.bz2 is unpacked there.
/// Only an explicit <see cref="StartInstall"/> (the settings window) downloads anything; the talk key never does.
/// </summary>
internal static class SpeechSetup
{
    public const string RuntimeText =
        "Speech could not start because a Windows library is missing. Install the Microsoft Visual C++ Redistributable from https://aka.ms/vs/17/release/vc_redist.{0}.exe, then restart Stella.";

    /// <summary>Raised on a worker thread whenever status changes. UI code must move to its own thread.</summary>
    public static event Action? Changed;

    /// <summary>Parakeet by default. Whisper is used anyway while Parakeet is not installed (or will not load).</summary>
    public static SpeechEngine Preferred { get => preferred; set { preferred = value; Raise(); } }
    private static SpeechEngine preferred = SpeechEngine.Parakeet;

    /// <summary>"base.en" or "small.en", the Whisper model for the fallback.</summary>
    public static string WhisperModel { get => whisperModel; set { var v = value == "small.en" ? "small.en" : "base.en"; if (v == whisperModel) return; whisperModel = v; Raise(); } }
    private static string whisperModel = "base.en";

    public static string ModelsFolder => Path.Combine(Settings.LocalFolder, "models");

    public static string PathOf(SpeechModel m, string file) => Path.Combine(ModelsFolder, SpeechModels.Home(m), file);

    private static readonly object gate = new();
    private static Task? running;
    private static CancellationTokenSource? cancel;
    private static SpeechProgress? progressNow;
    private static string? error;
    private static readonly HashSet<SpeechEngine> broken = new();

    /// <summary>Set by <see cref="Speech"/>: loads the active engine and runs a second of silence through it.</summary>
    internal static Func<CancellationToken, Task>? Warmer;

    private static void Raise()
    {
        try { Changed?.Invoke(); } catch (Exception e) { Native.Log("speech changed", e); }
    }

    public static bool Installed(SpeechEngine engine, string? whisper = null)
    {
        var m = SpeechModels.For(engine, whisper ?? whisperModel);
        return SpeechModels.Installed(m,
            rel => { var f = new FileInfo(Path.Combine(ModelsFolder, rel)); return f.Exists ? f.Length : null; },
            rel => { try { var p = Path.Combine(ModelsFolder, rel); return File.Exists(p) ? File.ReadAllText(p) : null; } catch (IOException) { return null; } });
    }

    public static SpeechStatus Status
    {
        get
        {
            var parakeet = Installed(SpeechEngine.Parakeet);
            var whisper = Installed(SpeechEngine.Whisper);
            SpeechEngine? active;
            lock (gate)
            {
                bool Usable(SpeechEngine e) => (e == SpeechEngine.Parakeet ? parakeet : whisper) && !broken.Contains(e);
                var other = preferred == SpeechEngine.Parakeet ? SpeechEngine.Whisper : SpeechEngine.Parakeet;
                active = Usable(preferred) ? preferred : Usable(other) ? other : null;
                return new SpeechStatus(preferred, active, parakeet, whisper, whisperModel, running is { IsCompleted: false } ? progressNow : null, error);
            }
        }
    }

    /// <summary>The engine would not load. Status skips it until it is installed again.</summary>
    internal static void MarkBroken(SpeechEngine engine, string message)
    {
        lock (gate) { broken.Add(engine); error = message; }
        Raise();
    }

    internal static void ClearError() { lock (gate) error = null; Raise(); }

    public static string SizeText(SpeechEngine engine, string? whisper = null) => SpeechModels.For(engine, whisper ?? whisperModel).SizeText;

    /// <summary>
    /// Downloads, checks, unpacks and loads the engine's model. Returns the running install if one is already going for
    /// the same engine. Progress is reported on the caller's IProgress (use Progress&lt;T&gt; on the UI thread).
    /// Cancelling keeps the .part file, so the next start resumes.
    /// </summary>
    public static Task StartInstall(SpeechEngine engine, IProgress<SpeechProgress>? progress, CancellationToken token)
    {
        lock (gate)
        {
            if (running is { IsCompleted: false })
            {
                if (progressNow?.Engine == engine) return running;
                throw new DiveError("Another speech download is running. Wait for it or cancel it first.");
            }
            cancel?.Dispose();
            cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            error = null;
            var m = SpeechModels.For(engine, whisperModel);
            var ct = cancel.Token;
            running = Task.Run(() => Install(m, progress, ct), ct);
            return running;
        }
    }

    /// <summary>Stops a running install. What was downloaded stays for the next start.</summary>
    public static void Cancel()
    {
        lock (gate) cancel?.Cancel();
    }

    private static readonly HttpClient Http = MakeHttp();

    private static HttpClient MakeHttp()
    {
        var h = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.None })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Stella");
        return h;
    }

    private static void Report(IProgress<SpeechProgress>? progress, SpeechProgress p)
    {
        lock (gate) progressNow = p;
        progress?.Report(p);
        Raise();
    }

    private static async Task Install(SpeechModel m, IProgress<SpeechProgress>? progress, CancellationToken token)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var fresh = false;
        try
        {
            if (!Installed(m.Engine, m.Id))
            {
                fresh = true;
                Usage.Setup("speech", "started");
                Directory.CreateDirectory(ModelsFolder);
                var download = Path.Combine(ModelsFolder, m.Archive ? m.Id + ".tar.bz2" : m.Files[0]);
                var part = download + ".part";
                var have = File.Exists(part) ? new FileInfo(part).Length : 0;
                if (!File.Exists(download)) CheckSpace(m, have);
                if (!File.Exists(download) || new FileInfo(download).Length != m.Size)
                    await Download(m, part, progress, token);
                else File.Move(download, part, true);   // A finished archive whose unpack stopped: check it again first.
                await Check(m, part, progress, token);
                File.Move(part, download, true);
                if (m.Archive)
                {
                    Unpack(m, download, progress, token);
                    File.Delete(download);
                }
            }
            lock (gate) broken.Remove(m.Engine);
            if (Warmer is { } warm)
            {
                Report(progress, new SpeechProgress(m.Engine, SpeechStage.Loading, 0));
                await warm(token);
            }
            Report(progress, new SpeechProgress(m.Engine, SpeechStage.Ready, 1));
            if (fresh)
            {
                Usage.Setup("speech", "done", seconds: clock.Elapsed.TotalSeconds);
                Usage.Speech(m.Engine, installSeconds: clock.Elapsed.TotalSeconds);
            }
        }
        catch (OperationCanceledException)
        {
            if (fresh) Usage.Setup("speech", "failed", "cancelled", clock.Elapsed.TotalSeconds);
            lock (gate) progressNow = null;
            Raise();
            throw;
        }
        catch (Exception e)
        {
            Native.Log("speech install", e);
            Usage.Setup("speech", "failed", e.GetType().Name, clock.Elapsed.TotalSeconds);
            var text = e switch
            {
                DiveError d => d.Message,
                HttpRequestException or IOException when e is not FileNotFoundException => "Could not download the speech model. Check the internet connection and try again; it goes on where it stopped.",
                _ => "Could not install the speech model. Try again.",
            };
            lock (gate) error = text;
            Report(progress, new SpeechProgress(m.Engine, SpeechStage.Failed, 0));
            throw new DiveError(text);
        }
    }

    private static void CheckSpace(SpeechModel m, long have)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(ModelsFolder));
            if (string.IsNullOrEmpty(root)) return;
            var need = SpeechModels.SpaceNeeded(m) - have;
            if (new DriveInfo(root).AvailableFreeSpace < need)
                throw new DiveError($"Not enough free disk space for the speech model. It needs about {need / 1_000_000} MB on {root}.");
        }
        catch (DiveError) { throw; }
        catch (Exception e) { Native.Log("disk space", e); }
    }

    /// <summary>Downloads to the .part file, going on from its end when the server allows it.</summary>
    private static async Task Download(SpeechModel m, string part, IProgress<SpeechProgress>? progress, CancellationToken token)
    {
        var have = SpeechModels.ResumeFrom(File.Exists(part) ? new FileInfo(part).Length : 0, m.Size);
        if (have == m.Size) return;
        using var request = new HttpRequestMessage(HttpMethod.Get, m.Url);
        if (have > 0) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        var next = have == 0
            ? response.StatusCode == HttpStatusCode.OK ? SpeechModels.Next.Restart : SpeechModels.Next.Fail
            : SpeechModels.AfterRange((int)response.StatusCode, have, response.Content.Headers.ContentRange?.From, have, m.Size);
        switch (next)
        {
            case SpeechModels.Next.Complete: return;
            case SpeechModels.Next.Fail: throw new HttpRequestException($"Speech model download answered {(int)response.StatusCode}.");
            case SpeechModels.Next.Restart: have = 0; break;
        }
        await using var output = new FileStream(part, have == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write, FileShare.None, 1 << 20, true);
        await using var input = await response.Content.ReadAsStreamAsync(token);
        var buffer = new byte[1 << 20];
        long got = have, lastShown = -1;
        while (true)
        {
            // A stalled connection fails after a minute instead of hanging; the .part file keeps what came.
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
            stall.CancelAfter(TimeSpan.FromSeconds(60));
            int read;
            try { read = await input.ReadAsync(buffer, stall.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new HttpRequestException("The speech model download stalled."); }
            if (read == 0) break;
            await output.WriteAsync(buffer.AsMemory(0, read), token);
            got += read;
            if (got > m.Size) throw new DiveError("The speech model download is larger than expected. Try again.");
            if (got - lastShown >= m.Size / 400 || got == m.Size)
            {
                lastShown = got;
                Report(progress, new SpeechProgress(m.Engine, SpeechStage.Downloading, (double)got / m.Size, got, m.Size));
            }
        }
    }

    /// <summary>Size and SHA-256 of the whole file against the pinned values. A bad file is deleted, so the next try starts clean.</summary>
    private static async Task Check(SpeechModel m, string part, IProgress<SpeechProgress>? progress, CancellationToken token)
    {
        Report(progress, new SpeechProgress(m.Engine, SpeechStage.Checking, 0));
        string hex; long size;
        await using (var input = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true))
        {
            size = input.Length;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 20];
            long done = 0; int read, n = 0;
            while ((read = await input.ReadAsync(buffer, token)) > 0)
            {
                sha.AppendData(buffer, 0, read);
                done += read;
                if (++n % 32 == 0) Report(progress, new SpeechProgress(m.Engine, SpeechStage.Checking, (double)done / Math.Max(1, size)));
            }
            hex = Convert.ToHexString(sha.GetHashAndReset());
        }
        if (SpeechModels.Check(m, size, hex) is { } why)
        {
            File.Delete(part);
            throw new DiveError(why);
        }
    }

    /// <summary>
    /// Unpacks only the expected files of the archive into a temporary folder, then moves the folder into place and
    /// writes the marker last. .NET reads tar itself; bzip2 comes from SharpCompress.
    /// </summary>
    private static void Unpack(SpeechModel m, string archive, IProgress<SpeechProgress>? progress, CancellationToken token)
    {
        var final = Path.Combine(ModelsFolder, SpeechModels.Home(m));
        var temp = final + ".unpack";
        if (Directory.Exists(temp)) Directory.Delete(temp, true);
        Directory.CreateDirectory(temp);
        try
        {
            using (var file = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            // true: archives made by parallel bzip2 tools are several bzip2 streams in a row.
            using (var bz = new BZip2Stream(file, SharpCompress.Compressors.CompressionMode.Decompress, true))
            using (var tar = new TarReader(bz))
            {
                var written = new HashSet<string>();
                var buffer = new byte[1 << 20];
                var shown = -1;
                while (tar.GetNextEntry() is { } entry)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream is null) continue;
                    if (SpeechModels.Entry(m, entry.Name) is not { } name) continue;
                    using (var output = File.Create(Path.Combine(temp, name)))
                    {
                        int read;
                        while ((read = entry.DataStream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            output.Write(buffer, 0, read);
                            var pct = (int)(100 * file.Position / Math.Max(1, file.Length));
                            if (pct != shown) { shown = pct; Report(progress, new SpeechProgress(m.Engine, SpeechStage.Unpacking, pct / 100.0)); }
                        }
                    }
                    written.Add(name);
                }
                if (m.Files.Any(f => !written.Contains(f))) throw new DiveError("The speech model archive is missing files. Try again.");
            }
            if (Directory.Exists(final)) Directory.Delete(final, true);
            Directory.Move(temp, final);
            File.WriteAllText(Path.Combine(final, SpeechModels.Marker), m.Sha256);
        }
        catch
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (Exception e) { Native.Log("unpack cleanup", e); }
            throw;
        }
    }

    /// <summary><see cref="RuntimeText"/> for this PC's processor (x64 or arm64).</summary>
    public static string RuntimeMessage =>
        string.Format(RuntimeText, RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64");
}
