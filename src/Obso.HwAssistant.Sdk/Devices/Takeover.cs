using System.Text.Json.Serialization;

namespace Obso.HwAssistant.Sdk.Devices;

/// <summary>How a Windows service starts. Only the first three are ever written by a takeover or hand-back.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ServiceStart>))]
public enum ServiceStart { Automatic, AutomaticDelayed, Manual, Disabled, Other }

/// <summary>A service as Windows has it right now.</summary>
public sealed record ServiceState(bool Running, ServiceStart Start);

/// <summary>
/// Stops, starts and reconfigures Windows services, by <b>service (key) name</b> only, never a display
/// name. The app's implementation talks to the Service Control Manager; tests use a fake. Callers
/// (<see cref="TakeoverRunner"/>) only ever pass names from an <see cref="RgbApp.Services"/> allow-list.
/// </summary>
public interface IServiceControl
{
    /// <summary>The service's state, or null if no service has exactly this key name.</summary>
    ServiceState? Query(string name);
    /// <summary>Stops the service and waits (bounded) until it has stopped. Throws if it can't.</summary>
    void StopService(string name);
    /// <summary>Starts the service. Throws if it can't.</summary>
    void StartService(string name);
    /// <summary>Sets the start type: <see cref="ServiceStart.Automatic"/>, <see cref="ServiceStart.AutomaticDelayed"/> or <see cref="ServiceStart.Manual"/> only.</summary>
    void SetStart(string name, ServiceStart start);
}

/// <summary>A running process.</summary>
/// <param name="Id">Process id. Windows reuses ids, so an id alone never identifies a process for long.</param>
/// <param name="Name">Process name (no .exe).</param>
/// <param name="StartTime">When it started, if known: with the name, what tells this process from a later one with the same id.</param>
public sealed record RunningProcess(int Id, string Name, DateTime? StartTime = null);

/// <summary>Lists, closes and relaunches processes. The app's implementation uses System.Diagnostics; tests use a fake.</summary>
public interface IProcessControl
{
    /// <summary>Every process, by id and name (start times aren't read here: that costs a handle per process).</summary>
    IReadOnlyList<RunningProcess> List();
    /// <summary>When the process started, or null if it's gone or can't be read.</summary>
    DateTime? StartTime(int id);
    /// <summary>The process's own executable path, from the process itself (never from user input), or null.</summary>
    string? ExePath(int id);
    /// <summary>
    /// Asks <paramref name="expected"/> to close and kills it after a timeout. Immediately before
    /// acting, re-reads the process with that id and refuses (returns false) unless its name, and its
    /// start time if <paramref name="expected"/> has one, still match: the id may belong to another
    /// process by now. Returns true if it's gone.
    /// </summary>
    bool Close(RunningProcess expected);
    /// <summary>Starts a program again, not elevated (as the signed-in user would).</summary>
    void Launch(string exePath);
}

/// <summary>Windows' "Use Dynamic Lighting on my devices" switch.</summary>
public interface IDynamicLightingSwitch
{
    /// <summary>The switch's raw value (1 on, 0 off), or null if Windows has none (no Dynamic Lighting).</summary>
    int? Read();
    void Write(int value);
}

/// <summary>One service in a plan.</summary>
/// <param name="Name">Service name.</param>
/// <param name="Running">Running now: the takeover stops it.</param>
/// <param name="OriginalStart">The start type to restore on hand-back: from an earlier takeover if there was one, else the current one.</param>
/// <param name="CurrentStart">The start type now.</param>
public sealed record ServiceTakeover(string Name, bool Running, ServiceStart OriginalStart, ServiceStart CurrentStart)
{
    /// <summary>Starts with Windows now: the takeover sets it to Manual (never Disabled) so it doesn't come back at boot.</summary>
    public bool SetManual => CurrentStart is ServiceStart.Automatic or ServiceStart.AutomaticDelayed;
}

