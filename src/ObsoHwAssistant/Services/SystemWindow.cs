using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace ObsoHwAssistant.Services;

/// <summary>
/// A hidden window that lives as long as the app, for Windows messages that need a window handle:
/// display on/off notifications and global hotkeys. The main window can't own them: it is created when
/// the user opens it and destroyed when they close it, while the app keeps running in the tray.
/// Created and used on the UI thread; its events are raised there too.
/// </summary>
public sealed class SystemWindow : IDisposable
{
    const int WM_POWERBROADCAST = 0x0218, PBT_POWERSETTINGCHANGE = 0x8013, WM_HOTKEY = 0x0312;
    const uint MOD_NOREPEAT = 0x4000;
    /// <summary>GUID_CONSOLE_DISPLAY_STATE: the display of the current session is off, on or dimmed.</summary>
    static readonly Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    readonly HwndSource _source;
    IntPtr _powerNotify;

    /// <summary>False while Windows has turned the display off (dimmed counts as on).</summary>
    public bool ScreenOn { get; private set; } = true;
    /// <summary>The display turned off (false) or back on (true).</summary>
    public event Action<bool>? ScreenChanged;
    /// <summary>A hotkey registered with <see cref="RegisterHotkey"/> was pressed; the argument is its id.</summary>
    public event Action<int>? HotkeyPressed;

    public SystemWindow()
    {
        // WindowStyle 0: never shown. WS_EX_TOOLWINDOW keeps it out of Alt+Tab in any case.
        _source = new HwndSource(new HwndSourceParameters("OBSO HW Assistant events")
        {
            WindowStyle = 0, ExtendedWindowStyle = 0x80, Width = 0, Height = 0,
        });
        _source.AddHook(WndProc);
        // Windows sends the current state straight away, then every change
        var guid = ConsoleDisplayState;
        _powerNotify = RegisterPowerSettingNotification(_source.Handle, ref guid, 0 /* DEVICE_NOTIFY_WINDOW_HANDLE */);
    }

    /// <summary>Registers a system-wide hotkey. Returns false if another program already has it.</summary>
    public bool RegisterHotkey(int id, uint modifiers, uint virtualKey) =>
        RegisterHotKey(_source.Handle, id, modifiers | MOD_NOREPEAT, virtualKey);

    public void UnregisterHotkey(int id) => UnregisterHotKey(_source.Handle, id);

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_POWERBROADCAST && wParam == PBT_POWERSETTINGCHANGE && lParam != IntPtr.Zero)
        {
            var s = Marshal.PtrToStructure<PowerBroadcastSetting>(lParam);
            if (s.PowerSetting == ConsoleDisplayState && s.DataLength >= 4)
            {
                bool on = s.Data != 0; // 0 = off, 1 = on, 2 = dimmed
                if (on != ScreenOn)
                {
                    ScreenOn = on;
                    ScreenChanged?.Invoke(on);
                }
            }
            handled = true;
            return 1;
        }
        if (msg == WM_HOTKEY)
        {
            HotkeyPressed?.Invoke(wParam.ToInt32());
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_powerNotify != IntPtr.Zero) { UnregisterPowerSettingNotification(_powerNotify); _powerNotify = IntPtr.Zero; }
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PowerBroadcastSetting
    {
        public Guid PowerSetting;
        public int DataLength;
        public int Data; // the DWORD that follows; this setting's data is one DWORD
    }

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient, ref Guid powerSetting, int flags);
    [DllImport("user32.dll")] static extern bool UnregisterPowerSettingNotification(IntPtr handle);
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}
