using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ObsoHwAssistant.Services;

namespace ObsoHwAssistant.Tray;

/// <summary>
/// Notification-area icon. Click = cycle mode, double-click = open window, right-click = menu.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    readonly AppController _app;
    readonly NotifyIcon _icon = new();
    readonly ContextMenuStrip _menu = new();
    readonly ToolStripMenuItem _cpu, _gpu, _fans, _auto, _discord, _lighting, _update;
    readonly ToolStripSeparator _sensorSep, _modeSep;
    readonly ToolStripMenuItem[] _modeItems = new ToolStripMenuItem[3];
    readonly System.Windows.Forms.Timer _clickTimer = new() { Interval = SystemInformation.DoubleClickTime };
    readonly Action _openWindow;
    readonly Action<string> _openPage;
    IntPtr _hicon;

    public TrayIcon(AppController app, Action openWindow, Action<string> openPage)
    {
        _app = app;
        _openWindow = openWindow;
        _openPage = openPage;

        _menu.Renderer = new DarkMenuRenderer();
        _menu.ShowImageMargin = true;
        var open = new ToolStripMenuItem("Open OBSO HW Assistant", null, (_, _) => _openWindow()) { Font = new Font(_menu.Font, System.Drawing.FontStyle.Bold) };
        _menu.Items.Add(open);
        _update = new ToolStripMenuItem("Update available", null, (_, _) => OpenReleasePage()) { Visible = false, ToolTipText = "Opens the release page in your browser" };
        _menu.Items.Add(_update);
        _menu.Items.Add(new ToolStripSeparator());
        _cpu = Info(); _gpu = Info(); _fans = Info();
        _sensorSep = new ToolStripSeparator();
        _menu.Items.AddRange([_cpu, _gpu, _fans, _sensorSep]);
        foreach (var m in PowerModes.All)
        {
            var kind = m.Kind;
            var item = new ToolStripMenuItem($"{m.Name} mode", IconArt.Render(16, kind, null), (_, _) => _app.Cpu.SetMode(kind)) { ToolTipText = m.Description };
            _modeItems[(int)kind] = item;
            _menu.Items.Add(item);
        }
        _modeSep = new ToolStripSeparator();
        _menu.Items.Add(_modeSep);
        _auto = new ToolStripMenuItem("Auto Power mode for games", null, (_, _) =>
        {
            _app.Settings.AutoGamePower = !_app.Settings.AutoGamePower;
            _app.SettingsEdited(affectsGames: true);
        });
        _menu.Items.Add(_auto);
        // Built when opened, so it costs nothing until used
        _lighting = new ToolStripMenuItem("Lighting");
        _lighting.DropDown.Renderer = _menu.Renderer;
        _lighting.DropDownOpening += (_, _) => BuildLightingMenu();
        _lighting.DropDownItems.Add("…"); // placeholder so the arrow shows
        _menu.Items.Add(_lighting);
        _discord = new ToolStripMenuItem("Discord status");
        _discord.DropDown.Renderer = _menu.Renderer;
        _discord.DropDownOpening += (_, _) => BuildDiscordMenu();
        _discord.DropDownItems.Add("…"); // placeholder so the arrow shows
        _menu.Items.Add(_discord);
        _menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => System.Windows.Application.Current.Shutdown()));

        _icon.ContextMenuStrip = _menu;
        // Single click cycles the CPU mode; without CPU control it just opens the window
        _clickTimer.Tick += (_, _) => { _clickTimer.Stop(); if (_app.Cpu.IsRunning) _app.Cpu.CycleMode(); else _openWindow(); };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) { _clickTimer.Stop(); _clickTimer.Start(); } };
        _icon.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) { _clickTimer.Stop(); _openWindow(); } };

        _app.Changed += Refresh;
        _app.ModulesChanged += Refresh;
        _app.Notice += msg => { _balloonIsUpdate = false; _icon.ShowBalloonTip(1500, "OBSO HW Assistant", msg, ToolTipIcon.None); };
        _app.UpdateFound += v =>
        {
            _balloonIsUpdate = true;
            _icon.ShowBalloonTip(5000, "OBSO HW Assistant", $"Version {v.ToString(3)} is available. Click to open the release page.", ToolTipIcon.Info);
        };
        _icon.BalloonTipClicked += (_, _) => { if (_balloonIsUpdate) OpenReleasePage(); };
        _icon.BalloonTipClosed += (_, _) => _balloonIsUpdate = false;
        Refresh();
        _icon.Visible = true;
    }

    static ToolStripMenuItem Info() => new("–") { Enabled = false };

    bool _balloonIsUpdate;

    /// <summary>Opens the fixed GitHub release page. Nothing is downloaded or run by the app.</summary>
    static void OpenReleasePage()
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(UpdateCheck.ReleasePageUrl) { UseShellExecute = true }); }
        catch { /* no browser: the Settings page shows the address */ }
    }

    void BuildLightingMenu()
    {
        var l = _app.Lighting;
        _lighting.DropDownItems.Clear();
        _lighting.DropDownItems.Add(new ToolStripMenuItem("Lights on", null, (_, _) => l.SetLightsOn(true)) { Checked = l.LightsOn });
        _lighting.DropDownItems.Add(new ToolStripMenuItem("Lights off", null, (_, _) => l.SetLightsOn(false)) { Checked = !l.LightsOn });
        _lighting.DropDownItems.Add(new ToolStripSeparator());
        var activeId = l.EffectiveTheme?.Id; // what the lights show, a game's theme included
        foreach (var t in l.RecentThemes())
        {
            var id = t.Id;
            _lighting.DropDownItems.Add(new ToolStripMenuItem(t.Name.Replace("&", "&&", StringComparison.Ordinal), null, (_, _) =>
            {
                l.SetActive(id);
                if (!l.LightsOn) l.SetLightsOn(true); // picking a theme means "show me it"
            }) { Checked = id == activeId });
        }
        _lighting.DropDownItems.Add(new ToolStripSeparator());
        _lighting.DropDownItems.Add(new ToolStripMenuItem("More themes…", null, (_, _) => _openPage(Modules.Lighting.LightingModule.ModuleId)));
    }

    void BuildDiscordMenu()
    {
        var d = _app.Settings.Discord;
        _discord.DropDownItems.Clear();
        if (!d.Enabled)
        {
            _discord.DropDownItems.Add(new ToolStripMenuItem("Discord status is off — turn it on in the app") { Enabled = false });
            return;
        }
        foreach (var st in d.Statuses)
        {
            var id = st.Id;
            _discord.DropDownItems.Add(new ToolStripMenuItem(st.Title, null, (_, _) => _app.Discord.SetStatus(id)) { Checked = d.ActiveId == id });
        }
        _discord.DropDownItems.Add(new ToolStripSeparator());
        _discord.DropDownItems.Add(new ToolStripMenuItem("Show nothing", null, (_, _) => _app.Discord.SetStatus(null)) { Checked = d.ActiveId == null });
    }

    void Refresh()
    {
        bool mon = _app.Monitoring.IsRunning, cpuOn = _app.Cpu.IsRunning;
        var s = mon ? _app.Monitoring.Last : null;
        CpuModeKind? mode = cpuOn ? _app.Cpu.Mode : null;

        // Only show what the enabled features provide
        _cpu.Visible = _gpu.Visible = _fans.Visible = _sensorSep.Visible = mon;
        foreach (var item in _modeItems) item.Visible = cpuOn;
        _modeSep.Visible = cpuOn || _app.Discord.IsRunning;
        _auto.Visible = cpuOn;
        _discord.Visible = _app.Discord.IsRunning;
        _lighting.Visible = _app.Lighting.IsRunning;
        _update.Visible = _app.UpdateAvailable is not null;
        if (_app.UpdateAvailable is { } upd) _update.Text = $"Update available: {upd.ToString(3)}…";

        for (int i = 0; i < 3; i++) _modeItems[i].Checked = i == (int?)mode;
        _auto.Checked = _app.Settings.AutoGamePower;

        if (s != null)
        {
            _cpu.Text = $"CPU   {s.CpuTemp:0} °C   {s.CpuPower:0} W   {s.CpuLoad:0}% load";
            _gpu.Text = $"GPU   {s.GpuTemp:0} °C   {s.GpuLoad:0}% load";
            _fans.Text = s.Fans.Count > 0 ? $"Fans  {string.Join(" / ", s.Fans.Select(f => f.ToString("0")))} RPM" : "Fans  –";
        }
        else
        {
            _cpu.Text = _app.Monitoring.SensorError != null ? "Sensors unavailable" : "Reading sensors…";
            _gpu.Text = _fans.Text = "–";
        }

        var modeName = mode is { } mk ? PowerModes.NameOf(mk) : null;
        var parts = new List<string>();
        if (modeName != null) parts.Add(modeName);
        if (s != null) parts.Add($"CPU {s.CpuTemp:0}°C {s.CpuPower:0}W · GPU {s.GpuTemp:0}°C");
        var tip = parts.Count > 0 ? string.Join(" · ", parts) : "OBSO HW Assistant";
        if (_app.Game != null) tip = $"{_app.Game.Name} · {tip}";
        _icon.Text = tip.Length > 127 ? tip[..127] : tip;

        int size = SystemInformation.SmallIconSize.Width;
        using var bmp = IconArt.Render(size, mode, s?.CpuTemp);
        var h = bmp.GetHicon();
        var old = _icon.Icon;
        _icon.Icon = Icon.FromHandle(h);
        old?.Dispose();
        if (_hicon != IntPtr.Zero) DestroyIcon(_hicon);
        _hicon = h;
    }

    public void Dispose()
    {
        _app.Changed -= Refresh;
        _app.ModulesChanged -= Refresh;
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        if (_hicon != IntPtr.Zero) DestroyIcon(_hicon);
    }

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

    sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColors()) { RoundedEdges = false; }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Color.White : Color.FromArgb(195, 194, 183);
            base.OnRenderItemText(e);
        }
        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            // Draw a mode-coloured dot instead of the default check box
            var r = e.ImageRectangle;
            using var b = new SolidBrush(Color.FromArgb(64, 214, 140));
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.FillEllipse(b, r.X + r.Width / 2 - 4, r.Y + r.Height / 2 - 4, 8, 8);
        }
    }

    sealed class DarkColors : ProfessionalColorTable
    {
        static readonly Color Bg = Color.FromArgb(36, 36, 35), Hover = Color.FromArgb(52, 52, 50), Line = Color.FromArgb(56, 56, 53);
        public override Color ToolStripDropDownBackground => Bg;
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
        public override Color MenuBorder => Line;
        public override Color MenuItemBorder => Hover;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color SeparatorDark => Line;
        public override Color SeparatorLight => Line;
        public override Color CheckBackground => Bg;
        public override Color CheckSelectedBackground => Hover;
        public override Color CheckPressedBackground => Hover;
    }
}
