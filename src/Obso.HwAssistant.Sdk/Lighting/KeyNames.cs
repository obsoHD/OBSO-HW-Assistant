namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>
/// Windows virtual-key codes to the key names used in layout files (<c>devices/layouts/*.json</c>).
/// Used by key calibration: the app turns a key press in its calibration window into a virtual key
/// (and whether Windows flagged it as an "extended" key, which tells the numpad's Enter and, with Num
/// Lock off, its navigation keys apart from the main block) and looks the name up here. Plain data:
/// nothing here reads the keyboard.
/// </summary>
public static class KeyNames
{
    /// <summary>Keys Windows never reports (they are handled inside the keyboard), so calibration needs them clicked on the picture.</summary>
    public static IReadOnlySet<string> NotReportedByWindows { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "m1", "m2", "m3", "m4", "m5", "fn", "logo",
    };

    // (virtual key, extended) → name. Extended matters only where the same virtual key comes from two keys.
    static readonly Dictionary<(int Vk, bool Extended), string> Table = Build();

    static Dictionary<(int, bool), string> Build()
    {
        var t = new Dictionary<(int, bool), string>();
        void Both(int vk, string name) { t[(vk, false)] = name; t[(vk, true)] = name; }

        Both(0x1B, "esc");
        for (int i = 1; i <= 12; i++) Both(0x70 + i - 1, $"f{i}");                 // VK_F1..VK_F12
        for (int i = 13; i <= 24; i++) Both(0x70 + i - 1, $"f{i}");                // VK_F13..VK_F24 (some boards map macro keys here)
        Both(0x2C, "prtsc");                                                       // VK_SNAPSHOT
        Both(0x91, "scrlk");                                                       // VK_SCROLL
        Both(0x13, "pause");                                                       // VK_PAUSE
        Both(0x03, "pause");                                                       // VK_CANCEL (Ctrl+Pause)

        Both(0xC0, "grave");                                                       // VK_OEM_3
        for (int i = 0; i <= 9; i++) Both(0x30 + i, i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Both(0xBD, "minus");                                                       // VK_OEM_MINUS
        Both(0xBB, "equals");                                                      // VK_OEM_PLUS
        Both(0x08, "backspace");
        Both(0x09, "tab");
        for (char c = 'A'; c <= 'Z'; c++) Both(c, char.ToLowerInvariant(c).ToString());
        Both(0xDB, "lbracket");                                                    // VK_OEM_4
        Both(0xDD, "rbracket");                                                    // VK_OEM_6
        Both(0xDC, "backslash");                                                   // VK_OEM_5
        Both(0x14, "caps");                                                        // VK_CAPITAL
        Both(0xBA, "semicolon");                                                   // VK_OEM_1
        Both(0xDE, "quote");                                                       // VK_OEM_7
        t[(0x0D, false)] = "enter";                                                // VK_RETURN
        t[(0x0D, true)] = "num-enter";
        Both(0xA0, "lshift");
        Both(0xA1, "rshift");
        Both(0xBC, "comma");                                                       // VK_OEM_COMMA
        Both(0xBE, "period");                                                      // VK_OEM_PERIOD
        Both(0xBF, "slash");                                                       // VK_OEM_2
        Both(0xE2, "iso-backslash");                                               // VK_OEM_102 (ISO boards)
        Both(0xA2, "lctrl");
        Both(0xA3, "rctrl");
        Both(0x5B, "lwin");
        Both(0x5C, "rwin");
        Both(0xA4, "lalt");
        Both(0xA5, "ralt");
        Both(0x20, "space");
        Both(0x5D, "menu");                                                        // VK_APPS

        // Navigation block (extended); the same virtual keys without the flag come from the numpad with Num Lock off
        (int Vk, string Nav, string Num)[] nav =
        [
            (0x2D, "ins", "num0"), (0x24, "home", "num7"), (0x21, "pgup", "num9"),
            (0x2E, "del", "num-dot"), (0x23, "end", "num1"), (0x22, "pgdn", "num3"),
            (0x26, "up", "num8"), (0x25, "left", "num4"), (0x28, "down", "num2"), (0x27, "right", "num6"),
        ];
        foreach (var (vk, navName, numName) in nav) { t[(vk, true)] = navName; t[(vk, false)] = numName; }
        Both(0x0C, "num5");                                                        // VK_CLEAR (numpad 5, Num Lock off)

        // Numpad with Num Lock on
        Both(0x90, "numlock");
        for (int i = 0; i <= 9; i++) Both(0x60 + i, $"num{i}");                   // VK_NUMPAD0..9
        Both(0x6F, "num-slash");                                                   // VK_DIVIDE
        Both(0x6A, "num-star");                                                    // VK_MULTIPLY
        Both(0x6D, "num-minus");                                                   // VK_SUBTRACT
        Both(0x6B, "num-plus");                                                    // VK_ADD
        Both(0x6E, "num-dot");                                                     // VK_DECIMAL

        // Media keys (not in the built-in BlackWidow drawing; recorded keys get a place beside the board)
        Both(0xAD, "mute");
        Both(0xAE, "volume-down");
        Both(0xAF, "volume-up");
        Both(0xB0, "media-next");
        Both(0xB1, "media-prev");
        Both(0xB2, "media-stop");
        Both(0xB3, "media-play");
        return t;
    }

    /// <summary>
    /// The layout key name for a virtual key, or null if it has none. <paramref name="extended"/> is
    /// Windows' extended-key flag (bit 24 of the key message's lParam).
    /// </summary>
    public static string? FromVirtualKey(int virtualKey, bool extended) =>
        Table.TryGetValue((virtualKey, extended), out var name) ? name : null;

    /// <summary>Every name the table can produce.</summary>
    public static IReadOnlySet<string> All { get; } = Table.Values.ToHashSet(StringComparer.Ordinal);
}
