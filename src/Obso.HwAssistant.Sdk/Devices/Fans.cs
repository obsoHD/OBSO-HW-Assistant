namespace Obso.HwAssistant.Sdk.Devices;

/// <summary>One fan a fan controller can read and drive.</summary>
/// <param name="Name">Name to show, e.g. "QX fan 1".</param>
/// <param name="Channel">The controller's own channel number for this fan.</param>
public sealed record FanChannel(string Name, int Channel);

/// <summary>
/// A device that reports fan speeds and temperatures and accepts fan duty. Implemented by fan hubs
/// next to <see cref="ILightingDevice"/>; the fan-control feature talks to fans only through this.
/// </summary>
public interface IFanController
{
    /// <summary>Lowest duty <see cref="SetDuty"/> will send, so a fan is never stopped by mistake.</summary>
    const int MinimumDutyPercent = 20;

    IReadOnlyList<FanChannel> Fans { get; }

    /// <summary>
    /// Reads the current speed of every fan into <paramref name="rpm"/> (index = position in
    /// <see cref="Fans"/>; -1 where the hub has no reading). Returns false if the read failed.
    /// </summary>
    bool TryReadRpm(Span<int> rpm);

    /// <summary>
    /// Reads the controller's temperature probes (°C) into <paramref name="celsius"/>; NaN where a
    /// probe has no reading. Returns the number of probes, or -1 if the read failed.
    /// </summary>
    int TryReadTemperatures(Span<double> celsius);

    /// <summary>Sets one fan (index into <see cref="Fans"/>) to a fixed duty, clamped to <see cref="MinimumDutyPercent"/>..100.</summary>
    /// <exception cref="NotSupportedException">The controller can't set speeds yet (its speed packet is unverified).</exception>
    void SetDuty(int fan, int percent);

    /// <summary>Hands fan speed back to the device's own curves.</summary>
    void RestoreAuto();
}
