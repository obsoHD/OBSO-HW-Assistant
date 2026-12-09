namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>
/// Everything an effect needs to draw one frame.
/// </summary>
/// <param name="Time">Seconds since the effect started.</param>
/// <param name="Palette">The theme's colours, at least one.</param>
/// <param name="Speed">0 (slowest) .. 1 (fastest).</param>
/// <param name="Brightness">0 .. 1, applied by the effect to every LED.</param>
/// <param name="Sensor">The theme's sensor mapped to 0..1, or null when there is no reading.</param>
/// <param name="Intensity">0 .. 1, the effect's own extra knob (density, flame height, strike rate…).</param>
/// <param name="Direction">Degrees, for canvas effects that move: 0 = to the right, 90 = up, 180 = left, 270 = down.</param>
/// <param name="LockState">Which of Caps, Num and Scroll Lock are on, as the engine's owner last reported (none by default).</param>
public readonly record struct EffectFrame(double Time, IReadOnlyList<Rgb> Palette, double Speed, double Brightness, double? Sensor, double Intensity = 0.5, double Direction = 0, LockKeys LockState = LockKeys.None);

/// <summary>
/// The keyboard lock toggles that are on. Only the toggle state, never which keys are pressed: the
/// app reads it a few times a second and hands it to the engine (<see cref="LightingEngine.SetLockState"/>).
/// </summary>
[Flags]
public enum LockKeys : byte
{
    None = 0,
    CapsLock = 1,
    NumLock = 2,
    ScrollLock = 4,
}

/// <summary>Gallery group of an effect.</summary>
public enum EffectCategory
{
    /// <summary>Calm, slow or still looks.</summary>
    Ambient,
    /// <summary>Patterns that travel across the devices.</summary>
    Motion,
    /// <summary>Fire, water, weather and sky.</summary>
    Nature,
    /// <summary>Fast, punchy, beat-like.</summary>
    Party,
    /// <summary>Driven by a hardware sensor.</summary>
    Sensor,
    /// <summary>Made for keyboards, usually as a layer over another effect.</summary>
    Keyboard,
}

/// <summary>Outside inputs an effect reads besides time and its knobs, so a UI can say what it needs.</summary>
[Flags]
public enum EffectInputs
{
    None = 0,
    /// <summary>A sensor reading (<see cref="EffectFrame.Sensor"/>).</summary>
    Sensor = 1,
    /// <summary>Key presses. Needs keyboard input, which is opt-in.</summary>
    Keys = 2,
    /// <summary>Audio playing on the PC (opt-in).</summary>
    Audio = 4,
    /// <summary>Screen colours (opt-in).</summary>
    Screen = 8,
    /// <summary>Caps, Num and Scroll Lock state only (<see cref="EffectFrame.LockState"/>), not key presses.</summary>
    LockState = 16,
}

/// <summary>Where an effect draws.</summary>
public enum EffectSpace
{
    /// <summary>Along each zone in LED order, as a 1-D strip (index 0 = first LED).</summary>
    Strip,
    /// <summary>At each LED's real position on the shared canvas, so motion crosses keys and devices continuously.</summary>
    Canvas,
}

/// <summary>Which knob a parameter is, so a UI can pick the right control.</summary>
public enum EffectParamKind { Speed, Intensity, Direction, Palette }

/// <summary>
/// One knob an effect uses, for building its controls. <see cref="Meaning"/> says what it does for
/// this effect (e.g. "Flame height"); for a palette, <see cref="Min"/>/<see cref="Max"/> are colour counts.
/// </summary>
public sealed record EffectParam(EffectParamKind Kind, string Label, string? Meaning, double Min, double Max, double Default);

/// <summary>Builds the usual parameter lists.</summary>
public static class EffectParams
{
    public static EffectParam Speed { get; } = new(EffectParamKind.Speed, "Speed", null, 0, 1, 0.5);
    public static EffectParam Direction { get; } = new(EffectParamKind.Direction, "Direction", "Degrees: 0 right, 90 up, 180 left, 270 down", 0, 360, 0);
    public static EffectParam Palette(string? meaning = null) => new(EffectParamKind.Palette, "Palette", meaning, 1, ThemeFile.MaxColors, 3);
    public static EffectParam Intensity(string meaning) => new(EffectParamKind.Intensity, "Intensity", meaning, 0, 1, 0.5);

