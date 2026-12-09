namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>What the calibration window should do with one key event.</summary>
public enum CaptureAction
{
    /// <summary>Nothing (yet): e.g. a Ctrl or Shift held down, a repeat, or a key-up.</summary>
    None,
    /// <summary>Record <see cref="CaptureStep.VirtualKey"/> for the lit cell.</summary>
    Record,
    /// <summary>Ctrl+Shift+P: pause or resume key capture.</summary>
    TogglePause,
    /// <summary>Esc: ask whether to stop calibrating.</summary>
    Cancel,
}

/// <param name="Action">What to do.</param>
/// <param name="VirtualKey">For <see cref="CaptureAction.Record"/>: the key's Windows virtual-key code.</param>
/// <param name="Extended">For a key recorded on release: its extended flag; null = read it from the key message.</param>
/// <param name="Handled">Mark the event handled (true while capturing, so nothing else acts on the key).</param>
public readonly record struct CaptureStep(CaptureAction Action, int VirtualKey = 0, bool? Extended = null, bool Handled = true);

/// <summary>
/// Key-capture rules of the calibration window, as virtual-key codes so they can be tested without WPF.
/// Ctrl and Shift are recorded on release, and only if nothing else happened while they were held (no
/// other key, no click on the picture): then AltGr (a made-up Left Ctrl plus Right Alt), Ctrl+Shift+P
/// and Shift+Print Screen never record the modifier. Print Screen is recorded when released, since
/// Windows usually reports only that. While paused, keys are left to the window (Tab, Space, Enter on
/// the buttons) except Esc and Ctrl+Shift+P. Use from one thread.
/// </summary>
public sealed class KeyCapture
{
    public const int VkEscape = 0x1B;
    public const int VkSnapshot = 0x2C;
    public const int VkP = 0x50;
    const int VkLShift = 0xA0, VkRShift = 0xA1, VkLCtrl = 0xA2, VkRCtrl = 0xA3;

    readonly HashSet<int> _pending = [];
    bool _snapshotDown;
    bool _paused;

    /// <summary>True while key capture is paused.</summary>
    public bool Paused
    {
        get => _paused;
        set { _paused = value; Reset(); }
    }

    /// <summary>Ctrl or Shift waiting for their release, for tests.</summary>
    public int PendingModifiers => _pending.Count;

    static bool IsDeferredModifier(int vk) => vk is VkLShift or VkRShift or VkLCtrl or VkRCtrl;

    /// <summary>Forgets held modifiers, e.g. after a click on the picture recorded a key.</summary>
    public void Reset()
    {
        _pending.Clear();
        _snapshotDown = false;
    }

    /// <param name="vk">Virtual-key code (left/right Ctrl and Shift as 0xA0..0xA3).</param>
    /// <param name="repeat">Auto-repeat of a held key.</param>
    /// <param name="ctrlAndShiftHeld">Ctrl and Shift (only) are held: for the Ctrl+Shift+P shortcut.</param>
    public CaptureStep KeyDown(int vk, bool repeat, bool ctrlAndShiftHeld)
    {
        if (vk == VkP && ctrlAndShiftHeld)
        {
            Reset();
            return new CaptureStep(repeat ? CaptureAction.None : CaptureAction.TogglePause);
        }
        if (vk == VkEscape)
        {
            Reset();
            return new CaptureStep(repeat ? CaptureAction.None : CaptureAction.Cancel);
        }
        if (_paused) return new CaptureStep(CaptureAction.None, Handled: false);
        if (repeat) return new CaptureStep(CaptureAction.None);
        if (IsDeferredModifier(vk))
        {
            _pending.Add(vk);
            return new CaptureStep(CaptureAction.None);
        }
        _pending.Clear(); // they were held as modifiers (or AltGr's made-up Ctrl): not recorded
        if (vk == VkSnapshot) _snapshotDown = true;
        return new CaptureStep(CaptureAction.Record, vk);
    }

    public CaptureStep KeyUp(int vk)
    {
        if (_paused) return new CaptureStep(CaptureAction.None, Handled: false);
        if (IsDeferredModifier(vk))
        {
            if (!_pending.Remove(vk)) return new CaptureStep(CaptureAction.None);
            _pending.Clear();
            return new CaptureStep(CaptureAction.Record, vk, Extended: vk == VkRCtrl);
        }
        if (vk == VkSnapshot)
        {
            bool wasDown = _snapshotDown;
            Reset(); // Shift+Print Screen: Shift was a modifier
            return wasDown ? new CaptureStep(CaptureAction.None) : new CaptureStep(CaptureAction.Record, vk, Extended: false);
        }
        return new CaptureStep(CaptureAction.None);
    }
}
