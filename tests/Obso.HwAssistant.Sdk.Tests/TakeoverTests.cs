using System.Text.Json;
using System.Text.Json.Serialization;
using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Sdk.Tests;

/// <summary>Taking devices over from other RGB software. Never touches real services: everything runs against fakes.</summary>
public class TakeoverTests
{
    static RgbApp App(string name) => RgbConflicts.Find(name)!;
    static readonly RgbApp Signal = App("signalrgb");
    static readonly RgbApp Asus = App("asus-aura");
    static readonly string[] Roots = [@"C:\Program Files", @"C:\Program Files (x86)"];

    /// <summary>A pretend Service Control Manager that logs every call.</summary>
    sealed class FakeServices : IServiceControl
    {
        public Dictionary<string, ServiceState> States { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Log { get; } = [];
        public ServiceState? Query(string name) => States.TryGetValue(name, out var s) ? s : null;
        public void StopService(string name) { Log.Add($"stop {name}"); States[name] = States[name] with { Running = false }; }
        public void StartService(string name) { Log.Add($"start {name}"); States[name] = States[name] with { Running = true }; }
        public void SetStart(string name, ServiceStart start)
        {
            Assert.True(start is ServiceStart.Automatic or ServiceStart.AutomaticDelayed or ServiceStart.Manual, "never Disabled");
            Log.Add($"set {name} {start}");
            States[name] = States[name] with { Start = start };
        }
    }

    sealed class FakeProcesses : IProcessControl
    {
        public List<RunningProcess> Running { get; } = [];
        public Dictionary<int, string> Paths { get; } = [];
        public List<string> Log { get; } = [];
        public IReadOnlyList<RunningProcess> List() => Running.ToList();
        public string? ExePath(int id) => Paths.GetValueOrDefault(id);
        public DateTime? StartTime(int id) => Running.FirstOrDefault(p => p.Id == id)?.StartTime;
        public bool Close(RunningProcess expected)
        {
            // Like the real one: re-read the id right before acting, refuse if it's another process now
            var now = Running.FirstOrDefault(p => p.Id == expected.Id);
            if (now is null) return true;
            if (!string.Equals(now.Name, expected.Name, StringComparison.OrdinalIgnoreCase)
                || (expected.StartTime is { } t && now.StartTime != t)) return false;
            Log.Add($"close {expected.Id}");
            Running.Remove(now);
            return true;
        }
        public void Launch(string exePath) => Log.Add($"launch {exePath}");
    }

    sealed class FakeSwitch(int? value) : IDynamicLightingSwitch
    {
        public int? Value { get; private set; } = value;
        public int? Read() => Value;
        public void Write(int value) => Value = value;
    }

    [Fact]
    public void Armoury_crate_alone_is_not_a_conflict_but_its_lighting_parts_are()
    {
        // What our rig runs with Aura's lighting stopped: the suite isn't fighting over anything
        Assert.Empty(RgbConflicts.Running(["ArmouryCrate.Service", "ArmouryCrate.UserSessionHelper", "ArmourySocketServer", "ArmourySwAgent", "asus_framework", "AuraWallpaperService"]));
        Assert.Equal([Asus], RgbConflicts.Running(["ArmouryCrate.Service", "LightingService"]));
        Assert.Equal([Asus], RgbConflicts.Running(["Aac3572MbHal_x86.exe"]));
        Assert.Equal([Asus], RgbConflicts.Running(["AacKingstonDramHal_x64"]));
        // Razer's launcher, login and game booster don't drive lighting
        Assert.Empty(RgbConflicts.Running(["Razer Central", "RazerCentralService", "razer_elevation_service", "RazerCortex", "GameManagerService3"]));
        // Gigabyte's updater isn't its lighting
        Assert.Empty(RgbConflicts.Running(["GigabyteUpdateService"]));
    }

