namespace Obso.HwAssistant.Sdk.Fans;

/// <summary>A temperature and when it was read (UTC), so stale readings can be told apart.</summary>
public readonly record struct TemperatureReading(double Celsius, DateTime TakenUtc);

/// <summary>Why a fan is (or isn't) following its curve right now.</summary>
public enum FanSafety
{
    /// <summary>Following the curve.</summary>
    None,
    /// <summary>The sensor hasn't produced a reading yet; the fan stays under BIOS/hub control.</summary>
    WaitingForSensor,
    /// <summary>The sensor stopped reporting: 100 %.</summary>
    NoReading,
    /// <summary>The last reading is too old: 100 %.</summary>
    Stale,
    /// <summary>The temperature reached the critical threshold: 100 %.</summary>
    Critical,
}

/// <summary>Timing and safety limits for fan control. The defaults are the shipped behaviour.</summary>
public sealed record FanTuning
{
    /// <summary>Duty never goes below this (no fan stop in this version).</summary>
    public double MinimumDuty { get; init; } = FanCurve.MinimumDuty;
    /// <summary>Speed only drops once the temperature is this far below the point that raised it.</summary>
    public double HysteresisCelsius { get; init; } = 2;
    /// <summary>Fastest rise, percent per second.</summary>
    public double MaxRisePerSecond { get; init; } = 10;
    /// <summary>Fastest fall, percent per second.</summary>
    public double MaxFallPerSecond { get; init; } = 5;
    /// <summary>At or above this the fan goes straight to 100 %.</summary>
    public double CriticalCelsius { get; init; } = 90;
    /// <summary>A reading older than this counts as missing: 100 %.</summary>
    public TimeSpan StaleAfter { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>
    /// Longest gap used for step limiting. If ticks were held up (system stall), the fan may still only
    /// drop as if this much time had passed.
    /// </summary>
    public TimeSpan MaxStep { get; init; } = TimeSpan.FromSeconds(2);

    public static FanTuning Default { get; } = new();
}

/// <summary>
/// The per-fan control law: curve, hysteresis, step limiting, duty floor and the safety override.
/// Pure and single-threaded: feed it readings with <see cref="Update"/> and send what it returns.
/// <list type="bullet">
/// <item>Hysteresis: the target rises with <c>curve(t)</c> but only falls to <c>curve(t + H)</c>,
/// so speed drops only after the temperature is H below the point that raised it.</item>
/// <item>Step limit: the output moves towards the target by at most
/// <see cref="FanTuning.MaxRisePerSecond"/> / <see cref="FanTuning.MaxFallPerSecond"/>.</item>
/// <item>Safety: once armed (first good reading), a missing or stale reading, or one at or above
/// <see cref="FanTuning.CriticalCelsius"/>, means 100 % at once, bypassing the step limit.</item>
/// </list>
/// </summary>
public sealed class FanCurveFollower
{
    readonly FanTuning _tuning;
    DateTime? _lastUpdate;

    public FanCurveFollower(FanCurve curve, FanTuning? tuning = null)
    {
        ArgumentNullException.ThrowIfNull(curve);
        Curve = curve;
        _tuning = tuning ?? FanTuning.Default;
    }

    public FanCurve Curve { get; set; }
    /// <summary>True once a good reading came in; until then the fan is left alone.</summary>
    public bool Armed { get; private set; }
    /// <summary>Where the output is heading (after hysteresis).</summary>
    public double Target { get; private set; }
    /// <summary>Current output, percent.</summary>
    public double Duty { get; private set; }
    public FanSafety Safety { get; private set; } = FanSafety.WaitingForSensor;

    /// <summary>Forgets everything: the next good reading arms it again.</summary>
    public void Reset()
    {
        Armed = false;
        _lastUpdate = null;
        Target = Duty = 0;
        Safety = FanSafety.WaitingForSensor;
    }

    /// <summary>
    /// Advances to <paramref name="nowUtc"/> with the latest reading (null = none). Returns the duty
    /// to send, or null while not armed (leave the fan under BIOS/hub control).
    /// </summary>
    public double? Update(TemperatureReading? reading, DateTime nowUtc)
    {
        var problem = Check(reading, nowUtc);
        if (!Armed)
        {
            if (problem is FanSafety.NoReading or FanSafety.Stale)
            {
                Safety = FanSafety.WaitingForSensor;
                return null;
            }
            Armed = true;
        }

        double dt = _lastUpdate is { } last ? Math.Clamp((nowUtc - last).TotalSeconds, 0, _tuning.MaxStep.TotalSeconds) : double.PositiveInfinity;
        _lastUpdate = nowUtc;
        Safety = problem;

        if (problem != FanSafety.None)
        {
            Target = Duty = 100;
            return Duty;
        }

        double t = reading!.Value.Celsius;
        double up = Curve.DutyAt(t);
        double down = Curve.DutyAt(t + _tuning.HysteresisCelsius);
        Target = double.IsPositiveInfinity(dt) ? up : Math.Clamp(Target, up, Math.Max(up, down));
        Target = Math.Clamp(Target, _tuning.MinimumDuty, 100);

        if (double.IsPositiveInfinity(dt)) Duty = Target;
        else
        {
            double delta = Target - Duty;
            delta = Math.Clamp(delta, -_tuning.MaxFallPerSecond * dt, _tuning.MaxRisePerSecond * dt);
            Duty += delta;
        }
        Duty = Math.Clamp(Duty, _tuning.MinimumDuty, 100);
        return Duty;
    }

    FanSafety Check(TemperatureReading? reading, DateTime nowUtc)
    {
        if (reading is not { } r || !double.IsFinite(r.Celsius)) return FanSafety.NoReading;
        if (nowUtc - r.TakenUtc > _tuning.StaleAfter) return FanSafety.Stale;
        if (r.Celsius >= _tuning.CriticalCelsius) return FanSafety.Critical;
        return FanSafety.None;
    }
}
