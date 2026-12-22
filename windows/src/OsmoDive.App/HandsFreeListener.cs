#pragma warning disable CS0618
using NAudio.CoreAudioApi;
using NAudio.Wave;
using OsmoDive.Core;

namespace OsmoDive.App;

/// <summary>
/// Continuous background microphone listener for Hands-Free mode.
/// Uses adaptive RMS VAD (<see cref="VadDetector"/>) calibrated for ambient room noise
/// and local Parakeet/Whisper transcription. Supports both one-shot ("stella, open notepad")
/// and two-step wake ("stella" -> chime + 6s listening window -> command).
/// </summary>
internal sealed class HandsFreeListener : IDisposable
{
    public const int TwoStepWindowSeconds = 6;

    private readonly Speech speech;
    private readonly Settings settings;
    private readonly object gate = new();
    private readonly VadDetector vad;
    private readonly List<float> scratch = new();

    private WasapiCapture? capture;
    private MMDevice? device;
    private MMDeviceEnumerator? enumerator;
    private SampleKind kind;
    private int channels;
    private int rate;
    private bool enabled;
    private bool userPaused;
    private bool busy;
    private bool processing;
    private bool disposed;
    private long cooldownUntilMs;
    private long awakeUntilMs;
    private long lastRmsLogMs;
    private CancellationTokenSource? transcribeCts;

    /// <summary>Raised on a worker thread when a command should execute.</summary>
    public event Action<string>? CommandHeard;
    /// <summary>Raised on a worker thread when the user says only the wake word (two-step wake).</summary>
    public event Action? WakeTriggered;
    /// <summary>Raised whenever listening/paused state changes.</summary>
    public event Action? StateChanged;
    /// <summary>Raised when hands-free could not open a microphone.</summary>
    public event Action<string>? Error;

    public bool Enabled { get { lock (gate) return enabled; } }
    public bool UserPaused { get { lock (gate) return userPaused; } }
    public bool IsAwakeWindow { get { lock (gate) return Environment.TickCount64 < awakeUntilMs; } }
    public bool ActivelyListening { get { lock (gate) return enabled && !userPaused && !busy && !disposed && capture is not null; } }

    public HandsFreeListener(Speech speech, Settings settings)
    {
        this.speech = speech;
        this.settings = settings;
        vad = new VadDetector(settings.VadThreshold);
        vad.Calibrated += (floor, trig) =>
            DebugLog.Write($"[HandsFree] Calibrated noiseFloor={floor:0.0000} effectiveThreshold={trig:0.0000}");
    }

    public void UpdateConfig()
    {
        lock (gate) vad.Threshold = Math.Clamp(settings.VadThreshold, 0.004, 0.12);
    }

    public void SetEnabled(bool on)
    {
        bool shouldOpen;
        lock (gate)
        {
            if (enabled == on) return;
            enabled = on;
            if (on) userPaused = false;
            else awakeUntilMs = 0;
            shouldOpen = enabled && !userPaused && !busy && !disposed;
        }
        DebugLog.Write($"[HandsFree] State enabled={on}");
        if (shouldOpen) _ = Task.Run(() => OpenAsync(recalibrate: true));
        else _ = Task.Run(CloseDevice);
        StateChanged?.Invoke();
    }

    public void SetUserPaused(bool paused)
    {
        bool shouldOpen;
        lock (gate)
        {
            if (userPaused == paused) return;
            userPaused = paused;
            if (paused) awakeUntilMs = 0;
            shouldOpen = enabled && !userPaused && !busy && !disposed;
        }
        DebugLog.Write($"[HandsFree] State userPaused={paused}");
        if (shouldOpen) _ = Task.Run(() => OpenAsync(recalibrate: true));
        else _ = Task.Run(CloseDevice);
        StateChanged?.Invoke();
    }

    public void SetBusy(bool isBusy, int cooldownMs = 0)
    {
        bool shouldOpen;
        lock (gate)
        {
            busy = isBusy;
            if (!isBusy && cooldownMs > 0)
                cooldownUntilMs = Environment.TickCount64 + cooldownMs;
            if (isBusy) vad.Reset(recalibrate: false);
            shouldOpen = enabled && !userPaused && !busy && !disposed;
        }
        if (isBusy) _ = Task.Run(CloseDevice);
        else if (shouldOpen) _ = Task.Run(() => OpenAsync(recalibrate: false));
        StateChanged?.Invoke();
    }