    [Fact]
    public void Wildcards_match_only_their_pattern()
    {
        Assert.True(RgbConflicts.NameMatches("Aac*Hal_x86", "Aac3572DramHal_x86"));
        Assert.True(RgbConflicts.NameMatches("Aac*Hal_x86", "aac3572mbhal_x86.EXE"));
        Assert.False(RgbConflicts.NameMatches("Aac*Hal_x86", "AacHal_x86")); // * needs at least one character
        Assert.False(RgbConflicts.NameMatches("Aac*Hal_x86", "Aac3572MbHal_x64"));
        Assert.False(RgbConflicts.NameMatches("Aac*Hal_x86", "XAac3572MbHal_x86"));
        Assert.False(RgbConflicts.NameMatches("iCUE", "iCUE2"));
    }

    [Fact]
    public void Every_known_app_has_consistent_allow_lists()
    {
        foreach (var app in RgbConflicts.Known)
        {
            Assert.True(app.CanTakeOver, $"{app.Name}: nothing to take over");
            Assert.False(string.IsNullOrWhiteSpace(app.Untouched), $"{app.Name}: the dialog must say what isn't touched");
            // Whatever is closed must count as a lighting component, or closing it wouldn't free anything
            foreach (var c in app.Close)
                Assert.Contains(c, app.Processes);
            foreach (var s in app.Services)
                Assert.DoesNotContain('*', s);
            // Unverified names must be names from the lists, so the docs stay honest
            foreach (var u in app.Unverified)
                Assert.True(app.Services.Contains(u) || app.Processes.Contains(u), $"{app.Name}: {u} isn't in its lists");
        }
        // Records are keyed on ids: stable, unique, never a display name
        Assert.Equal(RgbConflicts.Known.Count, RgbConflicts.Known.Select(a => a.Id).Distinct().Count());
        Assert.All(RgbConflicts.Known, a => Assert.Matches("^[a-z0-9-]+$", a.Id));
        Assert.Null(RgbConflicts.Find("SignalRGB"));
        Assert.Equal("SignalRGB", new TakeoverRecord { App = "signalrgb" }.DisplayName);
        Assert.Equal(DynamicLighting.Name, new TakeoverRecord { App = DynamicLighting.Id }.DisplayName);
        // Names seen on a real PC
        Assert.DoesNotContain("SignalRgb.Service", Signal.Unverified);
        Assert.DoesNotContain("LightingService", Asus.Unverified);
        Assert.DoesNotContain("ArmouryCrateService", Asus.Services);
    }

    [Fact]
    public void Plan_takes_only_allow_listed_items_and_records_the_original_start_type()
    {
        var svc = new FakeServices();
        svc.States["SignalRgb.Service"] = new(true, ServiceStart.Automatic);
        svc.States["ArmouryCrateService"] = new(true, ServiceStart.Automatic); // not SignalRGB's: never in its plan
        var running = new[] { new RunningProcess(1, "SignalRgb"), new RunningProcess(2, "explorer"), new RunningProcess(3, "SignalRgbService"), new RunningProcess(4, "SignalRgbLauncher") };

        var plan = TakeoverPlan.Build(Signal, svc.Query, running);

        var s = Assert.Single(plan.Services);
        Assert.Equal("SignalRgb.Service", s.Name);
        Assert.True(s.Running);
        Assert.True(s.SetManual);
        Assert.Equal(ServiceStart.Automatic, s.OriginalStart);
        // The service's own process isn't closed: it goes when the service is stopped
        Assert.Equal([1, 4], plan.Processes.Select(p => p.Id));
        Assert.All(plan.Describe(), l => Assert.EndsWith(".", l));
        Assert.Contains(plan.Describe(), l => l.Contains("\"SignalRgb.Service\"", StringComparison.Ordinal) && l.Contains("Manual", StringComparison.Ordinal));
    }

    [Fact]
    public void Plan_skips_services_that_are_missing_disabled_or_already_off()
    {
        var svc = new FakeServices();
        svc.States["LightingService"] = new(false, ServiceStart.Manual);
        Assert.True(TakeoverPlan.Build(Asus, svc.Query, []).IsEmpty);
        svc.States["LightingService"] = new(true, ServiceStart.Disabled);
        Assert.True(TakeoverPlan.Build(Asus, svc.Query, []).IsEmpty);
        svc.States.Clear();
        Assert.True(TakeoverPlan.Build(Asus, svc.Query, []).IsEmpty);
        // Stopped but Automatic (our rig today): set to Manual so it doesn't come back at boot, no stop
        svc.States["LightingService"] = new(false, ServiceStart.Automatic);
        var s = Assert.Single(TakeoverPlan.Build(Asus, svc.Query, []).Services);
        Assert.False(s.Running);
        Assert.True(s.SetManual);
    }

