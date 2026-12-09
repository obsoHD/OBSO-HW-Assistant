using System.Windows;
using ObsoHwAssistant.Core;

namespace ObsoHwAssistant.Modules.Monitoring;

/// <summary>Sensors, the dashboard tiles and the history charts.</summary>
public sealed class MonitoringModule(AppController app) : AppModule(app)
{
    public const string ModuleId = "monitoring";
    public override string Id => ModuleId;
    public override string Name => "Monitors";
    public override string Description => "Live sensor tiles you pick (temperatures, clocks, fan speeds, power) and history charts.";

    public const int HistoryMax = 30 * 60 / AppController.SampleSeconds;

    readonly object _gate = new();
    SensorHub? _hub;
    bool _opened;
    Sample? _pending;
    MonitorsPage? _page;

    public Sample? Last { get; private set; }
    public List<Sample?> History { get; } = new(HistoryMax);
    public string? SensorError { get; private set; }
    public IReadOnlyList<SensorInfo> Catalog { get; private set; } = SensorHub.Shortcuts;

    protected override void OnStart()
    {
        lock (_gate) { _hub = new SensorHub(App.Settings.Monitoring.IncludeDrives); _opened = false; }
    }

    protected override void OnStop()
    {
        lock (_gate) { _hub?.Dispose(); _hub = null; _pending = null; }
        Last = null;
        History.Clear();
    }

    /// <summary>Re-creates the sensor hub, e.g. after the drives option changed.</summary>
    public void Reopen()
    {
        if (!IsRunning) return;
        OnStop();
        OnStart();
    }

    public override void CollectInBackground()
    {
        lock (_gate)
        {
            if (_hub is null) return;
            if (!_opened) { _hub.Open(); _opened = true; } // loading the driver is slow: keep it off the UI thread
            _pending = _hub.Read();
            SensorError = _hub.Error;
            Catalog = _hub.Catalog;
        }
    }

    public override void OnTick()
    {
        Sample? s;
        lock (_gate) s = _pending;
        Last = s;
        // History only needs the named fields; dropping the per-sensor map keeps 30 min of history small
        History.Add(s is null ? null : s with { Values = Sample.NoValues });
        if (History.Count > HistoryMax) History.RemoveRange(0, History.Count - HistoryMax);
    }

    public override FrameworkElement CreatePage() => _page ??= new MonitorsPage(App);
}
