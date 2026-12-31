using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Fans;
using Obso.HwAssistant.Sdk.IO;
using Obso.HwAssistant.Sdk.Lighting;

namespace ObsoHwAssistant.Services;

public enum DiscordActivityKind { Playing, Listening, Watching, Competing }

/// <summary>
/// One saved status on the "message board". Discord shows it as
/// "&lt;you&gt; is {Kind} {Headline}" in the member list, e.g. "Listening to a meeting".
/// </summary>
public sealed class DiscordStatus
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DiscordActivityKind Kind { get; set; } = DiscordActivityKind.Playing;
    public string Headline { get; set; } = "";
    public string Message { get; set; } = "";
    public string LargeImageUrl { get; set; } = "";
    public string LargeImageText { get; set; } = "";
    public string SmallImageUrl { get; set; } = "";
    public string SmallImageText { get; set; } = "";
    public bool ShowElapsed { get; set; } = true;
    public string Button1Label { get; set; } = "";
    public string Button1Url { get; set; } = "";
    public string Button2Label { get; set; } = "";
    public string Button2Url { get; set; } = "";

    public static string Verb(DiscordActivityKind k) => k switch
    {
        DiscordActivityKind.Listening => "Listening to",
        DiscordActivityKind.Watching => "Watching",
        DiscordActivityKind.Competing => "Competing in",
        _ => "Playing",
    };

    public string Title => $"{Verb(Kind)} {(string.IsNullOrWhiteSpace(Headline) ? "…" : Headline)}";
}

public sealed class DiscordSettings
{
    public bool Enabled { get; set; }
    public string ApplicationId { get; set; } = "";
    public List<DiscordStatus> Statuses { get; set; } = new();
    /// <summary>The status that's live; null = nothing shown (unless a game is running).</summary>
    public string? ActiveId { get; set; }

    /// <summary>While the game detector sees a game, show "Playing &lt;game&gt;" instead of the active status.</summary>
    public bool ShowGames { get; set; } = true;
    public string GameMessage { get; set; } = "";
    public bool GameArtwork { get; set; } = true;

    public DiscordStatus? Active => Statuses.FirstOrDefault(s => s.Id == ActiveId);

    public void EnsureDefaults()
    {
        if (Statuses.Count > 0) return;
        Statuses.Add(new DiscordStatus { Kind = DiscordActivityKind.Listening, Headline = "a meeting", Message = "Back soon — text me if it's urgent" });
        Statuses.Add(new DiscordStatus { Kind = DiscordActivityKind.Watching, Headline = "a movie", Message = "Do not disturb" });
        Statuses.Add(new DiscordStatus { Kind = DiscordActivityKind.Competing, Headline = "deadlines", Message = "Working, will reply later" });
        ActiveId = Statuses[0].Id;
    }
}

