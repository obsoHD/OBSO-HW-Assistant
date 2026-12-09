using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Fans;

namespace Obso.HwAssistant.Sdk.Tests;

/// <summary>A device whose first SetDuty blocks until the test releases it, like a stuck USB or ISA write.</summary>
sealed class StuckFans(int count) : IFanController, IDisposable
{
    public readonly ManualResetEventSlim InWrite = new(false);
    public readonly ManualResetEventSlim Release = new(false);
    int _calls, _restores;
    public int Calls => Volatile.Read(ref _calls);
    public int Restores => Volatile.Read(ref _restores);
    public IReadOnlyList<FanChannel> Fans { get; } = Enumerable.Range(0, count).Select(i => new FanChannel($"fan {i}", i)).ToArray();
    public bool TryReadRpm(Span<int> rpm) => true;
    public int TryReadTemperatures(Span<double> celsius) => 0;
    public void SetDuty(int fan, int percent)
    {
        if (Interlocked.Increment(ref _calls) == 1) { InWrite.Set(); Release.Wait(); }
    }
    public void RestoreAuto() => Interlocked.Increment(ref _restores);
    public void Dispose() { InWrite.Dispose(); Release.Dispose(); }
}

public class FanSafetyTests
{
    [Fact]
    public async Task Nothing_is_written_after_RestoreAll_even_by_a_tick_stuck_in_a_write()
    {
        var time = new ManualTime();
        using var dev = new StuckFans(2);
        using var c = new FanController(time: time) { RestoreLockWait = TimeSpan.FromMilliseconds(50) };
        c.Set("a", dev, 0, FanPresets.Silent, () => new TemperatureReading(40, time.Now));
        c.Set("b", dev, 1, FanPresets.Silent, () => new TemperatureReading(40, time.Now));
        var tick = Task.Run(c.Tick);
        Assert.True(dev.InWrite.Wait(TimeSpan.FromSeconds(5)));
        c.RestoreAll(); // the tick holds the lock: restores anyway after the wait
        Assert.True(dev.Restores >= 1);
        dev.Release.Set();
        await tick.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, dev.Calls); // fan b was not written after the release
        Assert.True(dev.Restores >= 2); // and the stuck write was handed back again once it finished
        c.Tick();
        Assert.Equal(1, dev.Calls);
    }

    [Fact]
    public void A_pump_curve_never_goes_below_70()
    {
        var c = new FanCurve([new(30, 20), new(80, 100)], FanCurve.PumpMinimumDuty);
        Assert.Equal(70, c.DutyAt(0));
        Assert.Equal(70, c.DutyAt(30));
        Assert.True(c.DutyAt(75) >= 70);
        Assert.Equal(70, FanPresets.Silent.WithFloor(FanCurve.PumpMinimumDuty).DutyAt(20));
        Assert.Throws<FanCurveException>(() => new FanCurve([new(30, 20), new(80, 100)], 10));
    }

    [Fact]
    public void Pump_presets_start_at_70_and_reach_full_speed_before_critical()
    {
        foreach (var p in FanPresets.Fixed)
        {
            var c = FanPresets.For(p, pump: true);
            Assert.True(c.Points.All(x => x.Duty >= FanCurve.PumpMinimumDuty), $"{p}");
            Assert.True(c.DutyAt(0) >= FanCurve.PumpMinimumDuty);
            Assert.Equal(100, c.DutyAt(80));
        }
    }

    [Fact]
    public void A_pump_follower_never_steps_below_70()
    {
        var f = new FanCurveFollower(new FanCurve([new(30, 20), new(80, 100)]), new FanTuning { MinimumDuty = FanCurve.PumpMinimumDuty });
        var t = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(70, f.Update(new(20, t), t));
        for (int i = 1; i < 30; i++)
        {
            t = t.AddSeconds(1);
            Assert.True(f.Update(new(20, t), t) >= 70);
        }
    }

    [Fact]
    public void The_controller_never_sends_a_pump_below_70_even_with_a_fan_curve()
    {
        var time = new ManualTime();
        var fans = new FakeFans(1);
        using var c = new FanController(time: time);
        double temp = 25;
        c.Set("pump", fans, 0, FanPresets.Silent, () => new TemperatureReading(temp, time.Now), FanCurve.PumpMinimumDuty);
        for (int i = 0; i < 20; i++) { c.Tick(); time.Advance(1); temp = 25 + i; }
        Assert.All(fans.Sent, s => Assert.True(s.Duty >= 70, $"sent {s.Duty}"));
        Assert.Equal(70, fans.Sent[0].Duty);
    }

    [Fact]
    public void Turning_a_fan_into_a_pump_raises_it_at_once()
    {
        var time = new ManualTime();
        var fans = new FakeFans(1);
        using var c = new FanController(time: time);
        c.Set("x", fans, 0, FanPresets.Silent, () => new TemperatureReading(30, time.Now));
        c.Tick();
        Assert.Equal(20, fans.Sent[^1].Duty);
        c.Set("x", fans, 0, FanPresets.Silent, () => new TemperatureReading(30, time.Now), FanCurve.PumpMinimumDuty);
        time.Advance(1); c.Tick();
        Assert.Equal(70, fans.Sent[^1].Duty);
    }

    [Fact]
    public void Pump_names_are_detected()
    {
        Assert.True(FanPresets.LooksLikePump("W_PUMP+"));
        Assert.True(FanPresets.LooksLikePump("AIO Pump"));
        Assert.True(FanPresets.LooksLikePump("aio"));
        Assert.False(FanPresets.LooksLikePump("Chassis Fan #1"));
        Assert.False(FanPresets.LooksLikePump(null));
    }

    [Fact]
    public void Idle_and_tick_time_are_reported()
    {
        var time = new ManualTime();
        var fans = new FakeFans(1);
        using var c = new FanController(time: time);
        Assert.True(c.IsIdle);
        Assert.Null(c.LastTickUtc);
        c.Set("x", fans, 0, FanPresets.Silent, () => new TemperatureReading(30, time.Now));
        Assert.False(c.IsIdle);
        c.Tick();
        Assert.NotNull(c.LastTickUtc);
        c.Remove("x");
        Assert.False(c.IsIdle); // still to be handed back
        c.Tick();
        Assert.True(c.IsIdle);
    }

    [Fact]
    public void The_thread_can_stop_and_start_again_and_its_last_tick_hands_back_queued_fans()
    {
        var mb = new FakeHeaders(1);
        using var c = new FanController { Interval = TimeSpan.FromMilliseconds(10) };
        c.Set("h", mb, 0, FanPresets.Silent, () => new TemperatureReading(40, DateTime.UtcNow));
        c.Start();
        Assert.True(SpinWait.SpinUntil(() => c.Status.Any(s => s.Duty is not null), TimeSpan.FromSeconds(5)));
        c.Remove("h");
        c.StopThread();
        Assert.True(SpinWait.SpinUntil(() => c.IsIdle, TimeSpan.FromSeconds(5)));
        Assert.Equal([0], mb.Released);
        c.Set("h", mb, 0, FanPresets.Silent, () => new TemperatureReading(40, DateTime.UtcNow));
        c.Start();
        Assert.True(SpinWait.SpinUntil(() => c.Status.Any(s => s.Duty is not null), TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void WaitPaused_returns_once_the_control_thread_handed_everything_back()
    {
        var mb = new FakeHeaders(1);
        using var c = new FanController { Interval = TimeSpan.FromSeconds(30) }; // only woken by Pause
        c.Set("h", mb, 0, FanPresets.Silent, () => new TemperatureReading(40, DateTime.UtcNow));
        c.Start();
        Assert.True(SpinWait.SpinUntil(() => c.LastTickUtc is not null, TimeSpan.FromSeconds(5)));
        c.Pause();
        Assert.True(c.WaitPaused(TimeSpan.FromSeconds(5)));
        Assert.Equal([0], mb.Released);
    }
}
