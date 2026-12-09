using System.Windows.Threading;
using ObsoHwAssistant.Core;
using ObsoHwAssistant.Modules.Cpu;
using ObsoHwAssistant.Modules.Discord;
using ObsoHwAssistant.Modules.Fans;
using ObsoHwAssistant.Modules.Lighting;
using ObsoHwAssistant.Modules.Monitoring;
using ObsoHwAssistant.Services;

namespace ObsoHwAssistant;

/// <summary>
/// Hosts the feature modules and runs the main loop. Every 3 s each running module collects in the
/// background (sensors, etc.), games are detected if any module needs them, then each module updates
/// on the UI thread and <see cref="Changed"/> fires.
/// </summary>
public sealed class AppController : IDisposable
{
    public const int SampleSeconds = 3;

    public AppSettings Settings { get; } = AppSettings.Load();
    public GameDetector Games { get; } = new();
    /// <summary>The process's one LibreHardwareMonitor instance, shared by Monitors and Fans.</summary>
    public SensorService Sensors { get; } = new();
    /// <summary>Hidden window for display on/off notifications and global hotkeys.</summary>
    public SystemWindow SystemWindow { get; } = new();
    public HotkeyManager Hotkeys { get; }
    public GameInfo? Game { get; private set; }
    public DateTime? GameStartedUtc { get; private set; }

    public MonitoringModule Monitoring { get; }
    public CpuModule Cpu { get; }
    public LightingModule Lighting { get; }
    public FansModule Fans { get; }
    public DiscordModule Discord { get; }
    /// <summary>All modules, in navigation order.</summary>
    public IReadOnlyList<AppModule> Modules { get; }

    /// <summary>Raised on the UI thread after every tick and on any state change.</summary>
    public event Action? Changed;
    /// <summary>A module was switched on or off.</summary>
    public event Action? ModulesChanged;
    /// <summary>Short user-facing notices (mode switched, game started…), for tray balloons.</summary>
    public event Action<string>? Notice;
    public event Action<GameInfo>? GameStarted;
    public event Action<GameInfo>? GameEnded;

    readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    readonly DispatcherTimer _timer;
    bool _busy;

    public AppController()
    {
        Monitoring = new MonitoringModule(this);
        Cpu = new CpuModule(this);
        Lighting = new LightingModule(this);
        Fans = new FansModule(this);
        Discord = new DiscordModule(this);
        // Core first (monitoring, lighting, fans), then the extras
        Modules = [Monitoring, Lighting, Fans, Cpu, Discord];
        Hotkeys = new HotkeyManager(this);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(SampleSeconds) };
        _timer.Tick += async (_, _) => await TickAsync();
    }

    public async Task StartAsync()
    {
        foreach (var m in Modules)
            if (IsEnabled(m)) Start(m);
        Hotkeys.Apply();
        ModulesChanged?.Invoke(); // the window and tray may already exist: let them pick up the modules
        await Task.Run(Games.RefreshRoots);
        await TickAsync();
        _timer.Start();
    }

    public bool IsEnabled(AppModule m) => Settings.Modules.TryGetValue(m.Id, out var on) ? on : m.EnabledByDefault;

    /// <summary>Turns a feature on or off, remembers the choice and updates the UI.</summary>
    public void SetEnabled(AppModule m, bool on)
    {
        Settings.Modules[m.Id] = on;
        if (on) Start(m); else Stop(m);
        Hotkeys.Apply();
        SettingsEdited();
        ModulesChanged?.Invoke();
    }

    void Start(AppModule m)
    {
        try { m.SetRunning(true); }
        catch (Exception e) { Notify($"{m.Name} couldn't start: {e.Message}"); }
    }

    static void Stop(AppModule m)
    {
        try { m.SetRunning(false); } catch { /* best effort on shutdown */ }
    }

    /// <summary>Game detection runs only while a module that uses it is on.</summary>
    bool NeedsGames =>
        (Cpu.IsRunning && Settings.AutoGamePower) ||
        (Discord.IsRunning && Settings.Discord.Enabled && Settings.Discord.ShowGames) ||
        (Lighting.IsRunning && Lighting.WantsGames);

    async Task TickAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var running = Modules.Where(m => m.IsRunning).ToList();
            var detect = NeedsGames;
            var extra = Settings.ExtraGames.ToList();
            var ignore = Settings.IgnoreGames.ToList();
            var game = await Task.Run(() =>
            {
                foreach (var m in running)
                    try { m.CollectInBackground(); } catch { /* one module failing must not stop the others */ }
                return detect ? Games.FindRunningGame(extra, ignore) : null;
            });

            UpdateGame(game);
            foreach (var m in running)
                if (m.IsRunning)
                    try { m.OnTick(); } catch { }
            Changed?.Invoke();
        }
        finally { _busy = false; }
    }

    void UpdateGame(GameInfo? game)
    {
        if (game != null && Game == null)
        {
            Game = game;
            GameStartedUtc = DateTime.UtcNow;
            GameStarted?.Invoke(game);
        }
        else if (game == null && Game != null)
        {
            var ended = Game;
            Game = null;
            GameStartedUtc = null;
            GameEnded?.Invoke(ended);
        }
        else if (game != null && game != Game) Game = game;
    }

    public void Notify(string message) => Notice?.Invoke(message);
    public void RaiseChanged() => Changed?.Invoke();

    DispatcherTimer? _saveDebounce;
    /// <summary>Call after editing Settings; saves (debounced) and re-applies presence.</summary>
    public void SettingsEdited(bool affectsGames = false)
    {
        if (affectsGames && !Settings.AutoGamePower) Cpu.ForgetRestore();
        SaveSoon();
        Changed?.Invoke();
    }

    /// <summary>
    /// Saves the settings a moment from now, without raising <see cref="Changed"/>: for edits that
    /// nothing else displays and that can come in quick bursts (a slider drag, moving the window).
    /// </summary>
    public void SaveSoon()
    {
        _saveDebounce ??= new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Background, (_, _) =>
        {
            _saveDebounce!.Stop();
            SaveSettings();
            Discord.Push();
        }, _ui);
        _saveDebounce.Stop();
        _saveDebounce.Start();
    }

    void SaveSettings()
    {
        try { Settings.Save(); }
        catch (Exception e) { Notify($"Couldn't save settings: {e.Message}"); }
    }

    public void Dispose()
    {
        _timer.Stop();
        if (_saveDebounce?.IsEnabled == true) SaveSettings();
        // Fans first: they go back to BIOS/hub control while the hub and sensors are still open
        Fans.Dispose();
        foreach (var m in Modules) m.Dispose();
        Sensors.Dispose();
        SystemWindow.Dispose();
    }
}