    /// <summary>
    /// The knobs an effect uses when it doesn't list its own: palette, speed (unless it is still),
    /// intensity (if it has a meaning) and direction (canvas effects).
    /// </summary>
    public static IReadOnlyList<EffectParam> For(ILightingEffect effect)
    {
        ArgumentNullException.ThrowIfNull(effect);
        return For(effect, effect.Space == EffectSpace.Canvas);
    }

    /// <summary>
    /// Like <see cref="For(ILightingEffect)"/>, for canvas effects that have no direction (they move
    /// around a centre, or fall down): <paramref name="direction"/> says whether to list one.
    /// </summary>
    public static IReadOnlyList<EffectParam> For(ILightingEffect effect, bool direction, string? paletteMeaning = null)
    {
        ArgumentNullException.ThrowIfNull(effect);
        var list = new List<EffectParam>(4) { Palette(paletteMeaning) };
        if (!effect.IsStill) list.Add(Speed);
        if (effect.IntensityMeaning is { } meaning) list.Add(Intensity(meaning));
        if (direction) list.Add(Direction);
        return list;
    }
}

/// <summary>
/// A lighting effect: a pure function from (frame, LED) to colour. Effects keep no state
/// between frames and allocate nothing per frame, so one instance can drive every device at once.
/// Randomness comes from hashing (LED, time slot), so the same moment always looks the same.
/// </summary>
public interface ILightingEffect
{
    /// <summary>Stable id used in theme files, e.g. "wave".</summary>
    string Id { get; }
    string Name { get; }
    string Description { get; }
    /// <summary>What <see cref="EffectFrame.Intensity"/> controls, or null if the effect ignores it.</summary>
    string? IntensityMeaning => null;
    /// <summary>Where the effect draws. Strip effects only implement the 1-D <see cref="Render(in EffectFrame, Span{Rgb})"/>.</summary>
    EffectSpace Space => EffectSpace.Strip;
    /// <summary>Gallery group.</summary>
    EffectCategory Category => EffectCategory.Ambient;
    /// <summary>Outside inputs the effect reads (sensor, lock state…); none for most.</summary>
    EffectInputs Inputs => EffectInputs.None;
    /// <summary>
    /// True when the effect looks the same frame to frame unless an input changes, so the engine can
    /// refresh it slowly and a UI can hide the speed knob.
    /// </summary>
    bool IsStill => false;
    /// <summary>The knobs this effect uses, for building its controls. Not for the render path.</summary>
    IReadOnlyList<EffectParam> Params => EffectParams.For(this);
    /// <summary>Fills <paramref name="leds"/> (one strip, index 0 = first LED) for this frame.</summary>
    void Render(in EffectFrame frame, Span<Rgb> leds);
    /// <summary>
    /// Fills <paramref name="leds"/> knowing where each LED is (<paramref name="points"/>, same length).
    /// The default draws the 1-D strip, so strip effects look exactly as they always did.
    /// </summary>
    void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds) => Render(frame, leds);
}

/// <summary>The built-in effects, looked up by id.</summary>
public static class Effects
{
    public static IReadOnlyList<ILightingEffect> All { get; } =
    [
        // Classics
        new StaticEffect(), new BreathingEffect(), new CycleEffect(), new WaveEffect(), new RainbowEffect(),
        // Nature
        new FireEffect(), new CandleEffect(), new LightningEffect(), new RainEffect(), new OceanEffect(),
        new AuroraEffect(), new TwinkleEffect(), new SunriseEffect(), new LavaEffect(),
        // Motion
        new CometEffect(), new ScannerEffect(), new RippleEffect(), new PlasmaEffect(), new BounceEffect(),
        // Party
        new DiscoEffect(), new PopcornEffect(), new FireworksEffect(), new PoliceEffect(), new HeartbeatEffect(),
        // Sensor
        new SensorEffect(),
        // Canvas: ambient
        new GradientEffect(), new ZonesEffect(), new BreathingGradientEffect(), new FlowEffect(), new SparkleEffect(),
        // Canvas: motion
        new SweepEffect(), new RainbowSpiralEffect(), new SwirlEffect(), new ShockwaveEffect(), new WipeEffect(),
        new StarfieldEffect(), new MatrixEffect(),
        // Canvas: nature
        new MeteorEffect(), new PondEffect(), new FirefliesEffect(),
        // Keyboard
        new LockKeysEffect(),
    ];

