using System.Windows;
using ObsoHwAssistant.Core;
using ObsoHwAssistant.Services;

namespace ObsoHwAssistant.Modules.Cpu;

/// <summary>CPU boost modes (Silent / Quiet / Power) and automatic Power mode while gaming.</summary>
public sealed class CpuModule(AppController app) : AppModule(app)
{
    public const string ModuleId = "cpu";
    public override string Id => ModuleId;
    public override string Name => "CPU control";
    public override string Description => "Silent, Quiet and Power modes through the Windows power plan, and full power while you play.";

    CpuModeKind? _modeBeforeGame;
    CpuPage? _page;

    public CpuModeKind Mode { get; private set; }
    public bool ManualDuringGame { get; private set; }

    protected override void OnStart()
    {
        try { Mode = PowerModes.Get(); } catch { Mode = CpuModeKind.Power; }
        App.GameStarted += OnGameStarted;
        App.GameEnded += OnGameEnded;
    }

    protected override void OnStop()
    {
        App.GameStarted -= OnGameStarted;
        App.GameEnded -= OnGameEnded;
        _modeBeforeGame = null;
        ManualDuringGame = false;
    }

    public override void OnTick() => Mode = PowerModes.Get(); // pick up changes made outside the app

    void OnGameStarted(GameInfo game)
    {
        ManualDuringGame = false;
        _modeBeforeGame = null;
        if (!App.Settings.AutoGamePower) return;
        _modeBeforeGame = Mode;
        if (Mode == CpuModeKind.Power) return;
        Apply(CpuModeKind.Power);
        App.Notify($"{game.Name} started — Power mode on");
    }

    void OnGameEnded(GameInfo game)
    {
        var restore = _modeBeforeGame;
        var manual = ManualDuringGame;
        _modeBeforeGame = null;
        ManualDuringGame = false;
        // Only restore if the user didn't pick a mode themselves while playing
        if (!manual && restore is { } r && r != Mode)
        {
            Apply(r);
            App.Notify($"{game.Name} closed — back to {PowerModes.NameOf(r)} mode");
        }
    }

    /// <summary>Called when auto Power is switched off mid-game: don't restore later.</summary>
    public void ForgetRestore() => _modeBeforeGame = null;

    /// <summary>Mode chosen by the user (tray, menu, window).</summary>
    public void SetMode(CpuModeKind kind)
    {
        if (!IsRunning) return;
        if (App.Game != null) ManualDuringGame = true;
        Apply(kind);
        App.Notify($"{PowerModes.NameOf(kind)} mode on");
        App.RaiseChanged();
    }

    public void CycleMode() => SetMode((CpuModeKind)(((int)Mode + 1) % 3));

    void Apply(CpuModeKind kind)
    {
        try
        {
            PowerModes.Set(kind);
            Mode = kind;
        }
        catch (Exception e) { App.Notify(e.Message); }
    }

    public override FrameworkElement CreatePage() => _page ??= new CpuPage(App);
}