    [Fact]
    public void Taking_over_twice_keeps_the_first_original_and_then_has_nothing_to_do()
    {
        var svc = new FakeServices();
        var procs = new FakeProcesses();
        svc.States["SignalRgb.Service"] = new(true, ServiceStart.AutomaticDelayed);
        procs.Running.Add(new(7, "SignalRgb"));
        procs.Paths[7] = @"C:\Program Files\WhirlwindFX\SignalRgb\SignalRgb.exe";
        var runner = new TakeoverRunner(svc, procs);

        var plan = TakeoverPlan.Build(Signal, svc.Query, procs.List());
        var record = TakeoverRecord.For(plan, null, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), procs.ExePath, Roots);
        Assert.Empty(runner.Execute(plan));
        Assert.Equal(new ServiceState(false, ServiceStart.Manual), svc.States["SignalRgb.Service"]);

        // Again, now that it's Manual and stopped: nothing left to do
        var again = TakeoverPlan.Build(Signal, svc.Query, procs.List(), record);
        Assert.True(again.IsEmpty);

        // The suite set itself back to Automatic and started again: a new takeover still records the first original
        svc.States["SignalRgb.Service"] = new(true, ServiceStart.Automatic);
        var third = TakeoverPlan.Build(Signal, svc.Query, procs.List(), record);
        Assert.Equal(ServiceStart.AutomaticDelayed, Assert.Single(third.Services).OriginalStart);
        var merged = TakeoverRecord.For(third, record, DateTime.UtcNow, procs.ExePath, Roots);
        var taken = Assert.Single(merged.Services);
        Assert.Equal(ServiceStart.AutomaticDelayed, taken.OriginalStart);
        Assert.True(taken.WasRunning);
        Assert.Equal(record.TakenUtc, merged.TakenUtc);
        Assert.Equal(@"C:\Program Files\WhirlwindFX\SignalRgb\SignalRgb.exe", Assert.Single(merged.Processes).ExePath);
    }

    [Fact]
    public void Execute_closes_programs_before_touching_services_and_never_disables()
    {
        var svc = new FakeServices();
        var procs = new FakeProcesses();
        svc.States["SignalRgb.Service"] = new(true, ServiceStart.Automatic);
        procs.Running.Add(new(5, "SignalRgb"));
        var plan = TakeoverPlan.Build(Signal, svc.Query, procs.List());
        new TakeoverRunner(svc, procs).Execute(plan);
        Assert.Equal(["close 5"], procs.Log);
        Assert.Equal(["set SignalRgb.Service Manual", "stop SignalRgb.Service"], svc.Log);
    }

    [Fact]
    public void Execute_refuses_anything_a_tampered_plan_adds()
    {
        var svc = new FakeServices();
        var procs = new FakeProcesses();
        svc.States["WinDefend"] = new(true, ServiceStart.Automatic);
        var plan = new TakeoverPlan(Signal, [new ServiceTakeover("WinDefend", true, ServiceStart.Automatic, ServiceStart.Automatic)], [new RunningProcess(9, "explorer")]);
        new TakeoverRunner(svc, procs).Execute(plan);
        Assert.Empty(svc.Log);
        Assert.Empty(procs.Log);
    }