/// <summary>
/// Exactly what taking over from one program does: which of its allow-listed services are stopped and
/// set to Manual, and which of its allow-listed processes are closed. Pure: built from a snapshot of
/// service states and running processes, so it can be shown to the user before anything happens.
/// </summary>
public sealed record TakeoverPlan(RgbApp App, IReadOnlyList<ServiceTakeover> Services, IReadOnlyList<RunningProcess> Processes)
{
    /// <summary>Nothing to stop, reconfigure or close.</summary>
    public bool IsEmpty => Services.Count == 0 && Processes.Count == 0;

    /// <summary>
    /// The plan for <paramref name="app"/>. Only names in the app's allow-lists are considered. A
    /// service that isn't installed, is Disabled, starts at boot/system level, or is already stopped
    /// and Manual needs nothing. With <paramref name="existing"/> (an earlier takeover of the same app
    /// still on record), each service keeps the original start type recorded then, so taking over
    /// twice never records our own Manual as "original".
    /// </summary>
    public static TakeoverPlan Build(RgbApp app, Func<string, ServiceState?> query, IEnumerable<RunningProcess> running, TakeoverRecord? existing = null)
    {
        var services = new List<ServiceTakeover>();
        foreach (var name in app.Services.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (query(name) is not { } state) continue;
            if (state.Start is ServiceStart.Disabled or ServiceStart.Other) continue;
            bool setManual = state.Start is ServiceStart.Automatic or ServiceStart.AutomaticDelayed;
            if (!state.Running && !setManual) continue;
            var original = existing?.Services.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))?.OriginalStart ?? state.Start;
            services.Add(new ServiceTakeover(name, state.Running, original, state.Start));
        }
        var processes = running.Where(p => app.MayClose(p.Name)).OrderBy(p => CloseRank(app, p.Name)).ThenBy(p => p.Id).ToList();
        return new TakeoverPlan(app, services, processes);
    }

    /// <summary>
    /// This plan (built fresh after the user confirmed) cut down to what the user saw in
    /// <paramref name="confirmed"/>: only services and process names that were listed there. Anything
    /// new since the dialog opened isn't touched; anything gone is simply not in this plan.
    /// </summary>
    public TakeoverPlan Within(TakeoverPlan confirmed)
    {
        var services = Services.Where(s => confirmed.Services.Any(c => string.Equals(c.Name, s.Name, StringComparison.OrdinalIgnoreCase))).ToList();
        var processes = Processes.Where(p => confirmed.Processes.Any(c => string.Equals(c.Name, p.Name, StringComparison.OrdinalIgnoreCase))).ToList();
        return this with { Services = services, Processes = processes };
    }

    /// <summary>Position of the first Close pattern a process matches: user apps first, helpers after.</summary>
    static int CloseRank(RgbApp app, string name) => Array.FindIndex(app.Close, p => RgbConflicts.NameMatches(p, name));

    /// <summary>One line per action, in the user's words, for the confirmation dialog.</summary>
    public IReadOnlyList<string> Describe()
    {
        var lines = new List<string>();
        foreach (var s in Services)
        {
            var what = (s.Running, s.SetManual) switch
            {
                (true, true) => $"Stop the Windows service \"{s.Name}\" and set it to Manual (it's {Words(s.CurrentStart)} now), so it doesn't start with Windows.",
                (true, false) => $"Stop the Windows service \"{s.Name}\" (it's already Manual).",
                _ => $"Set the Windows service \"{s.Name}\" to Manual (it's {Words(s.CurrentStart)} now and not running), so it doesn't start with Windows.",
            };
            lines.Add(what);
        }
        foreach (var g in Processes.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            int n = g.Count();
            lines.Add($"Close {g.Key}{(n > 1 ? $" ({n} processes)" : "")}: asked to close first, ended after a few seconds if it doesn't.");
        }
        return lines;
    }

    public static string Words(ServiceStart s) => s switch
    {
        ServiceStart.Automatic => "Automatic",
        ServiceStart.AutomaticDelayed => "Automatic (Delayed Start)",
        ServiceStart.Manual => "Manual",
        ServiceStart.Disabled => "Disabled",
        _ => "a system start type",
    };
}

