using System.Globalization;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>
/// "Dim from <see cref="From"/> until <see cref="Until"/>": a daily time window, which may run over
/// midnight (23:00 → 07:00). From == Until means never.
/// </summary>
public readonly record struct DimSchedule(TimeOnly From, TimeOnly Until)
{
    /// <summary>True if <paramref name="now"/> is inside the window (From inclusive, Until exclusive).</summary>
    public bool Contains(TimeOnly now) =>
        From != Until && (From < Until
            ? now >= From && now < Until
            : now >= From || now < Until); // runs over midnight

    /// <summary>The brightness multiplier at <paramref name="now"/>: <paramref name="dimmed"/> (0..1) inside the window, else 1.</summary>
    public double BrightnessAt(TimeOnly now, double dimmed) => Contains(now) ? Math.Clamp(dimmed, 0, 1) : 1;

    /// <summary>Parses "HH:mm" (24 h). Returns false for anything else.</summary>
    public static bool TryParseTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text?.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
}
