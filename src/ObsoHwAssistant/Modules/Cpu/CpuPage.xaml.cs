using System.Windows;
using System.Windows.Controls;
using ObsoHwAssistant.Services;

namespace ObsoHwAssistant.Modules.Cpu;

public partial class CpuPage : UserControl
{
    readonly AppController _app;

    public CpuPage(AppController app)
    {
        _app = app;
        InitializeComponent();
        Loaded += (_, _) => { _app.Changed += Refresh; Refresh(); };
        Unloaded += (_, _) => _app.Changed -= Refresh;
    }

    void Refresh()
    {
        var mode = _app.Cpu.Mode;
        ModeSilent.IsChecked = mode == CpuModeKind.Silent;
        ModeQuiet.IsChecked = mode == CpuModeKind.Quiet;
        ModePower.IsChecked = mode == CpuModeKind.Power;
        AutoGame.IsChecked = _app.Settings.AutoGamePower;
        AutoStatus.Text = !_app.Settings.AutoGamePower ? "Auto Power for games: off"
            : _app.Game != null ? $"{_app.Game.Name} running — Power mode{(_app.Cpu.ManualDuringGame ? " (manual override)" : "")}"
            : "Auto Power for games: on · no game running";
    }

    void Mode_Click(object sender, RoutedEventArgs e)
    {
        var kind = sender == ModeSilent ? CpuModeKind.Silent : sender == ModeQuiet ? CpuModeKind.Quiet : CpuModeKind.Power;
        _app.Cpu.SetMode(kind);
    }

    void AutoGame_Click(object sender, RoutedEventArgs e)
    {
        _app.Settings.AutoGamePower = AutoGame.IsChecked == true;
        _app.SettingsEdited(affectsGames: true);
    }
}