/// <summary>A service a takeover stopped or reconfigured, as saved in settings.</summary>
public sealed class TakenService
{
    public string Name { get; set; } = "";
    /// <summary>Start type before the first takeover: Automatic, AutomaticDelayed or Manual.</summary>
    public ServiceStart OriginalStart { get; set; } = ServiceStart.Manual;
    /// <summary>It was running: hand-back starts it again.</summary>
    public bool WasRunning { get; set; }
}

/// <summary>A program a takeover closed, as saved in settings.</summary>
public sealed class ClosedProgram
{
    /// <summary>Process name (no .exe).</summary>
    public string Name { get; set; } = "";
    /// <summary>Its executable, read from the process itself before it was closed, for "start it again". Null if unknown.</summary>
    public string? ExePath { get; set; }
}

/// <summary>
/// One takeover, saved in settings <b>before</b> anything is changed, so a crash halfway can still be
/// handed back. Settings are a user-writable file while the app runs elevated, so everything read back
/// goes through <see cref="Takeovers.Repair"/>, which drops anything outside the allow-lists.
/// </summary>
public sealed class TakeoverRecord
{
    /// <summary><see cref="RgbApp.Id"/>, or <see cref="DynamicLighting.Id"/>.</summary>
    public string App { get; set; } = "";
    public DateTime TakenUtc { get; set; }
    public List<TakenService> Services { get; set; } = [];
    public List<ClosedProgram> Processes { get; set; } = [];
    /// <summary>For the Windows Dynamic Lighting record: the switch's value before (0 or 1).</summary>
    public int? DynamicLightingWas { get; set; }

    public bool IsDynamicLighting => App == DynamicLighting.Id;

    /// <summary>What the user knows the program as.</summary>
    public string DisplayName => IsDynamicLighting ? DynamicLighting.Name : RgbConflicts.Find(App)?.Name ?? App;

    /// <summary>
    /// The record for <paramref name="plan"/>, merged into <paramref name="existing"/> (same app, taken
    /// over earlier): original start types and "was running" from the first takeover are kept.
    /// <paramref name="exePath"/> gives a process's executable before it's closed; it's kept only if it
    /// passes <see cref="Takeovers.IsSafeExePath"/> for <paramref name="relaunchRoots"/>.
    /// </summary>
    public static TakeoverRecord For(TakeoverPlan plan, TakeoverRecord? existing, DateTime nowUtc, Func<int, string?> exePath, IReadOnlyList<string> relaunchRoots)
    {
        var r = new TakeoverRecord { App = plan.App.Id, TakenUtc = existing?.TakenUtc ?? nowUtc };
        if (existing is not null)
        {
            r.Services.AddRange(existing.Services.Select(s => new TakenService { Name = s.Name, OriginalStart = s.OriginalStart, WasRunning = s.WasRunning }));
            r.Processes.AddRange(existing.Processes.Select(p => new ClosedProgram { Name = p.Name, ExePath = p.ExePath }));
        }
        foreach (var s in plan.Services)
        {
            var known = r.Services.FirstOrDefault(x => string.Equals(x.Name, s.Name, StringComparison.OrdinalIgnoreCase));
            if (known is null) r.Services.Add(new TakenService { Name = s.Name, OriginalStart = s.OriginalStart, WasRunning = s.Running });
            else known.WasRunning |= s.Running;
        }
        foreach (var p in plan.Processes)
        {
            var path = Takeovers.IsRelaunchable(plan.App, p.Name) ? exePath(p.Id) : null;
            if (path is not null && !Takeovers.IsSafeExePath(plan.App, p.Name, path, relaunchRoots)) path = null;
            var known = r.Processes.FirstOrDefault(x => string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase));
            if (known is null) r.Processes.Add(new ClosedProgram { Name = p.Name, ExePath = path });
            else known.ExePath ??= path;
        }
        return r;
    }
}

