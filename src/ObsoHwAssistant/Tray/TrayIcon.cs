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
    readonly ToolStripMenuItem _cpu, _gpu, _fans, _auto, _discord;
    readonly ToolStripMenuItem[] _modeItems = new ToolStripMenuItem[3];
    readonly System.Windows.Forms.Timer _clickTimer = new() { Interval = SystemInformation.DoubleClickTime };
    readonly Action _openWindow;
    IntPtr _hicon;

    public TrayIcon(AppController app, Action openWindow)
    {
        _app = app;
        _openWindow = openWindow;

        _menu.Renderer = new DarkMenuRenderer();
        _menu.ShowImageMargin = true;
        var open = new ToolStripMenuItem("Open OBSO HW Assistant", null, (_, _) => _openWindow()) { Font = new Font(_menu.Font, System.Drawing.FontStyle.Bold) };
        _menu.Items.Add(open);
        _menu.Items.Add(new ToolStripSeparator());
        _cpu = Info(); _gpu = Info(); _fans = Info();
        _menu.Items.AddRange([_cpu, _gpu, _fans, new ToolStripSeparator()]);
        foreach (var m in PowerModes.All)
        {
            var kind = m.Kind;
            var item = new ToolStripMenuItem($"{m.Name} mode", IconArt.Render(16, kind, null), (_, _) => _app.SetMode(kind)) { ToolTipText = m.Description };
            _modeItems[(int)kind] = item;
            _menu.Items.Add(item);
        }
        _menu.Items.Add(new ToolStripSeparator());
        _auto = new ToolStripMenuItem("Auto Power mode for games", null, (_, _) =>
        {
            _app.Settings.AutoGamePower = !_app.Settings.AutoGamePower;
            _app.SettingsEdited(affectsGames: true);
        });
        _menu.Items.Add(_auto);
        _discord = new ToolStripMenuItem("Discord status");
        _discord.DropDown.Renderer = _menu.Renderer;
        _discord.DropDownOpening += (_, _) => BuildDiscordMenu();
        _discord.DropDownItems.Add("…"); // placeholder so the arrow shows
        _menu.Items.Add(_discord);
        _menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => System.Windows.Application.Current.Shutdown()));

        _icon.ContextMenuStrip = _menu;
        _clickTimer.Tick += (_, _) => { _clickTimer.Stop(); _app.CycleMode(); };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) { _clickTimer.Stop(); _clickTimer.Start(); } };
        _icon.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) { _clickTimer.Stop(); _openWindow(); } };

        _app.Changed += Refresh;
        _app.Notice += msg => _icon.ShowBalloonTip(1500, "OBSO HW Assistant", msg, ToolTipIcon.None);
        Refresh();
        _icon.Visible = true;
    }

    static ToolStripMenuItem Info() => new("–") { Enabled = false };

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
            _discord.DropDownItems.Add(new ToolStripMenuItem(st.Title, null, (_, _) => _app.SetDiscordStatus(id)) { Checked = d.ActiveId == id });
        }
        _discord.DropDownItems.Add(new ToolStripSeparator());
        _discord.DropDownItems.Add(new ToolStripMenuItem("Show nothing", null, (_, _) => _app.SetDiscordStatus(null)) { Checked = d.ActiveId == null });
    }

    void Refresh()
    {
        var s = _app.Last;
        var mode = _app.Mode;
        for (int i = 0; i < 3; i++) _modeItems[i].Checked = i == (int)mode;
        _auto.Checked = _app.Settings.AutoGamePower;

        if (s != null)
        {
            _cpu.Text = $"CPU   {s.CpuTemp:0} °C   {s.CpuPower:0} W   {s.CpuLoad:0}% load";
            _gpu.Text = $"GPU   {s.GpuTemp:0} °C   {s.GpuLoad:0}% load";
            _fans.Text = s.Fans.Count > 0 ? $"Fans  {string.Join(" / ", s.Fans.Select(f => f.ToString("0")))} RPM" : "Fans  –";
        }
        else
        {
            _cpu.Text = _app.SensorError != null ? "Sensors unavailable" : "Reading sensors…";
            _gpu.Text = _fans.Text = "–";
        }

        var tip = s != null
            ? $"{PowerModes.NameOf(mode)} · CPU {s.CpuTemp:0}°C {s.CpuPower:0}W · GPU {s.GpuTemp:0}°C"
            : $"OBSO HW Assistant · {PowerModes.NameOf(mode)}";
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
