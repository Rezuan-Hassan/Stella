using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Text;
using System.Text.Json;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using OsmoDive.App;
using OsmoDive.Core;

namespace OsmoDive.WindowsCheck;

// A functional check of OsmoDive on a real Windows desktop (the windows-latest CI runner has one).
// Every step calls the app's own code: Apps (index and open), Screen (scan and focus), Input (typing and keys),
// SpeechSetup (download, SHA-256 check, unpack, load) and Speech (the same Transcribe the talk key uses).
// The checks read results back on their own, through a separate UI Automation client, so a wrong app answer cannot
// pass itself. Prints one PASS, FAIL or SKIP line per check with its timings and exits 1 on any FAIL.
//
//   OsmoDive.WindowsCheck.exe --out <folder> [--no-speech] [--no-whisper]
//
// The folder gets check.log, results.json, desktop-after-input.png and the test sentence as speech.wav.
internal static class Program
{
    private const string NotepadExe = "notepad.exe";
    private const string Sentence = "open notepad and type hello world";

    public static async Task<int> Main(string[] args)
    {
        var outDir = Arg(args, "--out") ?? Path.Combine("out", "check");
        Directory.CreateDirectory(outDir);
        var r = new Report(outDir);
        r.Note($"Stella Windows check on {Environment.OSVersion.VersionString}, {RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} cores");
        Front? notepad = null;
        try
        {
            notepad = await AppsChecks(r);
            await ScreenChecks(r, notepad);
            await InputChecks(r, notepad);
            Screenshot(r, Path.Combine(outDir, "desktop-after-input.png"));
            if (args.Contains("--no-speech")) r.Skip("speech", "--no-speech");
            else await SpeechChecks(r, outDir, whisper: !args.Contains("--no-whisper"));
        }
        catch (Exception e)
        {
            r.Fail("checker", 0, "the checker itself failed: " + e);
        }
        finally
        {
            Modifiers.ReleaseAll();
            if (notepad is not null) Kill(notepad.Pid);
            CopyAppLog(r, outDir);
        }
        return r.Finish();
    }

    private static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    // ---- 1. Apps ---------------------------------------------------------------------------------------------------

