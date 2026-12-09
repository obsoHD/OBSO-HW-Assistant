using System.Diagnostics;
using Obso.HwAssistant.Sdk.Devices;

namespace ObsoHwAssistant.Services;

/// <summary>
/// Takes devices over from other RGB software and hands them back. Each takeover is saved in settings
/// (<see cref="LightingSettings.Takeovers"/>) before anything is changed, so a crash or power loss
/// halfway can still be undone, from the app or from the uninstaller (<c>--hand-back-all</c>). What
/// may be touched comes only from the fixed allow-lists in <see cref="RgbConflicts.Known"/>; the
/// rules live in the SDK (<see cref="TakeoverPlan"/>, <see cref="TakeoverRunner"/>,
/// <see cref="TakeoverSet"/>) where they're tested.
/// <para>
/// Threading: the settings list is the UI thread's; <see cref="TakeoverSet"/> mirrors it for the
/// keep-off guard, which runs as its own background task (<see cref="KickKeepOff"/>), never on the UI
/// thread or the app's shared tick. Every call that talks to services or processes runs on the pool.
/// </para>
/// </summary>
public sealed class RgbTakeover : IDisposable
{
    readonly AppController _app;
    readonly WindowsServiceControl _services = new();
    readonly WindowsProcessControl _processes = new();
    readonly DynamicLightingRegistry _dynamicLighting = new();
    readonly TakeoverSet _set;
    int _keepOffBusy;

    public RgbTakeover(AppController app)
    {
        _app = app;
        _set = new TakeoverSet(new TakeoverRunner(_services, _processes, _dynamicLighting, WindowsProcessControl.RelaunchRoots));
        _set.Reset(app.Settings.Lighting.Takeovers);
    }

    /// <summary>Takeovers in force, oldest first (UI thread).</summary>
    public IReadOnlyList<TakeoverRecord> Active => _app.Settings.Lighting.Takeovers;

    public TakeoverRecord? For(string appId) => Active.FirstOrDefault(r => r.App == appId);

    /// <summary>
    /// What taking over from <paramref name="app"/> would do right now. Reads service states, the
    /// process list and, for the processes it would close, their start times (on the pool).
    /// </summary>
    public Task<TakeoverPlan> PlanAsync(RgbApp app)
    {
        var existing = For(app.Id);
        return Task.Run(() =>
        {
            var running = _processes.List().Select(p => app.MayClose(p.Name) ? p with { StartTime = _processes.StartTime(p.Id) } : p);
            return TakeoverPlan.Build(app, _services.Query, running, existing);
        });
    }

    /// <summary>
    /// Saves the record, then carries out the plan in the background. Returns what failed (empty =
    /// everything done). Throws if the record can't be saved: then nothing has been changed.
    /// </summary>
    public async Task<IReadOnlyList<string>> TakeOverAsync(TakeoverPlan plan)
    {
        var existing = For(plan.App.Id);
        var record = await Task.Run(() => TakeoverRecord.For(plan, existing, DateTime.UtcNow, _processes.ExePath, WindowsProcessControl.RelaunchRoots));
        PutInSettings(record);
        try { _app.SaveSettingsNow(); } // before anything changes
        catch
        {
            if (existing is null) RemoveFromSettings(record); else PutInSettings(existing);
            throw;
        }
        _set.Put(record);
        var errors = await Task.Run(() => new TakeoverRunner(_services, _processes).Execute(plan));
        Trace.TraceInformation("Took over from {0}: {1} service(s), {2} process(es), {3} error(s).", plan.App.Id, plan.Services.Count, plan.Processes.Count, errors.Count);
        return errors;
    }

    /// <summary>
    /// Hands one takeover back. The record leaves the keep-off guard's set before anything is restored
    /// (so the guard can't stop what's being started again) and stays in settings if anything failed.
    /// Returns what couldn't be restored and a program that may be started again.
    /// </summary>
    public async Task<HandBackResult> HandBackAsync(string appId)
    {
        if (For(appId) is not { } record) return new HandBackResult([], null);
        var result = await Task.Run(() => _set.HandBack(record));
        if (result.Errors.Count == 0) RemoveFromSettings(record);
        _app.SettingsEdited();
        Trace.TraceInformation("Handed back to {0}: {1} error(s).", appId, result.Errors.Count);
        return result;
    }