    public void RestartDevice()
    {
        bool shouldOpen;
        lock (gate) shouldOpen = enabled && !userPaused && !busy && !disposed;
        _ = Task.Run(() =>
        {
            CloseDevice();
            if (shouldOpen) OpenAsync(recalibrate: true);
        });
    }

    private void OpenAsync(bool recalibrate)
    {
        lock (gate)
        {
            if (disposed || !enabled || userPaused || busy || capture is not null) return;
            try
            {
                enumerator ??= new MMDeviceEnumerator();
                MMDevice? d = null;
                if (settings.MicDevice is { Length: > 0 } id)
                {
                    try { d = enumerator.GetDevice(id); if (d.State != DeviceState.Active) { d.Dispose(); d = null; } }
                    catch (Exception e) { Native.Log("hands-free mic", e); d = null; }
                }
                if (d is null && !enumerator.TryGetDefaultAudioEndpoint(DataFlow.Capture, Role.Console, out d))
                {
                    DebugLog.Write("[HandsFree] ERROR: No active recording device found");
                    Error?.Invoke("No microphone found for Hands-Free mode.");
                    return;
                }
                var c = new WasapiCapture(d, true, 20);
                var f = c.WaveFormat;
                var k = Kind(f);
                if (k is null) { c.Dispose(); d.Dispose(); Error?.Invoke("Microphone format is not supported."); return; }
                kind = k.Value;
                channels = f.Channels;
                rate = f.SampleRate;
                vad.Reset(recalibrate: recalibrate);
                capture = c;
                device = d;
                c.DataAvailable += OnData;
                c.RecordingStopped += (_, e) => { if (e.Exception is not null) Native.Log("hands-free stopped", e.Exception); };
                c.StartRecording();
                DebugLog.Write($"[HandsFree] Mic opened name=\"{d.FriendlyName}\" rate={rate} ch={channels} recalibrate={recalibrate}");
            }
            catch (Exception e)
            {
                Native.Log("hands-free open", e);
                DebugLog.Exception("HandsFree Open", e);
                Error?.Invoke("Could not open the microphone for Hands-Free mode.");
                return;
            }
        }
        StateChanged?.Invoke();
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        (float[] Samples, int SampleRate)? utterance = null;
        bool wasSpeaking;
        lock (gate)
        {
            if (!ReferenceEquals(sender, capture) || disposed || !enabled || userPaused || busy || processing) return;
            if (Environment.TickCount64 < cooldownUntilMs) return;
            if (!SpeechSetup.Status.Ready) return;

            scratch.Clear();
            AudioMath.AppendMono(e.Buffer.AsSpan(0, e.BytesRecorded), kind, channels, scratch);
            if (scratch.Count == 0) return;
            var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(scratch);
            wasSpeaking = vad.Speaking;
            utterance = vad.Feed(span, rate);
            if (!wasSpeaking && vad.Speaking)
                DebugLog.Write($"[HandsFree] RMS onset rms={vad.LastRms:0.0000} floor={vad.NoiseFloor:0.0000} trig={vad.EffectiveThreshold:0.0000}");

            var now = Environment.TickCount64;
            if (now - lastRmsLogMs > 5000 && !vad.IsCalibrating)
            {
                lastRmsLogMs = now;
                DebugLog.Write($"[HandsFree] RMS rms={vad.LastRms:0.0000} floor={vad.NoiseFloor:0.0000} trig={vad.EffectiveThreshold:0.0000} awake={now < awakeUntilMs}");
            }

            if (utterance is not null)
            {
                processing = true;
                var ms = (int)(utterance.Value.Samples.Length * 1000.0 / utterance.Value.SampleRate);
                DebugLog.Write($"[HandsFree] ClipCaptured duration={ms}ms rms={vad.LastRms:0.0000}");
            }
        }

        if (utterance is { } u)
            _ = ProcessUtteranceAsync(u.Samples, u.SampleRate);
    }