    [Fact]
    public void Hand_back_restores_start_types_first_then_starts_what_was_running()
    {
        var svc = new FakeServices();
        svc.States["Razer Synapse Service"] = new(false, ServiceStart.Manual);
        svc.States["Razer Chroma SDK Service"] = new(false, ServiceStart.Manual);
        svc.States["Razer Chroma SDK Server"] = new(false, ServiceStart.Manual);
        var record = new TakeoverRecord
        {
            App = "razer-synapse",
            Services =
            [
                new() { Name = "Razer Synapse Service", OriginalStart = ServiceStart.Automatic, WasRunning = true },
                new() { Name = "Razer Chroma SDK Service", OriginalStart = ServiceStart.AutomaticDelayed, WasRunning = true },
                new() { Name = "Razer Chroma SDK Server", OriginalStart = ServiceStart.Manual, WasRunning = false },
            ],
            Processes = [new() { Name = "RazerAppEngine", ExePath = @"C:\Program Files\Razer\RazerAppEngine\RazerAppEngine.exe" }],
        };
        var result = new TakeoverRunner(svc, new FakeProcesses(), null, Roots).HandBack(record);
        Assert.Empty(result.Errors);
        Assert.Equal(
        [
            "set Razer Synapse Service Automatic",
            "set Razer Chroma SDK Service AutomaticDelayed",
            "start Razer Synapse Service",
            "start Razer Chroma SDK Service",
        ], svc.Log);
        Assert.Equal(@"C:\Program Files\Razer\RazerAppEngine\RazerAppEngine.exe", result.Relaunch);
    }

    [Fact]
    public void Hand_back_ignores_tampered_records()
    {
        var svc = new FakeServices();
        svc.States["WinDefend"] = new(false, ServiceStart.Manual);
        svc.States["SignalRgb.Service"] = new(false, ServiceStart.Manual);
        var record = new TakeoverRecord
        {
            App = "signalrgb",
            Services =
            [
                new() { Name = "WinDefend", OriginalStart = ServiceStart.Automatic, WasRunning = true },
                new() { Name = "SignalRgb.Service", OriginalStart = ServiceStart.Disabled, WasRunning = false },
            ],
            Processes = [new() { Name = "SignalRgb", ExePath = @"C:\Windows\System32\cmd.exe" }],
        };
        var result = new TakeoverRunner(svc, new FakeProcesses(), null, Roots).HandBack(record);
        Assert.Empty(svc.Log);
        Assert.Null(result.Relaunch);
    }

    [Fact]
    public void Dynamic_lighting_is_handed_back_to_its_recorded_value()
    {
        var sw = new FakeSwitch(0);
        new TakeoverRunner(new FakeServices(), new FakeProcesses(), sw).HandBack(new TakeoverRecord { App = DynamicLighting.Id, DynamicLightingWas = 1 });
        Assert.Equal(1, sw.Value);
    }

    [Fact]
    public void Keep_off_stops_returning_items_at_most_once_per_30_seconds()
    {
        var svc = new FakeServices();
        var procs = new FakeProcesses();
        svc.States["LightingService"] = new(true, ServiceStart.Manual); // Armoury Crate started it again
        var record = new TakeoverRecord { App = Asus.Id, Services = [new() { Name = "LightingService", OriginalStart = ServiceStart.Automatic, WasRunning = true }] };
        var runner = new TakeoverRunner(svc, procs);
        var guard = new KeepOffGuard();
        var t0 = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var running = new List<RunningProcess> { new(10, "Aac3572MbHal_x86"), new(11, "Aac3572MbHal_x86"), new(12, "ArmouryCrate.Service") };
        procs.Running.AddRange(running);

        var done = runner.KeepOff([record], running, guard, t0);
        Assert.Equal(["stop LightingService"], svc.Log);
        Assert.Equal(["close 10", "close 11"], procs.Log); // both helpers, never Armoury Crate's own service
        Assert.Equal(2, done.Count);

        // Back again 15 s later: left alone until 30 s have passed
        svc.States["LightingService"] = new(true, ServiceStart.Automatic);
        Assert.Empty(runner.KeepOff([record], running, guard, t0.AddSeconds(15)));
        Assert.Single(svc.Log);
        Assert.Equal(2, procs.Log.Count);

        Assert.NotEmpty(runner.KeepOff([record], running, guard, t0.AddSeconds(31)));
        Assert.Equal(["stop LightingService", "set LightingService Manual", "stop LightingService"], svc.Log);
    }

