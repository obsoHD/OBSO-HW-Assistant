using System.Windows.Input;

namespace ObsoHwAssistant.Services;

/// <summary>What a global hotkey does. The value is the id passed to RegisterHotKey.</summary>
public enum HotkeyAction { ToggleLights = 1, NextTheme = 2, PreviousTheme = 3 }

/// <summary>One configurable shortcut, e.g. "Ctrl+Alt+L".</summary>
public sealed class HotkeyBinding
{
    public bool Enabled { get; set; }
    public string Keys { get; set; } = "";
}

/// <summary>
/// Global hotkeys. Only the lights toggle is on by default: Ctrl+Alt+Left/Right are used by some
/// editors and graphics tools, so the theme shortcuts are suggested but left off until the user
/// switches them on.
/// </summary>
public sealed class HotkeySettings
{
    public HotkeyBinding ToggleLights { get; set; } = new() { Enabled = true, Keys = "Ctrl+Alt+L" };
    public HotkeyBinding NextTheme { get; set; } = new() { Enabled = false, Keys = "Ctrl+Alt+Right" };
    public HotkeyBinding PreviousTheme { get; set; } = new() { Enabled = false, Keys = "Ctrl+Alt+Left" };

    public HotkeyBinding For(HotkeyAction a) => a switch
    {
        HotkeyAction.NextTheme => NextTheme,
        HotkeyAction.PreviousTheme => PreviousTheme,
        _ => ToggleLights,
    };

    public void FixNulls()
    {
        ToggleLights ??= new() { Enabled = true, Keys = "Ctrl+Alt+L" };
        NextTheme ??= new() { Keys = "Ctrl+Alt+Right" };
        PreviousTheme ??= new() { Keys = "Ctrl+Alt+Left" };
    }
}

/// <summary>
/// Registers the hotkeys in <see cref="HotkeySettings"/> on the app's hidden window while Lighting is
/// on, and runs their actions. A shortcut another program already has is reported in
/// <see cref="Problems"/> (shown in Settings) instead of failing. UI thread only.
/// </summary>
public sealed class HotkeyManager
{
    const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8;

    readonly AppController _app;
    readonly HashSet<int> _registered = [];
    readonly Dictionary<HotkeyAction, string> _problems = [];

    public static IReadOnlyList<HotkeyAction> All { get; } = [HotkeyAction.ToggleLights, HotkeyAction.NextTheme, HotkeyAction.PreviousTheme];

    public HotkeyManager(AppController app)
    {
        _app = app;
        _app.SystemWindow.HotkeyPressed += OnPressed;
    }

    /// <summary>Why a hotkey isn't working, by action, after the last <see cref="Apply"/>.</summary>
    public IReadOnlyDictionary<HotkeyAction, string> Problems => _problems;

    public bool IsActive(HotkeyAction a) => _registered.Contains((int)a);

    public static string NameOf(HotkeyAction a) => a switch
    {
        HotkeyAction.NextTheme => "Next lighting theme",
        HotkeyAction.PreviousTheme => "Previous lighting theme",
        _ => "Lights on/off",
    };

    /// <summary>
    /// Lets go of every hotkey until the next <see cref="Apply"/>, while the user records a new
    /// shortcut: a registered one would never reach the box.
    /// </summary>
    public void Suspend()
    {
        foreach (var id in _registered) _app.SystemWindow.UnregisterHotkey(id);
        _registered.Clear();
    }

    /// <summary>(Re)registers every enabled hotkey. Call after the settings or the Lighting module change.</summary>
    public void Apply()
    {
        foreach (var id in _registered) _app.SystemWindow.UnregisterHotkey(id);
        _registered.Clear();
        _problems.Clear();
        if (!_app.Lighting.IsRunning) return; // every action is a lighting action
        var used = new Dictionary<(uint, uint), HotkeyAction>();
        foreach (var action in All)
        {
            var b = _app.Settings.Hotkeys.For(action);
            if (!b.Enabled) continue;
            if (!TryParse(b.Keys, out var mods, out var vk))
            {
                _problems[action] = "Pick a key together with Ctrl, Alt or Win.";
                continue;
            }
            if (used.TryGetValue((mods, vk), out var other))
            {
                _problems[action] = $"Same shortcut as \"{NameOf(other)}\".";
                continue;
            }
            used[(mods, vk)] = action;
            if (_app.SystemWindow.RegisterHotkey((int)action, mods, vk)) _registered.Add((int)action);
            else _problems[action] = "Another program already uses this shortcut. Pick a different one.";
        }
    }

    void OnPressed(int id)
    {
        if (!_registered.Contains(id) || !_app.Lighting.IsRunning) return;
        var lighting = _app.Lighting;
        switch ((HotkeyAction)id)
        {
            case HotkeyAction.ToggleLights:
                lighting.ToggleLights();
                break;
            case HotkeyAction.NextTheme or HotkeyAction.PreviousTheme:
                lighting.StepTheme(id == (int)HotkeyAction.NextTheme ? 1 : -1);
                if (!lighting.LightsOn) lighting.SetLightsOn(true); // switching theme means "show me it"
                break;
        }
    }

    /// <summary>
    /// Parses "Ctrl+Alt+L" style text. Needs Ctrl, Alt or Win (Shift alone isn't enough: it would steal
    /// a normal key) and one non-modifier key.
    /// </summary>
    public static bool TryParse(string? text, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0; virtualKey = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        Key? key = null;
        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl" or "control": modifiers |= MOD_CONTROL; break;
                case "alt": modifiers |= MOD_ALT; break;
                case "shift": modifiers |= MOD_SHIFT; break;
                case "win" or "windows": modifiers |= MOD_WIN; break;
                default:
                    if (key is not null || char.IsDigit(raw[0]) || !Enum.TryParse<Key>(raw, ignoreCase: true, out var k) || !Enum.IsDefined(k) || IsModifier(k) || k == Key.None) return false;
                    key = k;
                    break;
            }
        }
        if (key is not { } found || (modifiers & (MOD_CONTROL | MOD_ALT | MOD_WIN)) == 0) return false;
        virtualKey = (uint)KeyInterop.VirtualKeyFromKey(found);
        return virtualKey != 0;
    }

    /// <summary>Text for a key press in a shortcut box, e.g. "Ctrl+Alt+L"; null while only modifiers are down.</summary>
    public static string? Format(ModifierKeys mods, Key key)
    {
        if (IsModifier(key) || key == Key.None) return null;
        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(key.ToString());
        return string.Join("+", parts);
    }

    static bool IsModifier(Key k) => k is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System;
}
