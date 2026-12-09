using System.Windows.Threading;
using ObsoHwAssistant.Services;

namespace ObsoHwAssistant;

/// <summary>
/// The app's state and main loop: every 3 s it reads sensors (on a worker thread), records history,
/// runs game detection / auto Power, and pushes Discord presence. UI pieces subscribe to Changed.
/// </summary>
public sealed class AppController : IDisposable
{
    public const int SampleSeconds = 3;
    public const int HistoryMax = 30 * 60 / SampleSeconds;

    public AppSettings Settings { get; } = AppSettings.Load();
    public List<Sample?> History { get; } = new(HistoryMax);
    public Sample? Last { get; private set; }
    public CpuModeKind Mode { get; private set; }
    public GameInfo? Game { get; private set; }
    public DateTime? GameStartedUtc { get; private set; }
    public bool ManualDuringGame { get; private set; }
    public DiscordPresence Discord { get; } = new();
    public GameDetector Games { get; } = new();
    public string? SensorError => _sensors.Error;

    /// <summary>Raised on the UI thread after every sample and on any state change.</summary>
    public event Action? Changed;
    /// <summary>Short user-facing notices (mode switched, game started…), for tray balloons.</summary>
    public event Action<string>? Notice;

    readonly Sensors _sensors = new();
    readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    readonly DispatcherTimer _timer;
    CpuModeKind? _modeBeforeGame;
    bool _busy;

    public AppController()
    {
        Mode = PowerModes.Get();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(SampleSeconds) };
        _timer.Tick += async (_, _) => await TickAsync();
    }

    public async Task StartAsync()
    {
        await Task.Run(() => { _sensors.Open(); Games.RefreshRoots(); });
        await TickAsync();
        _timer.Start();
    }

    async Task TickAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var autoPower = Settings.AutoGamePower;
            // Detection also feeds the Discord "Playing <game>" status
            var detect = autoPower || (Settings.Discord.Enabled && Settings.Discord.ShowGames);
            var extra = Settings.ExtraGames.ToList();
            var ignore = Settings.IgnoreGames.ToList();
            var (sample, game) = await Task.Run(() =>
            {
                var s = _sensors.Read();
                var g = detect ? Games.FindRunningGame(extra, ignore) : null;
                return (s, g);
            });

            Last = sample;
            History.Add(sample);
            if (History.Count > HistoryMax) History.RemoveRange(0, History.Count - HistoryMax);
            Mode = PowerModes.Get(); // pick up changes made outside the app
            UpdateGame(game, autoPower);
            PushDiscord();
            Changed?.Invoke();
        }
        finally { _busy = false; }
    }

    void UpdateGame(GameInfo? game, bool autoPower)
    {
        if (game != null && Game == null)
        {
            Game = game;
            GameStartedUtc = DateTime.UtcNow;
            ManualDuringGame = false;
            _modeBeforeGame = null;
            if (autoPower)
            {
                _modeBeforeGame = Mode;
                if (Mode != CpuModeKind.Power)
                {
                    Apply(CpuModeKind.Power);
                    Notice?.Invoke($"{game.Name} started — Power mode on");
                }
            }
        }
        else if (game == null && Game != null)
        {
            var name = Game.Name;
            var restore = _modeBeforeGame;
            var manual = ManualDuringGame;
            Game = null; GameStartedUtc = null; _modeBeforeGame = null; ManualDuringGame = false;
            // Only restore if the user didn't pick a mode themselves while playing
            if (!manual && restore is { } r && r != Mode)
            {
                Apply(r);
                Notice?.Invoke($"{name} closed — back to {PowerModes.NameOf(r)} mode");
            }
        }
        else if (game != null && game != Game) Game = game;
    }
    /// <summary>Mode chosen by the user (tray, menu, window).</summary>
    public void SetMode(CpuModeKind kind)
    {
        if (Game != null) ManualDuringGame = true;
        Apply(kind);
        Notice?.Invoke($"{PowerModes.NameOf(kind)} mode on");
        Changed?.Invoke();
    }

    public void CycleMode() => SetMode((CpuModeKind)(((int)Mode + 1) % 3));

    void Apply(CpuModeKind kind)
    {
        PowerModes.Set(kind);
        Mode = kind;
    }

    public void PushDiscord()
    {
        try { Discord.Apply(Settings.Discord, Game, GameStartedUtc); } catch { }
    }

    /// <summary>Make a saved status live (or null to show nothing).</summary>
    public void SetDiscordStatus(string? id)
    {
        Settings.Discord.ActiveId = id;
        SettingsEdited();
    }

    DispatcherTimer? _saveDebounce;
    /// <summary>Call after editing Settings; saves (debounced) and re-applies presence.</summary>
    public void SettingsEdited(bool affectsGames = false)
    {
        if (affectsGames && !Settings.AutoGamePower) _modeBeforeGame = null;
        _saveDebounce ??= new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Background, (_, _) =>
        {
            _saveDebounce!.Stop();
            Settings.Save();
            PushDiscord();
        }, _ui);
        _saveDebounce.Stop();
        _saveDebounce.Start();
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _timer.Stop();
        if (_saveDebounce?.IsEnabled == true) Settings.Save();
        Discord.Dispose();
        _sensors.Dispose();
    }
}