/// <summary>Validation of saved takeover records.</summary>
public static class Takeovers
{
    /// <summary>
    /// Makes a list read from settings safe to act on: never null, no null or duplicate records, only
    /// known app ids, only allow-listed services and processes, only start types a hand-back may write,
    /// only exe paths that pass <see cref="IsSafeExePath"/>. Records left with nothing in them are dropped.
    /// </summary>
    public static List<TakeoverRecord> Repair(IEnumerable<TakeoverRecord?>? list, IReadOnlyList<string> relaunchRoots)
    {
        var result = new List<TakeoverRecord>();
        foreach (var r in list ?? [])
        {
            if (r is null || result.Any(x => x.App == r.App)) continue;
            if (r.IsDynamicLighting)
            {
                if (r.DynamicLightingWas is 0 or 1)
                    result.Add(new TakeoverRecord { App = r.App, TakenUtc = r.TakenUtc, DynamicLightingWas = r.DynamicLightingWas });
                continue;
            }
            if (RgbConflicts.Find(r.App) is not { } app) continue;
            var fixedUp = new TakeoverRecord { App = app.Id, TakenUtc = r.TakenUtc };
            foreach (var s in r.Services ?? [])
            {
                if (s is null || !app.MayControlService(s.Name ?? "")) continue;
                if (s.OriginalStart is not (ServiceStart.Automatic or ServiceStart.AutomaticDelayed or ServiceStart.Manual)) continue;
                if (fixedUp.Services.Any(x => string.Equals(x.Name, s.Name, StringComparison.OrdinalIgnoreCase))) continue;
                fixedUp.Services.Add(new TakenService { Name = s.Name!, OriginalStart = s.OriginalStart, WasRunning = s.WasRunning });
            }
            foreach (var p in r.Processes ?? [])
            {
                if (p is null || string.IsNullOrEmpty(p.Name) || p.Name.Contains('*', StringComparison.Ordinal) || !app.MayClose(p.Name)) continue;
                if (fixedUp.Processes.Any(x => string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase))) continue;
                var path = p.ExePath is { } e && IsSafeExePath(app, p.Name, e, relaunchRoots) ? e : null;
                fixedUp.Processes.Add(new ClosedProgram { Name = p.Name, ExePath = path });
            }
            if (fixedUp.Services.Count > 0 || fixedUp.Processes.Count > 0) result.Add(fixedUp);
        }
        return result;
    }

    /// <summary>
    /// A closed process that can be started again: one named exactly in <see cref="RgbApp.Close"/>, not
    /// through a wildcard (those are helpers that their own suite starts, like ASUS's Aac…Hal).
    /// </summary>
    public static bool IsRelaunchable(RgbApp app, string processName) =>
        app.Close.Any(c => !c.Contains('*', StringComparison.Ordinal) && string.Equals(c, processName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True if <paramref name="path"/> may be started again for <paramref name="processName"/>: a fully
    /// qualified local path to "&lt;processName&gt;.exe" inside one of <paramref name="roots"/> (the app
    /// passes Program Files and Program Files (x86) only: anyone can create folders in ProgramData), with nothing relative, no "..", no
    /// network share and none of <c>" , ; %</c> or wildcards. It is still launched without admin rights,
    /// and the app checks for links along the path right before launching.
    /// </summary>
    public static bool IsSafeExePath(RgbApp app, string processName, string path, IReadOnlyList<string> roots)
    {
        if (!IsRelaunchable(app, processName)) return false;
        if (path.Length > 1024 || path.IndexOfAny(['"', '\'', ',', ';', '%', '\0', '\r', '\n', '\t', '*', '?', '<', '>', '|', '/']) >= 0) return false;
        // "C:\..." only
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\') return false;
        if (path.Split('\\').Any(part => part is ".." or "." || part.EndsWith(' ') || part.EndsWith('.'))) return false;
        var file = path[(path.LastIndexOf('\\') + 1)..];
        if (!string.Equals(file, processName + ".exe", StringComparison.OrdinalIgnoreCase)) return false;
        return roots.Any(root =>
        {
            if (string.IsNullOrWhiteSpace(root)) return false;
            var prefix = root.TrimEnd('\\') + "\\";
            return prefix.Length > 3 && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        });
    }
}

/// <summary>
/// Rate limit for the keep-off guard: each item (a service or process of a taken-over app) is acted on
/// at most once per <see cref="Interval"/>, so a suite that keeps restarting something can't make us
/// spin.
/// </summary>
public sealed class KeepOffGuard(TimeSpan? interval = null)
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(30);
    public TimeSpan Interval { get; } = interval ?? DefaultInterval;
    readonly Dictionary<string, DateTime> _last = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True (and remembered) if <paramref name="item"/> may be acted on at <paramref name="nowUtc"/>.</summary>
    public bool TryAct(string item, DateTime nowUtc)
    {
        if (_last.TryGetValue(item, out var last) && nowUtc - last < Interval && nowUtc >= last) return false;
        _last[item] = nowUtc;
        return true;
    }
}