/// <summary>A tile on the dashboard: a sensor and an optional custom label.</summary>
public sealed class MonitorTile
{
    /// <summary>A shortcut key ("cpu.temp") or a LibreHardwareMonitor sensor id ("/amdcpu/0/temperature/2").</summary>
    public string SensorId { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed class MonitoringSettings
{
    public List<MonitorTile> Tiles { get; set; } = DefaultTiles();
    /// <summary>Drive temperatures and health. Off by default: polling SMART can keep hard disks spinning.</summary>
    public bool IncludeDrives { get; set; }

    public static List<MonitorTile> DefaultTiles() =>
    [
        new() { SensorId = "cpu.temp", Label = "CPU temp" },
        new() { SensorId = "cpu.power", Label = "CPU power" },
        new() { SensorId = "cpu.load", Label = "CPU load" },
        new() { SensorId = "gpu.temp", Label = "GPU temp" },
        new() { SensorId = "fan.max", Label = "Fastest fan" },
    ];
}

public sealed class LightingSettings
{
    public string ActiveThemeId { get; set; } = "obso-violet";
    /// <summary>Turn the lights off while Windows is locked (they always go off during sleep).</summary>
    public bool OffWhenLocked { get; set; } = true;
    /// <summary>Turn the lights off while Windows has the screen turned off (power settings or Win+L timeout).</summary>
    public bool OffWhenScreenOff { get; set; } = true;
    /// <summary>Dim to <see cref="DimPercent"/> between <see cref="DimFrom"/> and <see cref="DimUntil"/> every day. Off by default.</summary>
    public bool DimEnabled { get; set; }
    /// <summary>24 h "HH:mm"; the window may run over midnight.</summary>
    public string DimFrom { get; set; } = "23:00";
    public string DimUntil { get; set; } = "07:00";
    /// <summary>Brightness while dimmed, 0..100 %.</summary>
    public int DimPercent { get; set; } = 30;
    /// <summary>Brightness per device, 0..100 %, by device database entry id. Missing = 100 %.</summary>
    public Dictionary<string, int> DeviceBrightness { get; set; } = [];
    /// <summary>
    /// What the user says is plugged into a zone that can't tell by itself, such as an ARGB header, by
    /// "device id/zone name": "cooler", "fans:3", "strip" or "nothing" (<see cref="ConnectedPart"/>).
    /// Missing = work it out. Only for the picture on the Lighting page.
    /// </summary>
    public Dictionary<string, string> Connected { get; set; } = [];
    /// <summary>The user switched the lights off (tray menu or hotkey). Remembered across restarts.</summary>
    public bool LightsOff { get; set; }
    /// <summary>Theme ids, most recently used first, for the tray menu. At most <see cref="MaxRecentThemes"/>.</summary>
    public List<string> RecentThemes { get; set; } = [];
    public const int MaxRecentThemes = 8;
    /// <summary>Effect ids starred in the effect gallery. Repaired on load (<see cref="EffectFavourites.Repair"/>).</summary>
    public List<string> FavouriteEffects { get; set; } = [];
    /// <summary>
    /// Theme to use while a game runs, by the game's exe name (lower case, no ".exe", never a path),
    /// e.g. "eldenring" → "obso-ember". The normal theme comes back when the game closes.
    /// </summary>
    public Dictionary<string, string> GameThemes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// Device database ids the user has switched on. A driver never touches a device until it is in
    /// this list: the user decides when OBSO takes over a device from its own software.
    /// </summary>
    public List<string> EnabledDevices { get; set; } = [];
    /// <summary>
    /// Other RGB software OBSO has taken devices over from: what was stopped, closed or switched off,
    /// with the original start types. Saved before anything changes; handed back from the Lighting
    /// page, Settings, or the uninstaller. Repaired on load (<see cref="Takeovers.Repair"/>): the file is
    /// user-writable and the app is elevated, so only allow-listed names survive.
    /// </summary>
    public List<TakeoverRecord> Takeovers { get; set; } = [];
    /// <summary>While a takeover is active, stop or close again whatever the other program brings back (at most every 30 s per item).</summary>
    public bool KeepOthersOff { get; set; } = true;
    /// <summary>Hand everything back to the other RGB software when the Lighting feature is switched off.</summary>
    public bool HandBackWhenOff { get; set; } = true;
    /// <summary>Animation frame rate, 10..60.</summary>
    public int Fps { get; set; } = 30;
    /// <summary>
    /// Developer override, for hardware testing only: also open devices whose database entry is still
    /// "planned" (driver written, not yet tested on real hardware). Not shown in the UI; set it by hand
    /// in settings.json as <c>"lighting": { "allowUntestedDrivers": true }</c>. Default false.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowUntestedDrivers { get; set; }
}

/// <summary>One point of a custom fan curve.</summary>
public sealed class FanPointSetting
{
    public double Celsius { get; set; }
    public double Duty { get; set; }
}

/// <summary>How one fan is driven. Fans without an entry (or with Controlled off) stay on BIOS/hub control.</summary>
public sealed class FanChannelSettings
{
    /// <summary>"mb:&lt;LibreHardwareMonitor control id&gt;" or "hub:&lt;device id&gt;:&lt;fan index&gt;".</summary>
    public string Id { get; set; } = "";
    /// <summary>The user switched this fan to "OBSO controls". Off by default.</summary>
    public bool Controlled { get; set; }
    /// <summary>Temperature the curve follows: "cpu.temp", "gpu.temp", a motherboard sensor id or a hub probe.</summary>
    public string Source { get; set; } = "cpu.temp";
    public FanPreset Preset { get; set; } = FanPreset.Balanced;
    /// <summary>Points for <see cref="FanPreset.Custom"/>.</summary>
    public List<FanPointSetting> Custom { get; set; } = [];

    /// <summary>"This is a pump": null = guessed from the header name. A pump never runs below 70 %.</summary>
    public bool? IsPump { get; set; }

    /// <summary>
    /// The curve to run: the preset (its pump version for a pump), or the custom points if they make a
    /// valid curve (else Balanced). A pump's curve never goes below <see cref="FanCurve.PumpMinimumDuty"/>.
    /// </summary>
    public FanCurve Curve(bool pump)
    {
        if (Preset != FanPreset.Custom) return FanPresets.For(Preset, pump);
        double floor = pump ? FanCurve.PumpMinimumDuty : FanCurve.MinimumDuty;
        try { return new FanCurve(Custom.Select(p => new FanCurvePoint(p.Celsius, p.Duty)), floor); }
        catch (FanCurveException) { return FanPresets.For(FanPreset.Balanced, pump); }
    }
}

public sealed class FanSettings
{
    public List<FanChannelSettings> Channels { get; set; } = [];
}

/// <summary>
/// A small file that exists while the app has fans under its control. If it's still there at start,
/// the app didn't get to hand them back (killed, power loss, crash on a stuck thread), and
/// LibreHardwareMonitor's idea of each header's "default" mode may now be our last manual setting.
/// The fans belong to the machine, not to one user, so the marker lives in the admin-only
/// <see cref="MachineState"/> folder; older versions kept it in %APPDATA%, which is still honoured.
/// </summary>
public static class FanControlMarker
{
    const string FileName = "fan-control.active";
    static string LegacyFilePath => Path.Combine(AppSettings.Folder, FileName);

    /// <summary>
    /// Whether a marker is there. The machine folder is checked (and an untrusted one set aside) first, so a
    /// marker counts only if an administrator could have written it; a legacy %APPDATA% marker always counts.
    /// </summary>
    public static bool Exists
    {
        get
        {
            try { return File.Exists(Path.Combine(MachineState.EnsureFolder(), FileName)) || File.Exists(LegacyFilePath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; } // can't tell: assume the worst
        }
    }

    /// <summary>
    /// Writes the marker (no-op if it's there) into the admin-only folder, through <see cref="SafeFile"/>:
    /// no links on the way, a fresh temp file moved into place. Throws <see cref="IOException"/> if it can't.
    /// </summary>
    public static void Set()
    {
        try
        {
            var folder = MachineState.EnsureFolder();
            var path = Path.Combine(folder, FileName);
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) return;
            SafeFile.WriteAllTextAtomic(MachineState.Root, path, "OBSO HW Assistant had fans under its control. Deleted when they are handed back.\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new IOException($"the fan-control marker ({e.Message})", e); }
    }

    /// <summary>Deletes the marker, and one left in %APPDATA% by an older version (a link is deleted itself, never its target).</summary>
    public static void Clear()
    {
        SafeFile.Delete(MachineState.Root, Path.Combine(MachineState.EnsureFolder(), FileName));
        if (AppSettings.Root is { Length: > 0 } appData) SafeFile.Delete(appData, LegacyFilePath);
    }
}

/// <summary>
/// Machine-wide state that the elevated app writes: <c>%ProgramData%\ObsoHwAssistant</c>, created with an
/// explicit ACL (Administrators and SYSTEM full control, Users read); a folder of that name someone else
/// made is renamed aside, never used.
/// Per-user settings stay in %APPDATA% (see docs/architecture.md, "Where files live").
/// </summary>
public static class MachineState
{
    /// <summary>%ProgramData%: from HKLM, so only administrators can move it.</summary>
    public static string Root => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    public static string Folder => Path.Combine(Root, "ObsoHwAssistant");

    /// <summary>
    /// Creates the folder admin-only, or checks an existing one (one that can't be trusted is renamed aside and
    /// made again); returns its path. Throws <see cref="IOException"/> if no trusted folder can be made.
    /// </summary>
    public static string EnsureFolder() => AdminOnlyFolder.Ensure(Root, "ObsoHwAssistant");
}

/// <summary>Where the main window was and which page it showed, to open the same way next time.</summary>
public sealed class WindowSettings
{
    /// <summary>Top-left corner in WPF units; null = centre on screen.</summary>
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double Width { get; set; } = 1100;
    public double Height { get; set; } = 820;
    public bool Maximized { get; set; }
    /// <summary>Module id of the last page, or "settings".</summary>
    public string LastPage { get; set; } = "";
}

public sealed class AppSettings
{
    /// <summary>Feature on/off by module id. Missing entries use the module's default.</summary>
    public Dictionary<string, bool> Modules { get; set; } = new();
    public bool AutoGamePower { get; set; } = true;
    public List<string> ExtraGames { get; set; } = new();
    public List<string> IgnoreGames { get; set; } = new();
    public DiscordSettings Discord { get; set; } = new();
    public MonitoringSettings Monitoring { get; set; } = new();
    public LightingSettings Lighting { get; set; } = new();
    public FanSettings Fans { get; set; } = new();
    public HotkeySettings Hotkeys { get; set; } = new();
    public WindowSettings Window { get; set; } = new();
    public UpdateSettings Updates { get; set; } = new();

    /// <summary>%APPDATA%. Settings are per user, so they stay there (see docs/architecture.md, "Where files live").</summary>
    public static string Root => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    /// <summary>
    /// %APPDATA% may legitimately sit behind a junction, a moved C:\Users or a subst / mapped drive: let
    /// <see cref="SafeFile"/> accept that, but only for a real location the user owns and can write to anyway
    /// (decided once, on the first file operation, and pinned for the rest of the run).
    /// </summary>
    static AppSettings()
    {
        if (Root is { Length: > 0 } root && Path.IsPathFullyQualified(root)) SafeFile.AllowRedirectedRoot(root);
    }
    public static string Folder => Path.Combine(Root, "ObsoHwAssistant");
    static string FilePath => Path.Combine(Folder, "settings.json");

    /// <summary>settings.json is untrusted input (any program running as the user can change it): a larger file is set aside.</summary>
    public const long MaxFileBytes = SafeFile.DefaultMaxBytes;

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
        MaxDepth = 16, // the real file nests only a few levels deep
    };

    /// <summary>Settings folder of the app before it was renamed from CPU Mode.</summary>
    static string LegacyFilePath => Path.Combine(Root, "CpuMode", "settings.json");

    /// <summary>
    /// Reads settings.json through <see cref="SafeFile"/> (no links or hard links, 1 MB limit, limited depth).
    /// A file that can't be parsed or repaired is renamed aside (settings.json.corrupt-&lt;time&gt;), never deleted,
    /// and defaults are used.
    /// </summary>
    public static AppSettings Load()
    {
        var root = Root;
        if (string.IsNullOrEmpty(root)) return Defaults();
        try
        {
            if (!File.Exists(FilePath) && File.Exists(LegacyFilePath)
                && SafeFile.ReadAllTextLimited(root, LegacyFilePath, MaxFileBytes) is { } legacy)
                SafeFile.WriteAllTextAtomic(root, FilePath, legacy);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Couldn't copy the CPU Mode settings: {0}", e.Message);
        }

        try
        {
            if (SafeJsonFile.Load<AppSettings>(root, FilePath, MaxFileBytes, Json, SetAsideNotice) is { } s)
            {
                // Hand-edited or older files may carry nulls
                s.Modules ??= new(); s.ExtraGames ??= new(); s.IgnoreGames ??= new();
                s.Discord ??= new(); s.Discord.Statuses ??= new();
                s.Monitoring ??= new(); s.Monitoring.Tiles ??= MonitoringSettings.DefaultTiles();
                s.Lighting ??= new();
                s.Fans ??= new(); s.Fans.Channels ??= [];
                s.Fans.Channels.RemoveAll(c => c is null || string.IsNullOrEmpty(c.Id));
                foreach (var c in s.Fans.Channels) { c.Custom ??= []; c.Source ??= "cpu.temp"; c.Custom.RemoveAll(p => p is null); }
                s.Hotkeys ??= new(); s.Hotkeys.FixNulls();
                s.Window ??= new(); s.Window.LastPage ??= "";
                s.Updates ??= new(); s.Updates.LatestVersion ??= ""; s.Updates.NotifiedVersion ??= "";
                s.Lighting.EnabledDevices ??= []; s.Lighting.DeviceBrightness ??= []; s.Lighting.Connected ??= []; s.Lighting.RecentThemes ??= [];
                s.Lighting.FavouriteEffects = EffectFavourites.Repair(s.Lighting.FavouriteEffects);
                s.Lighting.Takeovers = Obso.HwAssistant.Sdk.Devices.Takeovers.Repair(s.Lighting.Takeovers, WindowsProcessControl.RelaunchRoots);
                // JSON gives a case-sensitive dictionary with keys as typed: rebuild it with normalised keys
                s.Lighting.GameThemes = Obso.HwAssistant.Sdk.Lighting.GameThemes.Normalize(s.Lighting.GameThemes);
                // Upgrading from CPU Mode: keep the features those users already had, which are
                // opt-in extras for everyone else
                if (s.Modules.Count == 0 && File.Exists(LegacyFilePath))
                {
                    s.Modules["cpu"] = true;
                    s.Modules["discord"] = s.Discord.Enabled;
                }
                s.Discord.EnsureDefaults();
                return s;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // In use, access denied, a link in the folder path: leave the file alone and run on defaults,
            // and don't let the first save write those defaults over it
            System.Diagnostics.Trace.TraceWarning("Couldn't read the settings: {0}", e.Message);
            var d = Defaults();
            d.LoadFailed = true;
            return d;
        }
        catch (Exception e)
        {
            // Parsed, but with values the repair above can't cope with: keep the file for the user, start fresh
            try { SafeJsonFile.SetAside(root, FilePath, e, SetAsideNotice); }
            catch (Exception e2) when (e2 is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("Couldn't set the settings aside: {0}", e2.Message);
            }
        }
        return Defaults();
    }

    static AppSettings Defaults()
    {
        var fresh = new AppSettings();
        fresh.Discord.EnsureDefaults();
        return fresh;
    }

    static void SetAsideNotice(string movedTo, Exception reason) =>
        System.Diagnostics.Trace.TraceWarning("Settings couldn't be used ({0}); kept as {1}, starting from defaults.", reason.Message, movedTo);

    /// <summary>
    /// Saves through <see cref="SafeFile.WriteAllTextAtomic(string, string, string)"/>: no links in the folder path, a
    /// new random temp file flushed to disk and then moved over settings.json, so a crash mid-save can't leave a
    /// half-written file and a planted link can't redirect the write. If the file couldn't be read at start
    /// (<see cref="LoadFailed"/>), it is first renamed aside (settings.json.unread-&lt;time&gt;), so these settings
    /// never replace ones the app never saw; if that fails, nothing is saved.
    /// </summary>
    public void Save()
    {
        if (LoadFailed)
        {
            if (SafeFile.MoveAside(Root, FilePath, "unread") is { } kept)
                System.Diagnostics.Trace.TraceWarning("Settings that couldn't be read at start were kept as {0}.", kept);
            LoadFailed = false;
        }
        SafeFile.WriteAllTextAtomic(Root, FilePath, JsonSerializer.Serialize(this, Json));
    }

    /// <summary>The settings file was there but couldn't be read (in use, access denied, a link on the way): these are defaults.</summary>
    [JsonIgnore]
    public bool LoadFailed { get; private set; }
}
