using System.Windows.Threading;
using Obso.HwAssistant.Sdk.IO;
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
    /// <summary>Taking devices over from other RGB software, and handing them back.</summary>
    public RgbTakeover Takeover { get; }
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
    /// <summary>A newer release than this build was found (opt-in update check). Raised once per version.</summary>
    public event Action<Version>? UpdateFound;

    /// <summary>A newer release, if the (opt-in) update check found one.</summary>
    public Version? UpdateAvailable { get; private set; }
    /// <summary>Why the last update check failed, or null.</summary>
    public string? UpdateCheckError { get; private set; }
    public bool CheckingForUpdates { get; private set; }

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
        Takeover = new RgbTakeover(this);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(SampleSeconds) };
        _timer.Tick += async (_, _) => await TickAsync();
    }

    public async Task StartAsync()
    {
        foreach (var m in Modules)
            if (IsEnabled(m)) Start(m);
        Hotkeys.Apply();
        ModulesChanged?.Invoke(); // the window and tray may already exist: let them pick up the modules
        if (UpdateCheck.ParseTag(Settings.Updates.LatestVersion) is { } known && UpdateCheck.IsNewer(known, UpdateCheck.Current))
            UpdateAvailable = known; // found by an earlier run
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
        if (m == Lighting && !on && Settings.Lighting.HandBackWhenOff && Takeover.Active.Count > 0)
            _ = HandBackAfterLightingOffAsync();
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

    async Task HandBackAfterLightingOffAsync()
    {
        var errors = await Takeover.HandBackAllAsync();
        Notify(errors.Count == 0 ? "Lighting is off: your other RGB software has its devices back."
            : $"Lighting is off, but not everything could be handed back: {errors[0]}");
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
        _ = CheckForUpdatesAsync(); // returns at once unless it's on and a day has passed
    }

    /// <summary>
    /// Asks GitHub for the latest release, if the user turned the check on and the last one was over a
    /// day ago (or <paramref name="now"/> is set: "Check now"). Never throws; never downloads anything.
    /// </summary>
    public async Task CheckForUpdatesAsync(bool now = false)
    {
        var u = Settings.Updates;
        if (!u.CheckForUpdates || CheckingForUpdates) return;
        var since = DateTime.UtcNow - (u.LastCheckUtc ?? DateTime.MinValue);
        if (!now && since >= TimeSpan.Zero && since < UpdateCheck.Interval) return;
        CheckingForUpdates = true;
        try
        {
            u.LastCheckUtc = DateTime.UtcNow; // counts even if it fails: at most one try a day
            Changed?.Invoke();
            var latest = await UpdateCheck.FetchLatestAsync();
            UpdateCheckError = null;
            if (latest is null) return;
            var text = latest.ToString(3);
            u.LatestVersion = text;
            UpdateAvailable = UpdateCheck.IsNewer(latest, UpdateCheck.Current) ? latest : null;
            if (UpdateAvailable is not null && u.NotifiedVersion != text)
            {
                u.NotifiedVersion = text;
                UpdateFound?.Invoke(latest);
            }
        }
        catch (Exception e) // network, HTTP, JSON: the check is best effort and must never take the app down
        {
            UpdateCheckError = e is TaskCanceledException ? "Couldn't reach GitHub (timed out)." : $"Couldn't check: {e.Message}";
        }
        finally
        {
            CheckingForUpdates = false;
            SaveSoon();
            Changed?.Invoke();
        }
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

    /// <summary>Saves the settings now (cancelling a pending save). Throws if it can't: for records that must be on disk before acting.</summary>
    public void SaveSettingsNow()
    {
        _saveDebounce?.Stop();
        Settings.Save();
    }

    void SaveSettings()
    {
        try { Settings.Save(); }
        catch (SafeFileException e) when (e.Problem is SafeFileProblem.RootUntrusted or SafeFileProblem.RootIsLink)
        {
            Notify($"Couldn't save settings: the settings folder is redirected to a location OBSO can't trust: {e.ActualPath ?? AppSettings.Root}. See README → Troubleshooting.");
        }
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
        Takeover.Dispose();
    }
}
