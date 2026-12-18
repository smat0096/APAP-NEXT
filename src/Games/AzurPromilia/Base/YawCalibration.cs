namespace Apap.Games.AzurPromilia.Base;

/// <summary>
/// Online estimate of how many mouse pixels turn the camera by one degree. It starts from the
/// configured value and follows what the compass actually shows after turns: small turns are
/// ignored, a reading far from the current estimate is rejected once there is a track record,
/// and the estimate moves towards the median of the last eight readings.
///
/// The value depends on the machine: Windows scales relative mouse moves by its pointer speed, and
/// the game scales them again by its own sensitivity. A configured value is therefore only a starting
/// point. A caller that runs many short tasks in a row asks to keep what was learned, so its next
/// task starts from it instead of from the setting. The host is told about every change and can
/// restore what an earlier run learned with <see cref="Remember"/>.
/// </summary>
public sealed class YawCalibration
{
    public const double MinPixelsPerDegree = 1.5, MaxPixelsPerDegree = 80.0;
    private static readonly object _gate = new();
    // The last estimate of the callers that keep it, with the setting it was reached from.
    private static (double Setting, double Pixels)? _kept;
    private readonly List<double> _samples = new(8);
    private readonly double _setting;
    private readonly double _start;
    private readonly bool _keep;

    public double PixelsPerDegree { get; private set; }
    public bool Calibrated { get; private set; }

    /// <summary>Raised on the task thread whenever the kept estimate changes.</summary>
    public static event Action<double>? Learned;

    /// <summary>What one run learned, as the host stores it between launches.</summary>
    public sealed record Memory(double Setting, double Pixels, DateTimeOffset Updated)
    {
        /// <summary>The learned value when it belongs to the given setting, otherwise not a number.</summary>
        public double For(double setting) => Setting == Clamp(setting) ? Pixels : double.NaN;
    }

    public static double Clamp(double value) => Math.Clamp(value, MinPixelsPerDegree, MaxPixelsPerDegree);

    /// <param name="setting">The configured pixels per degree, used as the starting point.</param>
    /// <param name="keepLearned">
    /// Lets following instances that ask the same way start from the estimate of this one. The
    /// estimate is only taken over when the setting is unchanged, so a new setting always wins.
    /// </param>
    public YawCalibration(double setting, bool keepLearned = false)
    {
        _setting = Clamp(setting);
        _keep = keepLearned;
        double start = _setting;
        if (keepLearned)
        {
            lock (_gate)
                if (_kept is { } kept && kept.Setting == _setting) start = kept.Pixels;
        }
        PixelsPerDegree = _start = Clamp(start);
    }

    /// <summary>Makes callers that keep their estimate start from what an earlier run learned for a setting.</summary>
    public static void Remember(double setting, double pixels)
    {
        if (!double.IsFinite(pixels)) return;
        double bounded = Clamp(setting), value = Clamp(pixels);
        lock (_gate) _kept = (bounded, value);
    }

    /// <summary>A new target keeps what was learned. An estimate without a track record goes back to where it started.</summary>
    public void Reset()
    {
        if (!Calibrated) PixelsPerDegree = _start;
    }

    /// <summary>Feeds one turn and the camera rotation it produced. True when the estimate moved.</summary>
    public bool Observe(int mouseDx, double observedDeg)
    {
        if (Math.Abs(mouseDx) < 15 || Math.Abs(observedDeg) < 4.0) return false;
        if (Math.Sign(observedDeg) != Math.Sign(mouseDx)) return false;

        double measured = Math.Abs(mouseDx / observedDeg);
        if (!double.IsFinite(measured) || measured < MinPixelsPerDegree || measured > MaxPixelsPerDegree) return false;
        if (Calibrated)
        {
            double ratio = measured / PixelsPerDegree;
            if (ratio < 0.45 || ratio > 2.2) return false;
        }

        if (_samples.Count >= 8) _samples.RemoveAt(0);
        _samples.Add(measured);

        var sorted = new List<double>(_samples);
        sorted.Sort();
        double rawMedian = sorted[sorted.Count / 2];
        double target = rawMedian;
        if (sorted.Count >= 3)
        {
            var inliers = new List<double>(sorted.Count);
            foreach (double v in sorted)
                if (Math.Abs(v - rawMedian) <= 0.25 * rawMedian) inliers.Add(v);
            if (inliers.Count > 0) target = inliers[inliers.Count / 2];
        }

        if (_samples.Count == 1)
            PixelsPerDegree = Math.Clamp(PixelsPerDegree + 0.75 * (target - PixelsPerDegree), MinPixelsPerDegree, MaxPixelsPerDegree);
        else if (_samples.Count == 2)
        {
            PixelsPerDegree = Math.Clamp(PixelsPerDegree + 0.65 * (target - PixelsPerDegree), MinPixelsPerDegree, MaxPixelsPerDegree);
            Calibrated = true;
        }
        else
        {
            Calibrated = true;
            double blended = PixelsPerDegree + 0.30 * (target - PixelsPerDegree);
            PixelsPerDegree = Math.Clamp(blended,
                Math.Max(MinPixelsPerDegree, PixelsPerDegree * 0.80),
                Math.Min(MaxPixelsPerDegree, PixelsPerDegree * 1.20));
        }
        if (_keep)
        {
            lock (_gate) _kept = (_setting, PixelsPerDegree);
            Learned?.Invoke(PixelsPerDegree);
        }
        return true;
    }
}
