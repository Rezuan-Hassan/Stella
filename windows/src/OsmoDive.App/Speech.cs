using System.IO;
using OsmoDive.Core;

namespace OsmoDive.App;

// =====================================================================================================================
// Speech on Windows: public API for Program and the settings window (wire these after the merge).
//
// Engines: NVIDIA Parakeet TDT 0.6B v2 (sherpa-onnx, the default) and Whisper (whisper.net, the fallback). The
// transcription uses SpeechSetup.Status.Active: the preferred engine when installed, else the other one when installed.
//
// Setup (static, any thread; events come on worker threads):
//   SpeechSetup.Status                     -> SpeechStatus snapshot: Preferred, Active (null = nothing installed, Ready
//                                             false), ParakeetInstalled, WhisperInstalled, WhisperModel, Installing
//                                             (SpeechProgress or null), Error (text for the owner or null).
//   SpeechSetup.Changed                    -> event, raised on worker threads; marshal to the UI thread.
//   SpeechSetup.StartInstall(engine, progress, ct) -> Task. Downloads (resumes), checks SHA-256, unpacks, loads.
//                                             Throws DiveError with owner-facing text; OperationCanceledException on cancel.
//                                             Call it from the settings window only, never from the talk key.
//   SpeechSetup.Cancel()                   -> stops a running install; the .part file stays for resume.
//   SpeechSetup.Preferred                  -> SpeechEngine.Parakeet (default) or SpeechEngine.Whisper. Persist it in
//                                             Settings and set it at start.
//   SpeechSetup.WhisperModel               -> "base.en" or "small.en" (Settings.Speech).
//   SpeechSetup.SizeText(engine)           -> "482 MB" style text for the download button.
//
// Per instance (Program owns one Speech):
//   new Speech()                           -> also loads the active engine in the background and runs a second of
//                                             silence through it (warm-up), so the first request is fast.
//   speech.Devices()                       -> List<MicDevice(Id, Name, IsDefault)>, active recording devices.
//   speech.DeviceId                        -> null follows the Windows default device (and its changes); else an Id.
//   speech.PreRoll                         -> off by default; on keeps the mic open and keeps 300 ms before the key.
//   speech.Vocabulary                      -> app names; Whisper gets them as its prompt (set after Apps load).
//   speech.Start() / Finish() / Stop() / Transcribe(audio, whisperModel, ct) -> as before. Finish records up to 250 ms
//                                             more after the key comes up (less once the end is quiet). Transcribe throws DiveError("Speech is not set up
//                                             yet...") when no engine is installed, and DiveError(SpeechSetup.RuntimeMessage)
//                                             when the native library cannot load (Visual C++ Redistributable link).
// =====================================================================================================================

/// <summary>Records while the talk key is held and turns the words into text on this PC (Parakeet, or Whisper as fallback).</summary>
internal sealed class Speech : IDisposable
{
    private readonly Mic mic = new();
    private readonly SemaphoreSlim busy = new(1, 1);
    private IRecognizer? recognizer;
    private string? loadedKey;
    private volatile bool disposed;

    public bool Recording => mic.Taking;

    /// <summary>App names for Whisper's prompt. Parakeet has no prompt.</summary>
    public IReadOnlyList<string> Vocabulary { get; set; } = Array.Empty<string>();

    public string? DeviceId { get => mic.DeviceId; set => mic.DeviceId = value; }
    public bool PreRoll { get => mic.PreRoll; set => mic.PreRoll = value; }
    public List<MicDevice> Devices() => mic.Devices();

    public Speech()
    {
        SpeechSetup.Warmer = WarmUp;
        SpeechSetup.Changed += OnChanged;
        if (SpeechSetup.Status.Ready) _ = Quiet(WarmUp(CancellationToken.None));
    }

    /// <summary>The preferred engine or the Whisper model changed: load the new active engine ahead of use.</summary>
    private void OnChanged()
    {
        if (disposed || SpeechSetup.Status is not { Active: { } engine } s || s.Installing is not null) return;
        if (loadedKey != Key(engine)) _ = Quiet(WarmUp(CancellationToken.None));
    }

    private static async Task Quiet(Task t)
    {
        try { await t; } catch (Exception e) { Native.Log("speech warm-up", e); }
    }