    [Fact]
    public void Keep_off_guard_limits_each_item_separately()
    {
        var guard = new KeepOffGuard(TimeSpan.FromSeconds(30));
        var t = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.True(guard.TryAct("a", t));
        Assert.True(guard.TryAct("b", t));
        Assert.False(guard.TryAct("A", t.AddSeconds(29)));
        Assert.True(guard.TryAct("a", t.AddSeconds(30)));
        // The clock went back (time zone sync): don't stay blocked
        Assert.True(guard.TryAct("b", t.AddSeconds(-60)));
    }

    static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter() } };

    [Fact]
    public void Records_round_trip_through_settings_json()
    {
        var list = new List<TakeoverRecord>
        {
            new()
            {
                App = "signalrgb", TakenUtc = new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc),
                Services = [new() { Name = "SignalRgb.Service", OriginalStart = ServiceStart.AutomaticDelayed, WasRunning = true }],
                Processes = [new() { Name = "SignalRgb", ExePath = @"C:\Program Files\WhirlwindFX\SignalRgb\SignalRgb.exe" }],
            },
            new() { App = DynamicLighting.Id, DynamicLightingWas = 1 },
        };
        var text = JsonSerializer.Serialize(list, Json);
        Assert.Contains("\"AutomaticDelayed\"", text, StringComparison.Ordinal);
        var back = Takeovers.Repair(JsonSerializer.Deserialize<List<TakeoverRecord?>>(text, Json), Roots);
        Assert.Equal(2, back.Count);
        Assert.Equal(list[0].TakenUtc, back[0].TakenUtc);
        Assert.Equal(ServiceStart.AutomaticDelayed, back[0].Services[0].OriginalStart);
        Assert.True(back[0].Services[0].WasRunning);
        Assert.Equal(list[0].Processes[0].ExePath, back[0].Processes[0].ExePath);
        Assert.Equal(1, back[1].DynamicLightingWas);
    }

    [Fact]
    public void Repair_fixes_nulls_and_drops_everything_outside_the_allow_lists()
    {
        Assert.Empty(Takeovers.Repair(null, Roots));
        var text = """
        [
          null,
          { "app": "signalrgb", "services": null, "processes": null },
          { "app": "SignalRGB", "services": [ { "name": "SignalRgb.Service", "originalStart": "Automatic" } ] },
          { "app": "Totally Legit", "services": [ { "name": "WinDefend", "originalStart": "Automatic" } ] },
          { "app": "asus-aura",
            "services": [ null, { "name": "ArmouryCrateService", "originalStart": "Automatic" }, { "name": "LightingService", "originalStart": "Disabled" },
                          { "name": "lightingservice", "originalStart": "Automatic", "wasRunning": true }, { "name": "LightingService", "originalStart": "Manual" } ],
            "processes": [ { "name": "Aac*Hal_x86" }, { "name": "Aac3572MbHal_x86", "exePath": "C:\\Windows\\System32\\cmd.exe" }, { "name": "cmd" } ] },
          { "app": "asus-aura", "services": [ { "name": "LightingService", "originalStart": "Manual" } ] },
          { "app": "corsair-icue", "processes": [ { "name": "iCUE", "exePath": "\\\\evil\\share\\iCUE.exe" }, { "name": "iCUEDevicePluginHost", "exePath": "C:\\Program Files\\Corsair\\..\\..\\Windows\\iCUEDevicePluginHost.exe" } ] },
          { "app": "windows-dynamic-lighting", "dynamicLightingWas": 7 }
        ]
        """;
        var fixedUp = Takeovers.Repair(JsonSerializer.Deserialize<List<TakeoverRecord?>>(text, Json), Roots);
        Assert.Equal(["asus-aura", "corsair-icue"], fixedUp.Select(r => r.App)); // display names aren't ids
        var asus = fixedUp[0];
        var s = Assert.Single(asus.Services);
        Assert.Equal(ServiceStart.Automatic, s.OriginalStart); // the first valid entry wins
        Assert.True(s.WasRunning);
        var p = Assert.Single(asus.Processes);
        Assert.Equal("Aac3572MbHal_x86", p.Name);
        Assert.Null(p.ExePath); // helpers are never relaunched, and cmd.exe isn't one anyway
        Assert.All(fixedUp[1].Processes, x => Assert.Null(x.ExePath));
    }

    [Fact]
    public void Only_plain_paths_under_the_install_roots_may_be_relaunched()
    {
        var icue = App("corsair-icue");
        bool Safe(string name, string path) => Takeovers.IsSafeExePath(icue, name, path, Roots);
        Assert.True(Safe("iCUE", @"C:\Program Files\Corsair\Corsair iCUE5 Software\iCUE.exe"));
        Assert.True(Safe("iCUE", @"C:\Program Files (x86)\Corsair\iCUE.exe"));
        Assert.True(Safe("iCUE", @"c:\program files\Corsair\iCUE.exe"));
        Assert.False(Safe("iCUE", @"C:\ProgramData\Corsair\iCUE.exe")); // anyone can create folders there
        Assert.False(Safe("iCUE", @"C:\Users\me\AppData\Local\Corsair\iCUE.exe")); // user-writable: not a root
        Assert.False(Safe("iCUE", @"C:\Program FilesX\iCUE.exe")); // prefix of a root isn't the root
        Assert.False(Safe("iCUE", @"C:\Program Files\iCUE.exe.bat"));
        Assert.False(Safe("iCUE", @"iCUE.exe"));
        Assert.False(Safe("iCUE", @"\\server\share\iCUE.exe"));
        Assert.False(Safe("iCUE", @"C:\Program Files\..\Temp\iCUE.exe"));
        Assert.False(Safe("iCUE", @"C:\Program Files\.\Corsair\iCUE.exe"));
        Assert.False(Safe("iCUE", "C:\\Program Files\\Corsair\\iCUE.exe\" --evil"));
        Assert.False(Safe("iCUE", @"C:\Program Files\a,b\iCUE.exe"));
        Assert.False(Safe("iCUE", @"C:\Program Files\a;b\iCUE.exe"));
        Assert.False(Safe("iCUE", @"C:\Program Files\%TEMP%\iCUE.exe"));
        Assert.False(Safe("iCUE", @"C:\Program Files\it's\iCUE.exe"));
        Assert.False(Safe("iCUE", @"C:\Program Files/Corsair/iCUE.exe"));
        Assert.False(Safe("iCUE", @"C:\Program Files\Corsair \iCUE.exe"));
        Assert.False(Safe("explorer", @"C:\Program Files\explorer.exe"));
        Assert.False(Takeovers.IsSafeExePath(icue, "iCUE", @"C:\Program Files\Corsair\iCUE.exe", []));
        Assert.False(Takeovers.IsSafeExePath(Asus, "Aac3572MbHal_x86", @"C:\Program Files\ASUS\Aac3572MbHal_x86.exe", Roots));
    }

    [Fact]
    public void A_process_id_that_now_belongs_to_another_program_is_never_closed()
    {
        var svc = new FakeServices();
        var procs = new FakeProcesses();
        var started = new DateTime(2026, 12, 9, 8, 0, 0, DateTimeKind.Utc);
        procs.Running.Add(new(5, "SignalRgb", started));
        var plan = TakeoverPlan.Build(Signal, svc.Query, procs.List());
        // The dialog stayed open; SignalRGB exited and Windows gave its id to something else
        procs.Running.Clear();
        procs.Running.Add(new(5, "explorer", started.AddMinutes(3)));
        var errors = new TakeoverRunner(svc, procs).Execute(plan);
        Assert.Empty(procs.Log);
        Assert.Single(errors);
        // Same name but a newer start time: also another process
        procs.Running.Clear();
        procs.Running.Add(new(5, "SignalRgb", started.AddMinutes(3)));
        new TakeoverRunner(svc, procs).Execute(plan);
        Assert.Empty(procs.Log);
        Assert.Equal(started.AddMinutes(3), procs.StartTime(5));
    }

    [Fact]
    public void After_confirming_only_what_was_shown_is_done()
    {
        var svc = new FakeServices();
        svc.States["Razer Synapse Service"] = new(true, ServiceStart.Automatic);
        var synapse = App("razer-synapse");
        var shown = TakeoverPlan.Build(synapse, svc.Query, [new RunningProcess(1, "RazerAppEngine")]);
        // While the dialog was open: another service started, the app restarted with a new id
        svc.States["Razer Chroma SDK Service"] = new(true, ServiceStart.Automatic);
        var fresh = TakeoverPlan.Build(synapse, svc.Query, [new RunningProcess(2, "RazerAppEngine"), new RunningProcess(3, "RazerSynapse")]);
        var run = fresh.Within(shown);
        Assert.Equal(["Razer Synapse Service"], run.Services.Select(x => x.Name));
        Assert.Equal([2], run.Processes.Select(p => p.Id));
    }

    [Fact]
    public void Hand_back_leaves_a_service_the_user_disabled_since()
    {
        var svc = new FakeServices();
        svc.States["LightingService"] = new(false, ServiceStart.Disabled);
        var record = new TakeoverRecord { App = Asus.Id, Services = [new() { Name = "LightingService", OriginalStart = ServiceStart.Automatic, WasRunning = true }] };
        Assert.Empty(new TakeoverRunner(svc, new FakeProcesses()).HandBack(record).Errors);
        Assert.Empty(svc.Log);
    }

    [Fact]
    public void Dynamic_lighting_is_left_alone_if_the_user_changed_it_since()
    {
        var sw = new FakeSwitch(1); // the user turned it back on themselves
        new TakeoverRunner(new FakeServices(), new FakeProcesses(), sw).HandBack(new TakeoverRecord { App = DynamicLighting.Id, DynamicLightingWas = 1 });
        Assert.Equal(1, sw.Value);
        var off = new FakeSwitch(null); // gone
        new TakeoverRunner(new FakeServices(), new FakeProcesses(), off).HandBack(new TakeoverRecord { App = DynamicLighting.Id, DynamicLightingWas = 1 });
        Assert.Null(off.Value);
    }

    /// <summary>A service control that runs a callback while a service is being started.</summary>
    sealed class HookedServices(FakeServices inner, Action<string> onStart) : IServiceControl
    {
        public ServiceState? Query(string name) => inner.Query(name);
        public void StopService(string name) => inner.StopService(name);
        public void StartService(string name) { onStart(name); inner.StartService(name); }
        public void SetStart(string name, ServiceStart start) => inner.SetStart(name, start);
    }

    [Fact]
    public void Keep_off_never_sees_a_record_while_it_is_being_handed_back()
    {
        var inner = new FakeServices();
        inner.States["SignalRgb.Service"] = new(false, ServiceStart.Manual);
        TakeoverSet? set = null;
        var keptOffDuring = new List<string>();
        var svc = new HookedServices(inner, _ =>
        {
            // The guard's background pass, right in the middle of the hand-back (another thread in the app)
            var t = Task.Run(() => set!.KeepOff([], DateTime.UtcNow));
            Assert.True(t.Wait(TimeSpan.FromSeconds(5)), "keep-off must not wait for the hand-back");
            keptOffDuring.AddRange(t.Result);
            Assert.Empty(set!.Snapshot());
        });
        set = new TakeoverSet(new TakeoverRunner(svc, new FakeProcesses()));
        var record = new TakeoverRecord { App = Signal.Id, Services = [new() { Name = "SignalRgb.Service", OriginalStart = ServiceStart.Automatic, WasRunning = true }] };
        set.Reset([record]);
        Assert.True(set.HasWatched);

        var result = set.HandBack(record);
        Assert.Empty(result.Errors);
        Assert.Empty(keptOffDuring); // the service it just started wasn't stopped again
        Assert.Equal(["set SignalRgb.Service Automatic", "start SignalRgb.Service"], inner.Log);
        Assert.Empty(set.Snapshot());
    }

    /// <summary>A service control whose stop blocks until released.</summary>
    sealed class BlockingStop(FakeServices inner) : IServiceControl
    {
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();
        public ServiceState? Query(string name) => inner.Query(name);
        public void StopService(string name) { Entered.Set(); Release.Wait(TimeSpan.FromSeconds(10)); inner.StopService(name); }
        public void StartService(string name) => inner.StartService(name);
        public void SetStart(string name, ServiceStart start) => inner.SetStart(name, start);
    }

    [Fact]
    public async Task Adding_a_record_never_waits_for_a_keep_off_pass()
    {
        var inner = new FakeServices();
        inner.States["SignalRgb.Service"] = new(true, ServiceStart.Manual);
        var svc = new BlockingStop(inner);
        using var set = new TakeoverSet(new TakeoverRunner(svc, new FakeProcesses()));
        set.Reset([new TakeoverRecord { App = Signal.Id, Services = [new() { Name = "SignalRgb.Service", OriginalStart = ServiceStart.Automatic, WasRunning = true }] }]);
        var pass = Task.Run(() => set.KeepOff([], DateTime.UtcNow));
        try
        {
            Assert.True(svc.Entered.Wait(TimeSpan.FromSeconds(5)), "the pass should be stopping the service");
            // What the UI thread does on a takeover or Dynamic Lighting: must return at once
            var put = Task.Run(() =>
            {
                set.Put(new TakeoverRecord { App = DynamicLighting.Id, DynamicLightingWas = 1 });
                return set.Snapshot().Count;
            });
            Assert.Equal(2, await put.WaitAsync(TimeSpan.FromSeconds(2))); // throws TimeoutException if Put waited for the pass
            Assert.True(set.HasWatched);
        }
        finally { svc.Release.Set(); }
        Assert.Single(await pass);
    }

    /// <summary>Service control whose start always fails.</summary>
    sealed class FailingStart(FakeServices inner) : IServiceControl
    {
        public ServiceState? Query(string name) => inner.Query(name);
        public void StopService(string name) => inner.StopService(name);
        public void StartService(string name) => throw new InvalidOperationException("access denied");
        public void SetStart(string name, ServiceStart start) => inner.SetStart(name, start);
    }

    [Fact]
    public void A_failed_hand_back_keeps_the_record_so_it_can_be_retried()
    {
        var inner = new FakeServices();
        inner.States["SignalRgb.Service"] = new(false, ServiceStart.Manual);
        var set = new TakeoverSet(new TakeoverRunner(new FailingStart(inner), new FakeProcesses()));
        var record = new TakeoverRecord { App = Signal.Id, Services = [new() { Name = "SignalRgb.Service", OriginalStart = ServiceStart.Automatic, WasRunning = true }] };
        set.Reset([record]);
        var result = set.HandBack(record);
        Assert.Single(result.Errors);
        Assert.Same(record, Assert.Single(set.Snapshot()));
    }

    [Fact]
    public void Dynamic_lighting_counts_only_for_devices_with_an_endpoint_that_is_on()
    {
        var keyboard = new DeviceEntry { Vendor = "Razer", Match = new DeviceMatch { Usb = ["1532:0287"] } };
        var mouse = new DeviceEntry { Vendor = "Razer", Match = new DeviceMatch { Usb = ["1532:0099"] } };
        var board = new DeviceEntry { Vendor = "ASRock", Match = new DeviceMatch { Board = new BoardMatch { Maker = "ASRock" } } };
        const string Key = @"HID#VID_1532&PID_0287&MI_04#8&2bb25de9&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";

        Assert.True(DynamicLighting.Controls(keyboard, 1, [(Key, 1)]));
        Assert.True(DynamicLighting.Controls(keyboard, 1, [(Key.ToLowerInvariant(), null)]));
        Assert.False(DynamicLighting.Controls(keyboard, 1, [(Key, 0)])); // switched off for this device (our rig)
        Assert.False(DynamicLighting.Controls(keyboard, 0, [(Key, 1)])); // switched off globally
        Assert.False(DynamicLighting.Controls(keyboard, null, [(Key, 1)]));
        Assert.False(DynamicLighting.Controls(mouse, 1, [(Key, 1)])); // no LampArray endpoint
        Assert.False(DynamicLighting.Controls(board, 1, [(Key, 1)]));
    }
}
