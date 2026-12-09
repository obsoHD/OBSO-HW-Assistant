using System.Globalization;

namespace Obso.HwAssistant.Sdk.Fans;

/// <summary>One point of a fan curve: at <paramref name="Celsius"/> the fan runs at <paramref name="Duty"/> percent.</summary>
public readonly record struct FanCurvePoint(double Celsius, double Duty)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Celsius:0.#} °C → {Duty:0.#} %");
}

/// <summary>A curve that can't be used: too few or too many points, duplicate temperatures, values out of range.</summary>
public sealed class FanCurveException : Exception
{
    public FanCurveException() : base("Invalid fan curve.") { }
    public FanCurveException(string message) : base(message) { }
    public FanCurveException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Temperature → duty, by linear interpolation between 2..8 points. Below the first point the
/// first duty applies, above the last point the last duty (clamped, never extrapolated).
/// <para>
/// The curve is normalised when it's built: points are sorted by temperature, duties are raised
/// to <see cref="MinimumDuty"/> and made non-decreasing (a hotter part never gets a slower fan).
/// Fan stop (0 %) is deliberately not possible in this version.
/// </para>
/// </summary>
public sealed class FanCurve
{
    public const int MinPoints = 2;
    public const int MaxPoints = 8;
    public const double MinCelsius = 0;
    public const double MaxCelsius = 110;
    /// <summary>Points closer than this are treated as duplicates.</summary>
    public const double MinSpacing = 1;
    /// <summary>Lowest duty a curve can ask for, so a fan is never stopped by a curve.</summary>
    public const double MinimumDuty = 20;

    readonly FanCurvePoint[] _points;

    public FanCurve(IEnumerable<FanCurvePoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        var list = points.ToList();
        if (list.Count is < MinPoints or > MaxPoints)
            throw new FanCurveException($"A fan curve needs {MinPoints} to {MaxPoints} points (got {list.Count}).");
        foreach (var p in list)
        {
            if (!double.IsFinite(p.Celsius) || !double.IsFinite(p.Duty))
                throw new FanCurveException("Fan curve values must be numbers.");
            if (p.Celsius is < MinCelsius or > MaxCelsius)
                throw new FanCurveException($"Fan curve temperatures must be {MinCelsius:0}..{MaxCelsius:0} °C (got {p.Celsius:0.#}).");
            if (p.Duty is < 0 or > 100)
                throw new FanCurveException($"Fan curve duty must be 0..100 % (got {p.Duty:0.#}).");
        }
        list.Sort((a, b) => a.Celsius.CompareTo(b.Celsius));
        for (int i = 1; i < list.Count; i++)
            if (list[i].Celsius - list[i - 1].Celsius < MinSpacing)
                throw new FanCurveException($"Two fan curve points are at the same temperature ({list[i].Celsius:0.#} °C).");

        _points = new FanCurvePoint[list.Count];
        double floor = MinimumDuty;
        for (int i = 0; i < list.Count; i++)
        {
            floor = Math.Max(floor, list[i].Duty);
            _points[i] = new FanCurvePoint(list[i].Celsius, floor);
        }
    }

    /// <summary>Sorted, normalised points.</summary>
    public IReadOnlyList<FanCurvePoint> Points => _points;

    /// <summary>Duty (percent, <see cref="MinimumDuty"/>..100) for a temperature.</summary>
    public double DutyAt(double celsius)
    {
        if (double.IsNaN(celsius)) return 100; // no meaningful reading: be safe
        var p = _points;
        if (celsius <= p[0].Celsius) return p[0].Duty;
        if (celsius >= p[^1].Celsius) return p[^1].Duty;
        for (int i = 1; i < p.Length; i++)
        {
            if (celsius > p[i].Celsius) continue;
            var a = p[i - 1];
            var b = p[i];
            double f = (celsius - a.Celsius) / (b.Celsius - a.Celsius);
            return a.Duty + (b.Duty - a.Duty) * f;
        }
        return p[^1].Duty;
    }

    /// <summary>Same points (after normalisation).</summary>
    public bool SameAs(FanCurve other) => other is not null && _points.AsSpan().SequenceEqual(other._points);

    public override string ToString() => string.Join(", ", _points);
}

/// <summary>Built-in curves. <see cref="Custom"/> means the user's own points.</summary>
public enum FanPreset { Silent, Balanced, Performance, Custom }

/// <summary>
/// The preset curves. All of them reach 100 % at or below 85 °C, before the safety override
/// (<see cref="FanTuning.CriticalCelsius"/>) would have to step in.
/// </summary>
public static class FanPresets
{
    public static FanCurve Silent { get; } = new([new(30, 20), new(50, 30), new(65, 50), new(75, 70), new(85, 100)]);
    public static FanCurve Balanced { get; } = new([new(30, 25), new(45, 35), new(60, 55), new(70, 75), new(80, 100)]);
    public static FanCurve Performance { get; } = new([new(30, 40), new(45, 55), new(60, 75), new(70, 90), new(75, 100)]);

    /// <summary>All presets that have a fixed curve, in display order.</summary>
    public static IReadOnlyList<FanPreset> Fixed { get; } = [FanPreset.Silent, FanPreset.Balanced, FanPreset.Performance];

    /// <summary>The preset's curve; <see cref="FanPreset.Custom"/> has none and gets Balanced.</summary>
    public static FanCurve For(FanPreset preset) => preset switch
    {
        FanPreset.Silent => Silent,
        FanPreset.Performance => Performance,
        _ => Balanced,
    };
}