    public static ILightingEffect? Find(string? id) =>
        All.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Colour at position t (0..1) along the palette as a smooth gradient. wrap = loop back to the first colour.</summary>
    public static Rgb Gradient(IReadOnlyList<Rgb> palette, double t, bool wrap)
    {
        int n = palette.Count;
        if (n == 0) return Rgb.Black;
        if (n == 1) return palette[0];
        t = wrap ? t - Math.Floor(t) : Math.Clamp(t, 0, 1);
        double pos = t * (wrap ? n : n - 1);
        int i = (int)Math.Floor(pos);
        double f = pos - i;
        var a = palette[i % n];
        var b = palette[(i + 1) % n];
        return Rgb.Lerp(a, b, f);
    }

    /// <summary>Maps speed 0..1 to cycles per second (0.05 .. 1 Hz, roughly exponential).</summary>
    public static double Hz(double speed) => 0.05 * Math.Pow(20, Math.Clamp(speed, 0, 1));
}

/// <summary>Holds the palette as a gradient across the strip; a single colour fills it.</summary>
public sealed class StaticEffect : ILightingEffect
{
    public string Id => "static";
    public EffectCategory Category => EffectCategory.Ambient;
    public bool IsStill => true;
    public string Name => "Static";
    public string Description => "Solid colour, or the palette spread across the LEDs.";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        for (int i = 0; i < leds.Length; i++)
            leds[i] = Effects.Gradient(f.Palette, leds.Length == 1 ? 0 : (double)i / (leds.Length - 1), wrap: false).Scale(f.Brightness);
    }
}

/// <summary>Fades in and out, moving to the next palette colour on every breath.</summary>
public sealed class BreathingEffect : ILightingEffect
{
    public string Id => "breathing";
    public EffectCategory Category => EffectCategory.Ambient;
    public string Name => "Breathing";
    public string Description => "Fades in and out, one palette colour per breath.";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double cycles = f.Time * Effects.Hz(f.Speed);
        int idx = (int)Math.Floor(cycles) % f.Palette.Count;
        double level = 0.5 - 0.5 * Math.Cos(2 * Math.PI * (cycles - Math.Floor(cycles))); // 0 → 1 → 0
        var c = f.Palette[idx].Scale(level * f.Brightness);
        leds.Fill(c);
    }
}

/// <summary>The whole strip blends smoothly through the palette.</summary>
public sealed class CycleEffect : ILightingEffect
{
    public string Id => "cycle";
    public EffectCategory Category => EffectCategory.Ambient;
    public string Name => "Colour cycle";
    public string Description => "All LEDs blend through the palette together.";
    public void Render(in EffectFrame frame, Span<Rgb> leds) =>
        leds.Fill(Effects.Gradient(frame.Palette, frame.Time * Effects.Hz(frame.Speed) / Math.Max(1, frame.Palette.Count), wrap: true).Scale(frame.Brightness));
}

/// <summary>The palette gradient travels along the strip.</summary>
public sealed class WaveEffect : ILightingEffect
{
    public string Id => "wave";
    public EffectCategory Category => EffectCategory.Motion;
    public string Name => "Wave";
    public string Description => "The palette flows across every device in one direction.";
    public EffectSpace Space => EffectSpace.Canvas;

    /// <summary>Canvas units per palette loop.</summary>
    public const double Wavelength = 0.6;

    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        double shift = f.Time * Effects.Hz(f.Speed) * 0.5;
        for (int i = 0; i < leds.Length; i++)
            leds[i] = Effects.Gradient(f.Palette, (double)i / Math.Max(1, leds.Length) - shift, wrap: true).Scale(f.Brightness);
    }

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        double shift = f.Time * Effects.Hz(f.Speed) * 0.5;
        for (int i = 0; i < leds.Length; i++)
            leds[i] = Effects.Gradient(f.Palette, LightingCanvas.Along(points[i], f.Direction) / Wavelength - shift, wrap: true).Scale(f.Brightness);
    }
}

/// <summary>
/// Colour follows a sensor: the reading picks a point on the palette gradient (first colour = cold,
/// last = hot). Without a reading it shows the first colour dimmed, so a missing sensor is visible.
/// </summary>
public sealed class SensorEffect : ILightingEffect
{
    public string Id => "sensor";
    public EffectCategory Category => EffectCategory.Sensor;
    public EffectInputs Inputs => EffectInputs.Sensor;
    public bool IsStill => true;
    public string Name => "Sensor";
    public string Description => "Colour follows a sensor, e.g. CPU temperature.";
    public void Render(in EffectFrame frame, Span<Rgb> leds)
    {
        var f = frame;
        var c = f.Sensor is { } v
            ? Effects.Gradient(f.Palette, v, wrap: false).Scale(f.Brightness)
            : f.Palette[0].Scale(f.Brightness * 0.3);
        leds.Fill(c);
    }
}