/// <summary>What a hand-back did.</summary>
/// <param name="Errors">What couldn't be restored, in the user's words.</param>
/// <param name="Relaunch">A closed program that can be started again, or null.</param>
public sealed record HandBackResult(IReadOnlyList<string> Errors, string? Relaunch);

/// <summary>
/// Carries out takeovers, hand-backs and the keep-off guard through <see cref="IServiceControl"/> and
/// <see cref="IProcessControl"/>. Every service and process is checked against the app's allow-list
/// right before it is touched, whatever the plan or record says.
/// </summary>
public sealed class TakeoverRunner(IServiceControl services, IProcessControl processes, IDynamicLightingSwitch? dynamicLighting = null, IReadOnlyList<string>? relaunchRoots = null)
{
    readonly IReadOnlyList<string> _roots = relaunchRoots ?? [];

    /// <summary>
    /// Runs a plan whose record has already been saved. Programs are closed first (so a tray app can't
    /// restart its service), then each service is set to Manual and stopped. A process whose id now
    /// belongs to something else is left alone. Returns what failed.
    /// </summary>
    public IReadOnlyList<string> Execute(TakeoverPlan plan)
    {
        var errors = new List<string>();
        foreach (var p in plan.Processes)
        {
            if (!plan.App.MayClose(p.Name)) continue;
            try { if (!processes.Close(p)) errors.Add($"{p.Name} didn't close."); }
            catch (Exception e) when (e is not OutOfMemoryException) { errors.Add($"{p.Name}: {e.Message}"); }
        }
        foreach (var s in plan.Services)
        {
            if (!plan.App.MayControlService(s.Name)) continue;
            try
            {
                if (s.SetManual) services.SetStart(s.Name, ServiceStart.Manual);
                if (s.Running) services.StopService(s.Name);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { errors.Add($"Service \"{s.Name}\": {e.Message}"); }
        }
        return errors;
    }

    /// <summary>
    /// Gives everything back that <paramref name="record"/> took: first every service's original start
    /// type, then the services that were running are started again. Start types come first so a
    /// service that starts its siblings finds them startable. A service the user has since set to
    /// Disabled is left as they chose. Dynamic Lighting is switched back on only if it's still off as
    /// OBSO left it. Programs aren't started here; <see cref="HandBackResult.Relaunch"/> says which one
    /// the caller may offer to start.
    /// </summary>
    public HandBackResult HandBack(TakeoverRecord record)
    {
        var errors = new List<string>();
        if (record.IsDynamicLighting)
        {
            if (record.DynamicLightingWas is (0 or 1) and var was && dynamicLighting is not null)
                try { if (dynamicLighting.Read() is 0) dynamicLighting.Write(was); }
                catch (Exception e) when (e is not OutOfMemoryException) { errors.Add($"Dynamic Lighting: {e.Message}"); }
            return new HandBackResult(errors, null);
        }
        if (RgbConflicts.Find(record.App) is not { } app) return new HandBackResult(errors, null);
        var allowed = record.Services.Where(s => app.MayControlService(s.Name)
            && s.OriginalStart is ServiceStart.Automatic or ServiceStart.AutomaticDelayed or ServiceStart.Manual).ToList();
        var userDisabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in allowed)
        {
            try
            {
                var now = services.Query(s.Name);
                if (now is null) continue; // uninstalled meanwhile
                if (now.Start == ServiceStart.Disabled) { userDisabled.Add(s.Name); continue; } // the user's choice since
                if (now.Start != s.OriginalStart) services.SetStart(s.Name, s.OriginalStart);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { errors.Add($"Service \"{s.Name}\" start type: {e.Message}"); }
        }
        foreach (var s in allowed.Where(s => s.WasRunning && !userDisabled.Contains(s.Name)))
        {
            try
            {
                if (services.Query(s.Name) is { Running: false }) services.StartService(s.Name);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { errors.Add($"Service \"{s.Name}\" didn't start: {e.Message}"); }
        }
        var relaunch = record.Processes
            .Where(p => p.ExePath is { } e && Takeovers.IsSafeExePath(app, p.Name, e, _roots))
            .OrderBy(p => Array.FindIndex(app.Close, c => string.Equals(c, p.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(p => p.ExePath).FirstOrDefault();
        return new HandBackResult(errors, relaunch);
    }

    /// <summary>
    /// The keep-off guard: for every given takeover, a service that is running again is stopped (and
    /// set back to Manual if something made it automatic), and a closed program that is back is
    /// closed, each at most once per <see cref="KeepOffGuard.Interval"/>. Returns what it stopped or
    /// closed, in the user's words. Can block for seconds: never call it on the UI thread or the
    /// app's shared tick (see <see cref="TakeoverSet"/>).
    /// </summary>
    public IReadOnlyList<string> KeepOff(IEnumerable<TakeoverRecord> records, IReadOnlyList<RunningProcess> running, KeepOffGuard guard, DateTime nowUtc)
    {
        var done = new List<string>();
        foreach (var r in records)
        {
            if (RgbConflicts.Find(r.App) is not { } app) continue;
            foreach (var s in r.Services)
            {
                if (!app.MayControlService(s.Name)) continue;
                ServiceState? state;
                try { state = services.Query(s.Name); }
                catch (Exception e) when (e is not OutOfMemoryException) { continue; }
                if (state is null) continue;
                bool auto = state.Start is ServiceStart.Automatic or ServiceStart.AutomaticDelayed;
                if (!state.Running && !auto) continue;
                if (!guard.TryAct("service:" + s.Name, nowUtc)) continue;
                try
                {
                    if (auto) services.SetStart(s.Name, ServiceStart.Manual);
                    if (state.Running) { services.StopService(s.Name); done.Add($"{app.Name}'s service \"{s.Name}\""); }
                }
                catch (Exception e) when (e is not OutOfMemoryException) { /* tried; next poll after the interval tries again */ }
            }
            foreach (var g in running.Where(p => app.MayClose(p.Name)).GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (!guard.TryAct("process:" + g.Key, nowUtc)) continue;
                foreach (var p in g)
                {
                    try { if (processes.Close(p)) done.Add($"{app.Name} ({p.Name})"); }
                    catch (Exception e) when (e is not OutOfMemoryException) { /* gone already, or access denied: next poll */ }
                }
            }
        }
        return done.Distinct().ToList();
    }
}

/// <summary>
/// The takeovers in force, shared by the keep-off guard (a background task), hand-back and the UI.
/// Two locks with different jobs:
/// <list type="bullet">
/// <item>the list lock guards only the list and is never held while a service or process is touched,
/// so <see cref="Put"/>, <see cref="Snapshot"/> and the like return at once, even on the UI thread
/// while a guard pass is stopping a service;</item>
/// <item>the pass gate keeps a hand-back and a keep-off pass from overlapping. A hand-back takes its
/// record out of the list <b>first</b>, then waits for a pass in progress to finish, so the guard can
/// never stop a service that is being started again. A keep-off pass that finds a hand-back running
/// skips its turn instead of waiting (the next poll comes in ~15 s).</item>
/// </list>
/// A hand-back that fails puts the record back, so it can be tried again.
/// </summary>
public sealed class TakeoverSet(TakeoverRunner runner, KeepOffGuard? guard = null) : IDisposable
{
    readonly Lock _list = new();
    readonly SemaphoreSlim _pass = new(1, 1);
    readonly KeepOffGuard _guard = guard ?? new KeepOffGuard();
    readonly List<TakeoverRecord> _active = [];

    /// <summary>A copy of the records in force.</summary>
    public IReadOnlyList<TakeoverRecord> Snapshot() { lock (_list) return [.. _active]; }

    /// <summary>True if the keep-off guard has anything to watch (Dynamic Lighting isn't watched).</summary>
    public bool HasWatched { get { lock (_list) return _active.Any(r => !r.IsDynamicLighting); } }

    /// <summary>Replaces everything (settings loaded).</summary>
    public void Reset(IEnumerable<TakeoverRecord> records)
    {
        lock (_list) { _active.Clear(); _active.AddRange(records); }
    }

    /// <summary>Adds a record, or replaces the one for the same app. Never waits for a keep-off pass.</summary>
    public void Put(TakeoverRecord record)
    {
        lock (_list)
        {
            int i = _active.FindIndex(r => r.App == record.App);
            if (i >= 0) _active[i] = record; else _active.Add(record);
        }
    }

    public void Remove(TakeoverRecord record) { lock (_list) _active.Remove(record); }

    /// <summary>
    /// One keep-off pass over a snapshot of the records in force (see <see cref="TakeoverRunner.KeepOff"/>).
    /// Skipped (returns nothing) while a hand-back is running. Can block for seconds: background only.
    /// </summary>
    public IReadOnlyList<string> KeepOff(IReadOnlyList<RunningProcess> running, DateTime nowUtc)
    {
        if (!_pass.Wait(0)) return [];
        try
        {
            List<TakeoverRecord> watched;
            lock (_list) watched = _active.Where(r => !r.IsDynamicLighting).ToList();
            lock (_guard) return runner.KeepOff(watched, running, _guard, nowUtc);
        }
        finally { _pass.Release(); }
    }

    /// <summary>
    /// Hands <paramref name="record"/> back: out of the list first, then (once a keep-off pass in
    /// progress has finished) restored; back into the list if anything failed. Can block for seconds.
    /// </summary>
    public HandBackResult HandBack(TakeoverRecord record)
    {
        lock (_list) _active.Remove(record);
        _pass.Wait();
        HandBackResult result;
        try { result = runner.HandBack(record); }
        catch
        {
            Put(record);
            throw;
        }
        finally { _pass.Release(); }
        if (result.Errors.Count > 0) Put(record);
        return result;
    }

    public void Dispose() => _pass.Dispose();
}

/// <summary>
/// Windows Dynamic Lighting ("Use Dynamic Lighting on my devices"): Windows itself drives devices that
/// expose a HID LampArray endpoint (usage page 0x59), like the BlackWidow V4's MI_04, and fights OBSO's
/// own protocol on the same device. Windows keeps the switch in HKCU\Software\Microsoft\Lighting,
/// DWORD AmbientLightingEnabled (1 on, 0 off), and a per-device value of the same name under
/// Lighting\Devices\&lt;device interface path&gt;.
/// </summary>
public static class DynamicLighting
{
    /// <summary>Record id.</summary>
    public const string Id = "windows-dynamic-lighting";
    /// <summary>What the user knows it as.</summary>
    public const string Name = "Windows Dynamic Lighting";

    /// <summary>
    /// True if Windows' Dynamic Lighting drives <paramref name="entry"/>: the global switch is on and
    /// Windows has a LampArray endpoint for the device (a Devices subkey whose path holds its USB
    /// VID/PID) that isn't switched off on its own.
    /// </summary>
    /// <param name="entry">The device's database entry; only USB ids can match.</param>
    /// <param name="globalValue">AmbientLightingEnabled under Lighting, or null if missing.</param>
    /// <param name="devices">Each Lighting\Devices subkey name with its own AmbientLightingEnabled (null if missing).</param>
    public static bool Controls(DeviceEntry entry, int? globalValue, IEnumerable<(string Key, int? Enabled)> devices)
    {
        if (globalValue is not 1 || entry.Match.Usb is not { Count: > 0 } usb) return false;
        var ids = usb.Select(u => u.Split(':')).Where(p => p.Length == 2).Select(p => $"VID_{p[0]}&PID_{p[1]}").ToList();
        return devices.Any(d => ids.Any(id => d.Key.Contains(id, StringComparison.OrdinalIgnoreCase)) && d.Enabled is not 0);
    }
}