    /// <summary>Hands everything back (Lighting switched off with "hand back" on). Programs aren't started again.</summary>
    public async Task<IReadOnlyList<string>> HandBackAllAsync()
    {
        var errors = new List<string>();
        foreach (var r in Active.ToList()) errors.AddRange((await HandBackAsync(r.App)).Errors);
        return errors;
    }

    /// <summary>
    /// Starts a closed program again, without admin rights. The path is checked against the allow-list
    /// and install roots once more, and for links along the way, right before launching.
    /// </summary>
    public void Relaunch(string appId, string exePath)
    {
        if (RgbConflicts.Find(appId) is not { } a) return;
        var name = System.IO.Path.GetFileNameWithoutExtension(exePath);
        if (!Takeovers.IsSafeExePath(a, name, exePath, WindowsProcessControl.RelaunchRoots)) return;
        _processes.Launch(exePath);
    }

    /// <summary>Turns Windows' Dynamic Lighting off, recording that it was on, so hand-back turns it on again.</summary>
    public void TurnOffDynamicLighting()
    {
        var was = _dynamicLighting.Read();
        if (was is not 1) return;
        if (For(DynamicLighting.Id) is null)
        {
            var record = new TakeoverRecord { App = DynamicLighting.Id, TakenUtc = DateTime.UtcNow, DynamicLightingWas = 1 };
            PutInSettings(record);
            try { _app.SaveSettingsNow(); }
            catch
            {
                RemoveFromSettings(record);
                throw;
            }
            _set.Put(record);
        }
        _dynamicLighting.Write(0);
    }

    /// <summary>
    /// Starts one keep-off pass in the background unless one is still running, and returns at once.
    /// Called from the Lighting module's conflict poll (~15 s). A pass can take seconds (a service stop
    /// waits for the service), so it never runs on the shared tick. <paramref name="done"/> gets what it
    /// stopped or closed, on the pool, if anything.
    /// </summary>
    public void KickKeepOff(IReadOnlyList<RunningProcess> running, Action<IReadOnlyList<string>> done)
    {
        if (!_set.HasWatched) return;
        if (Interlocked.CompareExchange(ref _keepOffBusy, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                var result = _set.KeepOff(running, DateTime.UtcNow);
                if (result.Count > 0) done(result);
            }
            catch (Exception e) { Trace.TraceError("Keep-off pass failed: {0}", e); }
            finally { Volatile.Write(ref _keepOffBusy, 0); }
        });
    }

    public void Dispose() => _set.Dispose();

    void PutInSettings(TakeoverRecord record)
    {
        var list = _app.Settings.Lighting.Takeovers;
        int i = list.FindIndex(r => r.App == record.App);
        if (i >= 0) list[i] = record; else list.Add(record);
    }

    void RemoveFromSettings(TakeoverRecord record) => _app.Settings.Lighting.Takeovers.RemoveAll(r => r.App == record.App);

    /// <summary>
    /// <c>--hand-back-all</c>, run by the uninstaller: hands back every takeover in <b>this account's</b>
    /// settings and exits. No window, no tray, no prompts; nothing is started again but the services.
    /// Returns the process exit code: 0 done (or nothing to do), 1 something couldn't be restored.
    /// </summary>
    public static int HandBackAllHeadless()
    {
        var settings = AppSettings.Load();
        if (settings.Lighting.Takeovers.Count == 0)
        {
            Trace.TraceInformation("--hand-back-all: no takeovers in {0}'s settings ({1}); nothing to hand back.", Environment.UserName, AppSettings.Folder);
            return 0;
        }
        var runner = new TakeoverRunner(new WindowsServiceControl(), new WindowsProcessControl(), new DynamicLightingRegistry(), WindowsProcessControl.RelaunchRoots);
        int failed = 0;
        foreach (var r in settings.Lighting.Takeovers.ToList())
        {
            var result = runner.HandBack(r);
            failed += result.Errors.Count;
            foreach (var e in result.Errors) Trace.TraceWarning("Hand back to {0}: {1}", r.App, e);
            if (result.Errors.Count == 0) settings.Lighting.Takeovers.Remove(r);
        }
        Trace.TraceInformation("--hand-back-all: handed back {0}'s takeovers, {1} error(s).", Environment.UserName, failed);
        try { settings.Save(); }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { failed++; }
        return failed == 0 ? 0 : 1;
    }
}
