using System.Windows;
using Obso.HwAssistant.Sdk.Lighting;
using ObsoHwAssistant.Core;

namespace ObsoHwAssistant.Modules.Lighting;

/// <summary>
/// RGB lighting: themes, effects and (from v0.3) device drivers. Today it manages themes and shows
/// which supported devices are plugged in; nothing is sent to hardware yet.
/// </summary>
public sealed class LightingModule(AppController app) : AppModule(app)
{
    public const string ModuleId = "lighting";
    public override string Id => ModuleId;
    public override string Name => "Lighting";
    public override string Description => "RGB themes and effects for keyboard, mouse, fans, GPU and case lights. Device drivers are in development.";

    LightingPage? _page;

    public ThemeLibrary Library { get; } = new();
    public List<FoundDevice> Devices { get; private set; } = [];
    public string? ScanError { get; private set; }
    public event Action? DevicesChanged;

    public LightingTheme? ActiveTheme => (Library.Find(App.Settings.Lighting.ActiveThemeId) ?? Library.Themes.FirstOrDefault())?.Theme;

    protected override void OnStart()
    {
        try { Library.Load(); } catch (Exception e) { Library.Problems.Add(e.Message); }
        _ = RescanAsync();
    }

    protected override void OnStop() => Devices = [];

    public async Task RescanAsync()
    {
        try { Devices = await Task.Run(DeviceScanner.Scan); ScanError = null; }
        catch (Exception e) { Devices = []; ScanError = e.Message; }
        DevicesChanged?.Invoke();
    }

    public void SetActive(string id)
    {
        App.Settings.Lighting.ActiveThemeId = id;
        App.SettingsEdited();
    }

    /// <summary>Current reading for a theme's sensor key, normalised to 0..1, or null.</summary>
    public double? SensorFor(LightingTheme t)
    {
        if (t.Sensor is null || App.Monitoring.Last is not { } s) return null;
        return t.Normalize(s.Values.TryGetValue(t.Sensor, out var v) ? v : null);
    }

    public override FrameworkElement CreatePage() => _page ??= new LightingPage(App);
}