    private static async Task<Front?> AppsChecks(Report r)
    {
        var clock = Stopwatch.StartNew();
        var apps = await Apps.LoadAsync();
        var loadMs = clock.ElapsedMilliseconds;
        var found = apps.Find("Notepad");
        if (apps.Names.Count == 0 || found is null)
        {
            r.Fail("apps.index", loadMs, $"{apps.Names.Count} apps indexed; Notepad {(found is null ? "not found" : "found")}. First names: {string.Join(", ", apps.Names.Take(15))}");
            return null;
        }
        var entry = found.Value.Entry;
        r.Pass("apps.index", loadMs, $"{apps.Names.Count} apps indexed; Notepad is {entry.Kind} \"{entry.Target}\" (exe {entry.Exe ?? "unknown"}, exact {found.Value.Exact})");

        // The app's own open path: Engine's Step.Open calls exactly this.
        const int limitMs = 5000;
        var before = Front.Current();
        r.Note($"front before open: {(before is null ? "none" : before.Exe + " \"" + before.Title + "\"")}");
        clock.Restart();
        try { await apps.Open(entry, new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token); }
        catch (Exception e) { r.Fail("apps.open", clock.ElapsedMilliseconds, "Apps.Open threw " + e.GetType().Name + ": " + e.Message); return null; }
        var openMs = clock.ElapsedMilliseconds;
        var front = Front.Current();
        if (front is null || !front.Exe.Equals(NotepadExe, StringComparison.OrdinalIgnoreCase))
        {
            // Not counted as a pass: Open must return with Notepad in front. Waiting longer only tells the log how late it was.
            var late = Stopwatch.StartNew();
            while (late.ElapsedMilliseconds < 5000 && !(Front.Current()?.Exe.Equals(NotepadExe, StringComparison.OrdinalIgnoreCase) ?? false)) await Task.Delay(50);
            var now = Front.Current();
            r.Fail("apps.open", openMs, $"Open returned with {(front is null ? "no app" : front.Exe)} in front; "
                + (now?.Exe.Equals(NotepadExe, StringComparison.OrdinalIgnoreCase) == true ? $"Notepad came to the front {late.ElapsedMilliseconds} ms later" : $"5 s later the front is still {now?.Exe ?? "none"}"));
            // Still read and type when Notepad did come up late, so the log shows the rest; apps.open stays failed.
            return now?.Exe.Equals(NotepadExe, StringComparison.OrdinalIgnoreCase) == true ? now : null;
        }
        if (openMs > limitMs) { r.Fail("apps.open", openMs, $"Notepad came to the front, but after the {limitMs} ms limit"); return front; }
        r.Pass("apps.open", openMs, $"Notepad in front (pid {front.Pid}, \"{front.Title}\", name \"{front.Name}\")");
        return front;
    }

    // ---- 2. Screen -------------------------------------------------------------------------------------------------

    private static async Task ScreenChecks(Report r, Front? notepad)
    {
        if (notepad is null) { r.Fail("screen.scan", 0, "Notepad is not in front, so there is nothing to read"); return; }
        // Engine makes its Screen on a worker thread and reads from worker threads; the same here.
        using var screen = await Task.Run(() => new Screen());
        var clock = Stopwatch.StartNew();
        // Engine.Look: a fresh window may list almost nothing; it scans again every 200 ms for up to 8 s.
        var shot = await Task.Run(() => screen.Scan(notepad));
        var firstMs = shot?.Ms ?? 0;
        while (clock.ElapsedMilliseconds < 8000 && shot?.HasPage != true)
        {
            await Task.Delay(200);
            shot = await Task.Run(() => screen.Scan(notepad));
        }
        var pageMs = clock.ElapsedMilliseconds;
        // Engine.Settled: two reads that agree on roles and labels, for at most 1.2 s.
        var settle = Stopwatch.StartNew();
        var last = shot;
        var settled = false;
        while (last is not null && settle.ElapsedMilliseconds + 70 < 1200)
        {
            await Task.Delay(70);
            var next = await Task.Run(() => screen.Scan(notepad));
            if (next is null) break;
            if (Settling.Same(next.Front.Same(last.Front), last.Targets, last.Complete, next.Targets, next.Complete)) { last = next; settled = true; break; }
            last = next;
        }
        var settleMs = settle.ElapsedMilliseconds;
        if (last is null) { r.Fail("screen.scan", pageMs, "Screen.Scan returned nothing for the Notepad window"); return; }
        var editor = last.Items.FirstOrDefault(i => i.Target.Role is "textarea" or "field");
        var list = string.Join("; ", last.Targets.Take(25).Select(t => $"{t.Role} \"{t.Label}\""));
        r.Note($"Notepad targets ({last.Targets.Count}, complete {last.Complete}): {list}");
        var detail = $"first scan {firstMs:0} ms, last scan {last.Ms:0} ms, page after {pageMs} ms, settle {settleMs} ms ({(settled ? "two reads agreed" : "did not settle in 1.2 s")}), {last.Targets.Count} targets";
        if (editor is null) r.Fail("screen.scan", pageMs, "no textarea or field target in Notepad; " + detail);
        else if (editor.Target.Rect.Width < 100 || editor.Target.Rect.Height < 50) r.Fail("screen.scan", pageMs, $"the editor target is too small ({editor.Target.Rect.Width}x{editor.Target.Rect.Height}); " + detail);
        else if (!settled) r.Fail("screen.scan", pageMs, "the Notepad window did not settle; " + detail);
        else r.Pass("screen.scan", (long)last.Ms, $"editor is {editor.Target.Role} \"{editor.Target.Label}\" {editor.Target.Rect.Width:0}x{editor.Target.Rect.Height:0}; " + detail);

        clock.Restart();
        var focus = await Task.Run(() => screen.Focus(notepad));
        if (focus?.Target is { IsField: true } f) r.Pass("screen.focus", clock.ElapsedMilliseconds, $"keyboard is in {f.Role} \"{f.Label}\"");
        else r.Fail("screen.focus", clock.ElapsedMilliseconds, $"the keyboard is not in a text field (focus: {(focus is null ? "none" : focus.Value.Target.Role + " \"" + focus.Value.Target.Label + "\"")})");
    }

    // ---- 3. Input --------------------------------------------------------------------------------------------------

    private static async Task InputChecks(Report r, Front? notepad)
    {
        if (notepad is null) { r.Fail("input", 0, "Notepad is not in front, so there is nowhere to type"); return; }
        using var uia = new UIA3Automation();
        void StillNotepad()
        {
            if (Front.Current() is not { } f || f.Pid != notepad.Pid) throw new InvalidOperationException($"the front app changed to {Front.Current()?.Exe ?? "none"}");
        }
        Task NoKey() => Task.CompletedTask;
        var token = new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token;

        // Typing.
        const string typed = "hello from Stella 123 (test)";
        var clock = Stopwatch.StartNew();
        await Input.Type(typed, StillNotepad, NoKey, token);
        var typeMs = clock.ElapsedMilliseconds;
        var (got, readMs) = await ReadUntil(uia, notepad.Hwnd, typed);
        if (got == typed) r.Pass("input.type", typeMs, $"read back exactly via UI Automation after {readMs} ms");
        else { r.Fail("input.type", typeMs, $"read back \"{got}\", expected \"{typed}\""); return; }

        // A key combination: select all, then type over it.
        const string replaced = "replaced 456";
        clock.Restart();
        Input.Keys(new[] { "ctrl", "a" }, token);
        await Task.Delay(50, token);
        await Input.Type(replaced, StillNotepad, NoKey, token);
        var keysMs = clock.ElapsedMilliseconds;
        (got, readMs) = await ReadUntil(uia, notepad.Hwnd, replaced);
        if (got == replaced) r.Pass("input.keys", keysMs, $"ctrl+a then typing replaced the text; read back after {readMs} ms");
        else { r.Fail("input.keys", keysMs, $"read back \"{got}\", expected \"{replaced}\""); return; }

        // A held modifier must not leak into OsmoDive's input. Typing waits while Ctrl is down.
        var withEnd = replaced + " end";
        Modifiers.Down(Modifiers.Ctrl);
        Task typing;
        try
        {
            typing = Input.Type(" end", StillNotepad, NoKey, token);
            await Task.Delay(700, token);
            var waiting = !typing.IsCompleted;
            var during = ReadText(uia, notepad.Hwnd);
            Modifiers.Up(Modifiers.Ctrl);
            if (!waiting || during != replaced) { r.Fail("input.modifier.type", 700, $"typing did not wait for Ctrl to come up (done {!waiting}, text \"{during}\")"); return; }
        }
        finally { Modifiers.Up(Modifiers.Ctrl); }
        clock.Restart();
        if (await Task.WhenAny(typing, Task.Delay(5000, token)) != typing) { r.Fail("input.modifier.type", 5000, "typing did not go on within 5 s after Ctrl came up"); return; }
        await typing;
        var resumeMs = clock.ElapsedMilliseconds;
        (got, readMs) = await ReadUntil(uia, notepad.Hwnd, withEnd);
        if (got == withEnd) r.Pass("input.modifier.type", resumeMs, $"typing waited while Ctrl was held, went on {resumeMs} ms after release, text exact");
        else { r.Fail("input.modifier.type", resumeMs, $"read back \"{got}\", expected \"{withEnd}\""); return; }

        // Keys wait for Shift. If Shift leaked, Home would select the line and the X would replace all of it.
        var withX = "X" + withEnd;
        Modifiers.Down(Modifiers.Shift);
        Task home;
        try
        {
            home = Task.Run(() => Input.Keys(new[] { "home" }, token));
            await Task.Delay(700, token);
            var waiting = !home.IsCompleted;
            Modifiers.Up(Modifiers.Shift);
            if (!waiting) { r.Fail("input.modifier.keys", 700, "the Home key did not wait for Shift to come up"); return; }
        }
        finally { Modifiers.Up(Modifiers.Shift); }
        clock.Restart();
        if (await Task.WhenAny(home, Task.Delay(5000, token)) != home) { r.Fail("input.modifier.keys", 5000, "the Home key did not go out within 5 s after Shift came up"); return; }
        await home;
        await Task.Delay(50, token);
        await Input.Type("X", StillNotepad, NoKey, token);
        var homeMs = clock.ElapsedMilliseconds;
        (got, readMs) = await ReadUntil(uia, notepad.Hwnd, withX);
        if (got == withX) r.Pass("input.modifier.keys", homeMs, "Home waited while Shift was held and moved the caret without a selection");
        else r.Fail("input.modifier.keys", homeMs, $"read back \"{got}\", expected \"{withX}\" (\"X\" alone means Shift leaked into Home)");

        var stuck = Modifiers.Held();
        if (stuck.Count == 0) r.Pass("input.modifiers.up", 0, "no Ctrl, Alt, Shift or Windows key is left down");
        else r.Fail("input.modifiers.up", 0, "keys left down: " + string.Join(", ", stuck.Select(k => $"0x{k:X2}")));
    }

    /// <summary>The editor's text through UI Automation, read again until it matches or 2 s pass (Notepad draws after the input queue empties).</summary>
    private static async Task<(string Text, long Ms)> ReadUntil(UIA3Automation uia, nint hwnd, string want)
    {
        var clock = Stopwatch.StartNew();
        var text = ReadText(uia, hwnd);
        while (text != want && clock.ElapsedMilliseconds < 2000)
        {
            await Task.Delay(50);
            text = ReadText(uia, hwnd);
        }
        return (text, clock.ElapsedMilliseconds);
    }

    /// <summary>
    /// The text of the Notepad editor, by its own UI Automation client (not the app's Screen). Classic Notepad is an
    /// Edit; the Windows 11 Notepad is a Document. Text pattern first, then Value.
    /// </summary>
    private static string ReadText(UIA3Automation uia, nint hwnd)
    {
        try
        {
            var root = uia.FromHandle(hwnd);
            var el = root.FindFirstDescendant(cf => cf.ByControlType(ControlType.Document).Or(cf.ByControlType(ControlType.Edit)));
            if (el is null) return "<no editor>";
            if (el.Patterns.Text.TryGetPattern(out var t)) return (t.DocumentRange.GetText(-1) ?? "").TrimEnd('\r', '\n');
            if (el.Patterns.Value.TryGetPattern(out var v)) return (v.Value.ValueOrDefault ?? "").TrimEnd('\r', '\n');
            return "<no text pattern>";
        }
        catch (Exception e) { return "<read failed: " + e.Message + ">"; }
    }

    // ---- 4 and 5. Speech -------------------------------------------------------------------------------------------

    private static async Task SpeechChecks(Report r, string outDir, bool whisper)
    {
        // Speech's constructor sets SpeechSetup.Warmer, so the install ends by loading the model, as in the app.
        using var speech = new Speech();
        SpeechSetup.Preferred = SpeechEngine.Parakeet;

        var wav = Path.Combine(outDir, "speech.wav");
        var clock = Stopwatch.StartNew();
        float[] audio;
        try { audio = Synthesize(wav, Sentence); }
        catch (Exception e) { r.Fail("speech.wav", clock.ElapsedMilliseconds, "System.Speech could not make the test sentence: " + e.Message); return; }
        r.Pass("speech.wav", clock.ElapsedMilliseconds, $"\"{Sentence}\" as 16 kHz mono, {audio.Length / (double)AudioMath.SpeechRate:0.00} s, peak {audio.Max(Math.Abs):0.00}");

        if (await Install(r, SpeechEngine.Parakeet, TimeSpan.FromMinutes(15)))
        {
            // The load on its own, through the same Recognizers.Load the app uses (Speech's warm-up already loaded it once).
            clock.Restart();
            using (Recognizers.Load(SpeechEngine.Parakeet, SpeechSetup.WhisperModel)) { }
            r.Note($"Parakeet cold load on its own: {clock.ElapsedMilliseconds} ms");
            await Decode(r, "speech.parakeet", speech, audio);
        }

        if (!whisper) { r.Skip("speech.whisper", "--no-whisper"); return; }
        // The fallback: Whisper base.en, which the app uses when Parakeet is missing or broken.
        clock.Restart();
        SpeechSetup.Preferred = SpeechEngine.Whisper;
        try
        {
            if (await Install(r, SpeechEngine.Whisper, TimeSpan.FromMinutes(4)))
                await Decode(r, "speech.whisper", speech, audio);
        }
        finally { SpeechSetup.Preferred = SpeechEngine.Parakeet; }
        r.Note($"Whisper fallback total: {clock.ElapsedMilliseconds} ms");
    }

    private static async Task<bool> Install(Report r, SpeechEngine engine, TimeSpan limit)
    {
        var name = engine == SpeechEngine.Parakeet ? "speech.install.parakeet" : "speech.install.whisper";
        var model = SpeechModels.For(engine, SpeechSetup.WhisperModel);
        var progress = new Stages();
        var clock = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(limit);
        try { await SpeechSetup.StartInstall(engine, progress, cts.Token); }
        catch (Exception e)
        {
            r.Fail(name, clock.ElapsedMilliseconds, $"StartInstall threw {e.GetType().Name}: {e.Message}; stages {progress.Text()}; status error {SpeechSetup.Status.Error ?? "none"}");
            return false;
        }
        var total = clock.ElapsedMilliseconds;
        var status = SpeechSetup.Status;
        var problems = new List<string>();
        var seen = progress.Seen;
        // A fresh install: the archive or file is checked against its SHA-256 and the archive unpacked, every run.
        if (!seen.Contains(SpeechStage.Checking)) problems.Add("no SHA-256 check ran (the model was already installed?)");
        if (model.Archive && !seen.Contains(SpeechStage.Unpacking)) problems.Add("no unpack ran");
        if (!seen.Contains(SpeechStage.Loading)) problems.Add("no load ran");
        if (!seen.Contains(SpeechStage.Ready)) problems.Add("never reported Ready");
        if (seen.Contains(SpeechStage.Failed)) problems.Add("reported Failed");
        if (!SpeechSetup.Installed(engine)) problems.Add("Installed() is false after the install");
        if (status.Active != engine) problems.Add($"the active engine is {status.Active?.ToString() ?? "none"}");
        if (status.Error is { } err) problems.Add("status error: " + err);
        if (model.Archive)
        {
            var marker = SpeechSetup.PathOf(model, SpeechModels.Marker);
            var text = File.Exists(marker) ? File.ReadAllText(marker).Trim() : "missing";
            if (text != model.Sha256) problems.Add($"marker holds {text}, expected the archive SHA-256");
        }
        var detail = $"{(seen.Contains(SpeechStage.Downloading) ? "downloaded" : "archive from the CI cache, not downloaded")}; {progress.Text()}; total {total} ms";
        if (problems.Count > 0) { r.Fail(name, total, string.Join("; ", problems) + "; " + detail); return false; }
        r.Pass(name, total, $"SHA-256 matched {model.Sha256[..12]}..., loaded; " + detail);
        return true;
    }

    private static async Task Decode(Report r, string name, Speech speech, float[] audio)
    {
        var clock = Stopwatch.StartNew();
        string text;
        // The same call the talk key makes (Main hands the recorded audio to Speech.Transcribe).
        try { text = await speech.Transcribe(audio, SpeechSetup.WhisperModel, new CancellationTokenSource(TimeSpan.FromMinutes(2)).Token); }
        catch (Exception e) { r.Fail(name, clock.ElapsedMilliseconds, $"Transcribe threw {e.GetType().Name}: {e.Message}"); return; }
        var ms = clock.ElapsedMilliseconds;
        var lower = text.ToLowerInvariant();
        var rtf = ms / 1000.0 / (audio.Length / (double)AudioMath.SpeechRate);
        var detail = $"decode {ms} ms (x{rtf:0.00} real time), heard \"{text}\"";
        if (lower.Contains("notepad") && lower.Contains("hello")) r.Pass(name, ms, detail);
        else r.Fail(name, ms, "the words should contain \"notepad\" and \"hello\"; " + detail);
    }

    /// <summary>Speaks the sentence with the Windows voice into a 16 kHz mono 16-bit WAV, and returns its samples.</summary>
    private static float[] Synthesize(string path, string sentence)
    {
        using (var synth = new SpeechSynthesizer())
        {
            var voices = synth.GetInstalledVoices().Where(v => v.Enabled).ToList();
            if (voices.Count == 0) throw new InvalidOperationException("no Windows voice is installed");
            var english = voices.FirstOrDefault(v => v.VoiceInfo.Culture.Name.StartsWith("en", StringComparison.OrdinalIgnoreCase)) ?? voices[0];
            synth.SelectVoice(english.VoiceInfo.Name);
            synth.SetOutputToWaveFile(path, new SpeechAudioFormatInfo(AudioMath.SpeechRate, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
            synth.Speak(sentence);
            synth.SetOutputToNull();
        }
        return ReadWav(path);
    }

    /// <summary>16-bit PCM mono at 16 kHz to floats. Anything else is an error, so the engine is fed what it expects.</summary>
    private static float[] ReadWav(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "RIFF") throw new InvalidDataException("not a RIFF file");
        reader.ReadInt32();
        if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "WAVE") throw new InvalidDataException("not a WAVE file");
        short format = 0, channels = 0, bits = 0; int rate = 0;
        while (reader.BaseStream.Position + 8 <= reader.BaseStream.Length)
        {
            var id = Encoding.ASCII.GetString(reader.ReadBytes(4));
            var size = reader.ReadInt32();
            var start = reader.BaseStream.Position;
            if (id == "fmt ")
            {
                format = reader.ReadInt16(); channels = reader.ReadInt16(); rate = reader.ReadInt32();
                reader.ReadInt32(); reader.ReadInt16(); bits = reader.ReadInt16();
            }
            else if (id == "data")
            {
                if (format != 1 || channels != 1 || bits != 16 || rate != AudioMath.SpeechRate)
                    throw new InvalidDataException($"WAV is format {format}, {channels} channels, {bits} bits, {rate} Hz");
                var bytes = reader.ReadBytes(size);
                var samples = new float[bytes.Length / 2];
                for (int i = 0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(bytes, i * 2) / 32768f;
                return samples;
            }
            reader.BaseStream.Position = start + size + (size & 1);
        }
        throw new InvalidDataException("no data chunk");
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    private static void Screenshot(Report r, string path)
    {
        try
        {
            var b = System.Windows.Forms.SystemInformation.VirtualScreen;
            using var bmp = new System.Drawing.Bitmap(b.Width, b.Height);
            using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(b.Left, b.Top, 0, 0, bmp.Size);
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            r.Note("screenshot: " + path);
        }
        catch (Exception e) { r.Note("screenshot failed: " + e.Message); }
    }

    private static void Kill(int pid)
    {
        try { using var p = Process.GetProcessById(pid); p.Kill(); p.WaitForExit(3000); }
        catch (Exception) { /* Already gone. */ }
    }

    private static void CopyAppLog(Report r, string outDir)
    {
        try
        {
            if (!File.Exists(AppLog.FilePath)) { r.Note("the app log is empty (nothing failed inside the app code)"); return; }
            File.Copy(AppLog.FilePath, Path.Combine(outDir, "app.log"), true);
            r.Note("app log copied to app.log (errors the app code logged while the checks ran)");
        }
        catch (Exception e) { r.Note("could not copy the app log: " + e.Message); }
    }
}

/// <summary>Records when each install stage first appears. Called on worker threads.</summary>
internal sealed class Stages : IProgress<SpeechProgress>
{
    private readonly object gate = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly List<(SpeechStage Stage, long At)> order = new();

    public void Report(SpeechProgress value)
    {
        lock (gate) if (!order.Any(o => o.Stage == value.Stage)) order.Add((value.Stage, clock.ElapsedMilliseconds));
    }

    public HashSet<SpeechStage> Seen { get { lock (gate) return order.Select(o => o.Stage).ToHashSet(); } }

    /// <summary>"Downloading 41210 ms, Checking 1830 ms, ..." with each stage's time until the next one.</summary>
    public string Text()
    {
        lock (gate)
        {
            var now = clock.ElapsedMilliseconds;
            return string.Join(", ", order.Select((o, i) => $"{o.Stage} {(i + 1 < order.Count ? order[i + 1].At : now) - o.At} ms"));
        }
    }
}

/// <summary>Presses and releases real modifier keys for the leak checks, through SendInput's older twin.</summary>
internal static class Modifiers
{
    public const byte Ctrl = 0x11, Shift = 0x10;
    private const uint KEYEVENTF_KEYUP = 0x2;

    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, nuint extra);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);

    public static void Down(byte vk) => keybd_event(vk, 0, 0, 0);
    public static void Up(byte vk) => keybd_event(vk, 0, KEYEVENTF_KEYUP, 0);

    public static List<int> Held() => Desktop.HeldModifiers.Where(vk => (GetAsyncKeyState(vk) & 0x8000) != 0).ToList();

    public static void ReleaseAll()
    {
        foreach (var vk in Held()) keybd_event((byte)vk, 0, KEYEVENTF_KEYUP, 0);
    }
}

/// <summary>PASS, FAIL and SKIP lines on the console and in check.log, and results.json at the end.</summary>
internal sealed class Report(string folder)
{
    private readonly List<object> results = new();
    private readonly StringBuilder log = new();
    private int failed;

    private void Line(string s)
    {
        Console.WriteLine(s);
        log.AppendLine(s);
    }

    public void Note(string s) => Line("     " + s);

    public void Pass(string name, long ms, string detail) => Add("PASS", name, ms, detail);

    public void Fail(string name, long ms, string detail) { failed++; Add("FAIL", name, ms, detail); }

    public void Skip(string name, string why) => Add("SKIP", name, 0, why);

    private void Add(string status, string name, long ms, string detail)
    {
        results.Add(new { status, name, ms, detail });
        Line($"{status} {name} ({ms} ms): {detail}");
    }

    public int Finish()
    {
        Line(failed == 0 ? $"All {results.Count} checks passed or skipped." : $"{failed} of {results.Count} checks FAILED.");
        try
        {
            File.WriteAllText(Path.Combine(folder, "check.log"), log.ToString());
            File.WriteAllText(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) { Console.WriteLine("could not write the report: " + e.Message); }
        return failed == 0 ? 0 : 1;
    }
}