    private static string Key(SpeechEngine e) => e == SpeechEngine.Parakeet ? "parakeet" : "whisper:" + SpeechSetup.WhisperModel;

    /// <summary>Opens the microphone. False when there is none or Windows privacy settings block it.</summary>
    public bool Start()
    {
        Stop();
        var ok = mic.Begin();
        Usage.Mic(ok);
        return ok;
    }

    /// <summary>
    /// Records up to 250 ms more (less once the end is quiet), stops and returns the audio (16 kHz mono) and the tail's
    /// length, or null for a tap, silence or a stop.
    /// </summary>
    public async Task<(float[] Audio, string? Why, double TailMs)?> Finish()
    {
        if (await mic.End() is not { } got) return null;
        if (got.Held.TotalSeconds < 0.3) return null;
        if (got.Loudest < 0.01) return (Array.Empty<float>(), "I did not hear anything. Check the microphone in Windows Settings, Privacy, Microphone.", got.TailMs);
        return (got.Audio, null, got.TailMs);
    }

    public void Stop() => mic.Abort();

    /// <summary>
    /// The words, on a worker thread. The engine stays loaded between requests. Cancelling stops the wait at once;
    /// a decode already inside the native engine finishes in the background and its words are dropped.
    /// </summary>
    /// <param name="model">The Whisper model ("base.en" or "small.en") for the fallback.</param>
    public async Task<string> Transcribe(float[] audio, string model, CancellationToken token)
    {
        SpeechSetup.WhisperModel = model;
        var prompt = SpeechModels.Prompt(Vocabulary);
        var work = Task.Run(async () =>
        {
            await busy.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                var r = Loaded();
                return Clean(await r.Transcribe(audio, prompt, token));
            }
            finally { busy.Release(); }
        }, token);
        _ = work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return await work.WaitAsync(token);
    }

    /// <summary>Loads the active engine and runs one second of silence through it, so the first request does not pay for it.</summary>
    public async Task WarmUp(CancellationToken token)
    {
        await Task.Run(async () =>
        {
            await busy.WaitAsync(token);
            try
            {
                if (disposed || !SpeechSetup.Status.Ready) return;
                var r = Loaded();
                await r.Transcribe(new float[AudioMath.SpeechRate], "", token);
            }
            finally { busy.Release(); }
        }, token);
    }

    /// <summary>The active engine, loaded. Holds <see cref="busy"/>. A model that will not load is marked broken, and the other engine is tried.</summary>
    private IRecognizer Loaded()
    {
        for (int tries = 0; tries < 2; tries++)
        {
            var engine = SpeechSetup.Status.Active ?? throw new DiveError("Speech is not set up yet. Open Stella settings to set up Parakeet speech.");
            var key = Key(engine);
            if (recognizer is not null && loadedKey == key) return recognizer;
            recognizer?.Dispose();
            recognizer = null; loadedKey = null;
            try
            {
                var loading = System.Diagnostics.Stopwatch.StartNew();
                recognizer = Recognizers.Load(engine, SpeechSetup.WhisperModel);
                loadedKey = key;
                Usage.Speech(engine, loadMs: loading.Elapsed.TotalMilliseconds);
                return recognizer;
            }
            catch (DiveError e)
            {
                // The native runtime is missing: the other engine would fail the same way.
                SpeechSetup.MarkBroken(engine, e.Message);
                throw;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Native.Log("speech load", e);
                SpeechSetup.MarkBroken(engine, "The speech model could not load. Download it again in Stella settings.");
            }
        }
        throw new DiveError("The speech model could not load. Download it again in Stella settings.");
    }

    /// <summary>Whisper marks silence and noise in brackets, such as [BLANK_AUDIO] or (wind blowing). Those are not words.</summary>
    public static string Clean(string text)
    {
        var s = System.Text.RegularExpressions.Regex.Replace(text, @"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*", " ");
        return System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();
    }

    public void Dispose()
    {
        disposed = true;
        SpeechSetup.Changed -= OnChanged;
        if (SpeechSetup.Warmer == WarmUp) SpeechSetup.Warmer = null;
        mic.Dispose();
        // A decode may still run; free the engine only when it is done.
        if (busy.Wait(2000)) { recognizer?.Dispose(); recognizer = null; busy.Release(); }
    }
}
