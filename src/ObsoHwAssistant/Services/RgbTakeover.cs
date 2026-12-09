using System.Diagnostics;
using Obso.HwAssistant.Sdk.Devices;

namespace ObsoHwAssistant.Services;

/// <summary>
/// Takes devices over from other RGB software and hands them back. Each takeover is saved in settings
/// (<see cref="LightingSettings.Takeovers"/>) before anything is changed, so a crash or power loss
/// halfway can still be undone, from the app or from the uninstaller (<c>--hand-back-all</c>). What
/// may be touched comes only from the fixed allow-lists in <see cref="RgbConflicts.Known"/>; the
/// rules live in the SDK (<see cref="TakeoverPlan"/>, <see cref="TakeoverRunner"/>) where they're tested.
/// <para>Public methods are for the UI thread, except <see cref="KeepOff"/>.</para>
/// </summary>
public sealed class RgbTakeover
{
    readonly AppController _app;
    readonly WindowsServiceControl _services = new();
    readonly WindowsProcessControl _processes = new();
    readonly DynamicLightingRegistry _dynamicLighting = new();
    readonly TakeoverRunner _runner;
    readonly KeepOffGuard _guard = new();
    // Snapshot for the background keep-off check, replaced on the UI thread whenever the list changes.
    volatile TakeoverRecord[] _active = [];

    public RgbTakeover(AppController app)
    {
        _app = app;
        _runner = new TakeoverRunner(_services, _processes, _dynamicLighting);
        _active = [.. app.Settings.Lighting.Takeovers];
    }

    /// <summary>Takeovers in force, oldest first.</summary>
    public IReadOnlyList<TakeoverRecord> Active => _app.Settings.Lighting.Takeovers;

    public TakeoverRecord? For(string app) => Active.FirstOrDefault(r => r.App == app);

    /// <summary>What taking over from <paramref name="app"/> would do right now. Reads service states and the process list.</summary>
    public Task<TakeoverPlan> PlanAsync(RgbApp app)
    {
        var existing = For(app.Name);
        return Task.Run(() => TakeoverPlan.Build(app, _services.Query, _processes.List(), existing));
    }

    /// <summary>
    /// Saves the record, then carries out the plan in the background. Returns what failed (empty =
    /// everything done). Throws if the record can't be saved: then nothing has been changed.
    /// </summary>
    public async Task<IReadOnlyList<string>> TakeOverAsync(TakeoverPlan plan)
    {
        var existing = For(plan.App.Name);
        var record = await Task.Run(() => TakeoverRecord.For(plan, existing, DateTime.UtcNow, _processes.ExePath));
        Put(record);
        try { _app.SaveSettingsNow(); } // before anything changes
        catch
        {
            if (existing is null) Remove(record); else Put(existing);
            throw;
        }
        var errors = await Task.Run(() => _runner.Execute(plan));
        Trace.TraceInformation("Took over from {0}: {1} service(s), {2} process(es), {3} error(s).", plan.App.Name, plan.Services.Count, plan.Processes.Count, errors.Count);
        return errors;
    }

    /// <summary>Hands one takeover back and forgets it. Returns what couldn't be restored and a program that may be started again.</summary>
    public async Task<HandBackResult> HandBackAsync(string app)
    {
        if (For(app) is not { } record) return new HandBackResult([], null);
        var result = await Task.Run(() => _runner.HandBack(record));
        if (result.Errors.Count == 0) Remove(record); // else kept, so Hand back can be tried again
        _app.SettingsEdited();
        Trace.TraceInformation("Handed back to {0}: {1} error(s).", app, result.Errors.Count);
        return result;
    }

    /// <summary>Hands everything back (Lighting switched off with "hand back" on). Programs aren't started again.</summary>
    public async Task<IReadOnlyList<string>> HandBackAllAsync()
    {
        var errors = new List<string>();
        foreach (var r in Active.ToList()) errors.AddRange((await HandBackAsync(r.App)).Errors);
        return errors;
    }

    /// <summary>Starts a closed program again, without admin rights. The path is checked against the allow-list once more.</summary>
    public void Relaunch(string app, string exePath)
    {
        if (RgbConflicts.Find(app) is not { } a) return;
        var name = System.IO.Path.GetFileNameWithoutExtension(exePath);
        if (!Takeovers.IsSafeExePath(a, name, exePath)) return;
        _processes.Launch(exePath);
    }

    /// <summary>Windows' Dynamic Lighting switch is on (and Windows has one).</summary>
    public static bool DynamicLightingOn() => new DynamicLightingRegistry().Read() is 1;

    /// <summary>Turns Windows' Dynamic Lighting off, recording that it was on, so hand-back turns it on again.</summary>
    public void TurnOffDynamicLighting()
    {
        var was = _dynamicLighting.Read();
        if (was is not 1) return;
        if (For(DynamicLighting.Name) is null)
        {
            Put(new TakeoverRecord { App = DynamicLighting.Name, TakenUtc = DateTime.UtcNow, DynamicLightingWas = 1 });
            _app.SaveSettingsNow();
        }
        _dynamicLighting.Write(0);
    }

    /// <summary>
    /// Keep-off guard, from the Lighting module's conflict poll (worker thread, every ~15 s): stops or
    /// closes again whatever a taken-over program brought back, each item at most once per 30 s.
    /// Returns what it did, for a notice.
    /// </summary>
    public IReadOnlyList<string> KeepOff(IReadOnlyList<RunningProcess> running)
    {
        var active = _active;
        if (active.Length == 0) return [];
        lock (_guard) return _runner.KeepOff(active.Where(r => !r.IsDynamicLighting), running, _guard, DateTime.UtcNow);
    }

    /// <summary>True if the keep-off guard has anything to watch.</summary>
    public bool HasActive => _active.Any(r => !r.IsDynamicLighting);

    void Put(TakeoverRecord record)
    {
        var list = _app.Settings.Lighting.Takeovers;
        int i = list.FindIndex(r => r.App == record.App);
        if (i >= 0) list[i] = record; else list.Add(record);
        _active = [.. list];
    }

    void Remove(TakeoverRecord record)
    {
        _app.Settings.Lighting.Takeovers.Remove(record);
        _active = [.. _app.Settings.Lighting.Takeovers];
    }

    /// <summary>
    /// <c>--hand-back-all</c>, run by the uninstaller: hands back every takeover in this user's settings
    /// and exits. No window, no tray, no prompts; nothing is started again but the services.
    /// Returns the process exit code: 0 done (or nothing to do), 1 something couldn't be restored.
    /// </summary>
    public static int HandBackAllHeadless()
    {
        var settings = AppSettings.Load();
        var runner = new TakeoverRunner(new WindowsServiceControl(), new WindowsProcessControl(), new DynamicLightingRegistry());
        int failed = 0;
        foreach (var r in settings.Lighting.Takeovers.ToList())
        {
            var result = runner.HandBack(r);
            failed += result.Errors.Count;
            foreach (var e in result.Errors) Trace.TraceWarning("Hand back to {0}: {1}", r.App, e);
            if (result.Errors.Count == 0) settings.Lighting.Takeovers.Remove(r);
        }
        try { settings.Save(); }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { failed++; }
        return failed == 0 ? 0 : 1;
    }
}
