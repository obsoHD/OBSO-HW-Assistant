namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>
/// Lights the Caps, Num and Scroll Lock keys while their lock is on, everything else black. Meant as
/// a layer with blend <c>max</c>, <c>add</c> or <c>screen</c> over another effect, where black leaves
/// the layer below untouched. Reads only <see cref="EffectFrame.LockState"/>, never key presses.
/// </summary>
public sealed class LockKeysEffect : ILightingEffect
{
    public string Id => "lock-keys";
    public string Name => "Lock keys";
    public string Description => "Lights Caps, Num and Scroll Lock while they are on. Use it as a layer (blend max) over another effect.";
    public EffectCategory Category => EffectCategory.Keyboard;
    public EffectInputs Inputs => EffectInputs.LockState;
    public EffectSpace Space => EffectSpace.Canvas;
    public bool IsStill => true;
    public IReadOnlyList<EffectParam> Params => EffectParams.For(this, direction: false, "Caps Lock, Num Lock, Scroll Lock colours");

    /// <summary>A strip has no keys: nothing to light.</summary>
    public void Render(in EffectFrame frame, Span<Rgb> leds) => leds.Fill(Rgb.Black);

    public void Render(in EffectFrame frame, ReadOnlySpan<LedPoint> points, Span<Rgb> leds)
    {
        if (points.Length != leds.Length) { Render(frame, leds); return; }
        var f = frame;
        for (int i = 0; i < leds.Length; i++)
        {
            var which = Which(points[i].Key);
            leds[i] = which != LockKeys.None && (f.LockState & which) != 0
                ? f.Palette[Slot(which) % f.Palette.Count].Scale(f.Brightness)
                : Rgb.Black;
        }
    }

    /// <summary>The lock a key name belongs to, or none.</summary>
    public static LockKeys Which(string? key) => key switch
    {
        "caps" or "capslock" => LockKeys.CapsLock,
        "numlock" => LockKeys.NumLock,
        "scrlk" or "scrolllock" => LockKeys.ScrollLock,
        _ => LockKeys.None,
    };

    static int Slot(LockKeys which) => which switch { LockKeys.CapsLock => 0, LockKeys.NumLock => 1, _ => 2 };
}