    private async Task ProcessUtteranceAsync(float[] samples, int sampleRate)
    {
        CancellationTokenSource cts;
        lock (gate)
        {
            transcribeCts?.Cancel();
            transcribeCts?.Dispose();
            cts = transcribeCts = new CancellationTokenSource();
        }

        try
        {
            var audio16k = sampleRate == AudioMath.SpeechRate
                ? samples
                : await Task.Run(() => AudioMath.Resample(samples, sampleRate), cts.Token);

            if (cts.IsCancellationRequested || !SpeechSetup.Status.Ready) return;
            var raw = await speech.Transcribe(audio16k, settings.Speech, cts.Token);
            if (cts.IsCancellationRequested || string.IsNullOrWhiteSpace(raw)) return;
            DebugLog.Write($"[HandsFree STT] \"{raw}\"");

            bool awake;
            lock (gate) awake = Environment.TickCount64 < awakeUntilMs;

            // Two-step wake: if user already said "stella" within the last 6 seconds, execute directly.
            if (awake)
            {
                lock (gate) awakeUntilMs = 0;
                var cleaned = OpenTalk.StripWakeWord(raw, settings.WakeWord) ?? raw.Trim();
                if (cleaned.Length == 0 || OpenTalk.Calls(raw)) return;
                DebugLog.Write($"[WakeWord Accepted] mode=two-step command=\"{cleaned}\"");
                CommandHeard?.Invoke(cleaned);
                return;
            }

            // One-shot command: "stella, open notepad"
            var wakeWord = settings.WakeWord;
            var command = OpenTalk.StripWakeWord(raw, wakeWord);
            if (!string.IsNullOrWhiteSpace(command))
            {
                DebugLog.Write($"[WakeWord Accepted] mode=one-shot wakeWord=\"{wakeWord}\" command=\"{command}\"");
                CommandHeard?.Invoke(command);
                return;
            }

            // Wake word only: chime + "Listening..." pill + 6-second awake window.
            if (OpenTalk.Calls(raw))
            {
                lock (gate) awakeUntilMs = Environment.TickCount64 + TwoStepWindowSeconds * 1000;
                DebugLog.Write($"[WakeWord Accepted] mode=two-step-arm window={TwoStepWindowSeconds}s");
                _ = Task.Run(() => { try { Console.Beep(880, 90); } catch { } });
                WakeTriggered?.Invoke();
                return;
            }

            DebugLog.Write($"[WakeWord Rejected] wakeWord=\"{wakeWord}\" text=\"{raw}\"");
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Native.Log("hands-free transcribe", e);
            DebugLog.Exception("HandsFree Transcribe", e);
        }
        finally
        {
            lock (gate) processing = false;
        }
    }

    private void CloseDevice()
    {
        WasapiCapture? c;
        MMDevice? d;
        CancellationTokenSource? cts;
        lock (gate)
        {
            c = capture; d = device; cts = transcribeCts;
            capture = null; device = null; transcribeCts = null;
            processing = false;
            vad.Reset(recalibrate: false);
        }
        try { cts?.Cancel(); cts?.Dispose(); } catch { }
        if (c is null) return;
        try { c.DataAvailable -= OnData; c.StopRecording(); } catch (Exception e) { Native.Log("hands-free stop", e); }
        try { c.Dispose(); } catch { }
        try { d?.Dispose(); } catch { }
        StateChanged?.Invoke();
    }

    private static readonly Guid FloatFormat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid PcmFormat = new("00000001-0000-0010-8000-00aa00389b71");

    private static SampleKind? Kind(WaveFormat f)
    {
        var encoding = f.Encoding;
        if (f is WaveFormatExtensible x)
            encoding = x.SubFormat == FloatFormat ? WaveFormatEncoding.IeeeFloat : x.SubFormat == PcmFormat ? WaveFormatEncoding.Pcm : encoding;
        return (encoding, f.BitsPerSample) switch
        {
            (WaveFormatEncoding.IeeeFloat, 32) => SampleKind.Float32,
            (WaveFormatEncoding.Pcm, 16) => SampleKind.Int16,
            (WaveFormatEncoding.Pcm, 24) => SampleKind.Int24,
            (WaveFormatEncoding.Pcm, 32) => SampleKind.Int32,
            _ => null,
        };
    }

    public void Dispose()
    {
        lock (gate) disposed = true;
        Task.Run(() =>
        {
            CloseDevice();
            try { enumerator?.Dispose(); } catch { }
        }).Wait(1500);
    }
}
