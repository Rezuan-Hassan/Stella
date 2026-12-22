namespace OsmoDive.Core;

/// <summary>
/// Lightweight RMS Voice Activity Detector with 1-second ambient noise-floor calibration.
/// Triggers speech when RMS exceeds <c>max(minFloor, noiseFloor * 2.2)</c>.
/// Pure and deterministic so it can be unit tested without audio hardware.
/// </summary>
public sealed class VadDetector
{
    public const int DefaultCalibrationMs = 1000;
    public const int DefaultOnsetMs = 250;
    public const int DefaultSilenceCutoffMs = 1000;
    public const int DefaultMaxClipMs = 12000;
    public const int DefaultPreRollMs = 350;
    public const double NoiseMultiplier = 2.2;
    public const double MinFloorDefault = 0.008;

    private readonly int calibrationMs;
    private readonly int onsetMs;
    private readonly int silenceCutoffMs;
    private readonly int maxClipMs;
    private readonly int preRollMs;
    private readonly List<float> preRoll = new();
    private readonly List<float> clip = new();

    private double calibratedMs;
    private double calSum;
    private int calCount;
    private double aboveMs;
    private double silenceMs;
    private double clipMs;
    private bool speaking;

    public double Threshold { get; set; }
    public double NoiseFloor { get; private set; }
    public bool IsCalibrating => calibrationMs > 0 && calibratedMs < calibrationMs;
    public double EffectiveThreshold => NoiseFloor > 0
        ? Math.Max(Math.Min(Threshold, 0.02), NoiseFloor * NoiseMultiplier)
        : Threshold;
    public float LastRms { get; private set; }
    public bool Speaking => speaking;

    /// <summary>Raised once when the initial 1-second ambient calibration completes.</summary>
    public event Action<double, double>? Calibrated;

    public VadDetector(
        double threshold = MinFloorDefault,
        int onsetMs = DefaultOnsetMs,
        int silenceCutoffMs = DefaultSilenceCutoffMs,
        int maxClipMs = DefaultMaxClipMs,
        int preRollMs = DefaultPreRollMs,
        int calibrationMs = DefaultCalibrationMs)
    {
        Threshold = Math.Clamp(threshold, 0.004, 0.12);
        this.onsetMs = onsetMs;
        this.silenceCutoffMs = silenceCutoffMs;
        this.maxClipMs = maxClipMs;
        this.preRollMs = preRollMs;
        this.calibrationMs = Math.Max(0, calibrationMs);
    }

    public static float ComputeRms(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0) return 0f;
        double sumSq = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double s = samples[i];
            sumSq += s * s;
        }
        return (float)Math.Sqrt(sumSq / samples.Length);
    }

    public void Reset(bool recalibrate = false)
    {
        preRoll.Clear();
        clip.Clear();
        aboveMs = 0;
        silenceMs = 0;
        clipMs = 0;
        speaking = false;
        if (recalibrate)
        {
            calibratedMs = 0;
            calSum = 0;
            calCount = 0;
            NoiseFloor = 0;
        }
    }

    /// <summary>
    /// Feeds a chunk of mono samples at <paramref name="sampleRate"/>.
    /// Returns a completed utterance when silence cutoff or max clip length is reached.
    /// </summary>
    public (float[] Samples, int SampleRate)? Feed(ReadOnlySpan<float> samples, int sampleRate)
    {
        if (samples.Length == 0 || sampleRate <= 0) return null;

        var chunkMs = samples.Length * 1000.0 / sampleRate;
        var rms = ComputeRms(samples);
        LastRms = rms;

        if (IsCalibrating)
        {
            calSum += rms;
            calCount++;
            calibratedMs += chunkMs;
            if (!IsCalibrating && calCount > 0)
            {
                NoiseFloor = calSum / calCount;
                Calibrated?.Invoke(NoiseFloor, EffectiveThreshold);
            }
            return null;
        }

        var trigThreshold = EffectiveThreshold;
        var holdThreshold = Math.Max(MinFloorDefault * 0.8, trigThreshold * 0.85);
        var active = speaking ? rms >= holdThreshold : rms >= trigThreshold;

        if (!speaking)
        {
            for (int i = 0; i < samples.Length; i++) preRoll.Add(samples[i]);
            var maxPreRoll = sampleRate * preRollMs / 1000;
            if (preRoll.Count > maxPreRoll)
                preRoll.RemoveRange(0, preRoll.Count - maxPreRoll);

            if (active)
            {
                aboveMs += chunkMs;
                if (aboveMs >= onsetMs)
                {
                    speaking = true;
                    silenceMs = 0;
                    clip.Clear();
                    clip.AddRange(preRoll);
                    clipMs = clip.Count * 1000.0 / sampleRate;
                    preRoll.Clear();
                }
            }
            else
            {
                aboveMs = 0;
                // Slowly track ambient fan/room noise while quiet.
                if (NoiseFloor > 0 && rms < trigThreshold)
                    NoiseFloor = NoiseFloor * 0.995 + rms * 0.005;
            }
            return null;
        }

        for (int i = 0; i < samples.Length; i++) clip.Add(samples[i]);
        clipMs += chunkMs;

        if (active) silenceMs = 0;
        else silenceMs += chunkMs;

        if (silenceMs >= silenceCutoffMs || clipMs >= maxClipMs)
        {
            var result = clip.ToArray();
            Reset(recalibrate: false);
            return result.Length > 0 ? (result, sampleRate) : null;
        }

        return null;
    }
}
