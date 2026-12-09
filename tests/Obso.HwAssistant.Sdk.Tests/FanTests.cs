using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Fans;

namespace Obso.HwAssistant.Sdk.Tests;

sealed class ManualTime : TimeProvider
{
    public DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(double seconds) => Now = Now.AddSeconds(seconds);
}

sealed class FakeFans(int count) : IFanController
{
    public List<(int Fan, int Duty)> Sent { get; } = [];
    public int Restores;
    public bool Broken;
    public bool NotSupported;
    public IReadOnlyList<FanChannel> Fans { get; } = Enumerable.Range(0, count).Select(i => new FanChannel($"fan {i}", i)).ToArray();
    public bool TryReadRpm(Span<int> rpm) { rpm.Fill(1000); return true; }
    public int TryReadTemperatures(Span<double> celsius) => 0;
    public void SetDuty(int fan, int percent)
    {
        if (NotSupported) throw new NotSupportedException("not yet");
        if (Broken) throw new IOException("unplugged");
        Sent.Add((fan, percent));
    }
    public void RestoreAuto() => Restores++;
}

sealed class FakeHeaders(int count) : IFanController, IFanChannelRelease
{
    public List<int> Released { get; } = [];
    public int WholeRestores;
    public Dictionary<int, int> Duty { get; } = [];
    public IReadOnlyList<FanChannel> Fans { get; } = Enumerable.Range(0, count).Select(i => new FanChannel($"header {i}", i)).ToArray();
    public bool TryReadRpm(Span<int> rpm) => true;
    public int TryReadTemperatures(Span<double> celsius) => 0;
    public void SetDuty(int fan, int percent) => Duty[fan] = percent;
    public void RestoreAuto() => WholeRestores++;
    public void RestoreAuto(int fan) { Released.Add(fan); Duty.Remove(fan); }
}

public class FanCurveTests
{
    [Fact]
    public void Duty_is_linear_between_points_and_clamped_outside()
    {
        var c = new FanCurve([new(70, 80), new(30, 30), new(50, 40)]); // unsorted on purpose
        Assert.Equal(30, c.DutyAt(10));
        Assert.Equal(30, c.DutyAt(30));
        Assert.Equal(35, c.DutyAt(40), 6);
        Assert.Equal(60, c.DutyAt(60), 6);
        Assert.Equal(80, c.DutyAt(70));
        Assert.Equal(80, c.DutyAt(105));
        Assert.Equal([30.0, 50, 70], c.Points.Select(p => p.Celsius));
    }

    [Fact]
    public void Duty_never_goes_below_the_floor_and_never_falls_as_it_gets_hotter()
    {
        var c = new FanCurve([new(30, 0), new(50, 60), new(60, 40), new(80, 100)]);
        Assert.Equal(FanCurve.MinimumDuty, c.DutyAt(20));
        Assert.Equal(60, c.DutyAt(55)); // the 40 % point was raised to 60
        for (double t = 0; t < 110; t += 0.5) Assert.True(c.DutyAt(t + 0.5) >= c.DutyAt(t));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    public void Point_count_must_be_2_to_8(int n)
    {
        var pts = Enumerable.Range(0, n).Select(i => new FanCurvePoint(20.0 + i * 5.0, 50));
        Assert.Throws<FanCurveException>(() => new FanCurve(pts));
    }

    [Fact]
    public void Bad_points_are_rejected()
    {
        Assert.Throws<FanCurveException>(() => new FanCurve([new(40, 30), new(40.5, 50)]));
        Assert.Throws<FanCurveException>(() => new FanCurve([new(double.NaN, 30), new(50, 50)]));
        Assert.Throws<FanCurveException>(() => new FanCurve([new(40, 30), new(150, 50)]));
        Assert.Throws<FanCurveException>(() => new FanCurve([new(40, -5), new(50, 50)]));
        Assert.Throws<FanCurveException>(() => new FanCurve([new(40, 30), new(50, 101)]));
    }

    [Fact]
    public void A_missing_temperature_means_full_speed() => Assert.Equal(100, FanPresets.Silent.DutyAt(double.NaN));

    [Fact]
    public void Presets_are_valid_rising_and_reach_full_speed_before_the_critical_threshold()
    {
        foreach (var p in FanPresets.Fixed)
        {
            var c = FanPresets.For(p);
            Assert.InRange(c.Points.Count, FanCurve.MinPoints, FanCurve.MaxPoints);
            Assert.True(c.DutyAt(0) >= FanCurve.MinimumDuty, $"{p} floor");
            Assert.Equal(100, c.DutyAt(85));
            Assert.True(c.Points[^1].Celsius < FanTuning.Default.CriticalCelsius, $"{p} reaches 100 % before critical");
        }
        // Ordered: a quieter preset is never faster than a louder one
        for (double t = 20; t <= 90; t += 1)
        {
            Assert.True(FanPresets.Silent.DutyAt(t) <= FanPresets.Balanced.DutyAt(t), $"silent ≤ balanced at {t}");
            Assert.True(FanPresets.Balanced.DutyAt(t) <= FanPresets.Performance.DutyAt(t), $"balanced ≤ performance at {t}");
        }
        Assert.Same(FanPresets.Balanced, FanPresets.For(FanPreset.Custom));
    }
}

public class FanFollowerTests
{
    static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    static readonly FanCurve Line = new([new(30, 20), new(80, 100)]); // 1.6 % per °C

    static TemperatureReading At(double c, DateTime t) => new(c, t);

    [Fact]
    public void First_good_reading_jumps_straight_to_the_curve()
    {
        var f = new FanCurveFollower(Line);
        Assert.Equal(52, f.Update(At(50, T0), T0)!.Value, 6);
        Assert.True(f.Armed);
        Assert.Equal(FanSafety.None, f.Safety);
    }

    [Fact]
    public void Rises_at_most_10_percent_per_second_and_falls_at_most_5()
    {
        var f = new FanCurveFollower(Line);
        f.Update(At(30, T0), T0); // 20 %
        var t = T0.AddSeconds(1);
        Assert.Equal(30, f.Update(At(80, t), t)!.Value, 6);
        t = t.AddSeconds(1);
        Assert.Equal(40, f.Update(At(80, t), t)!.Value, 6);
        for (int i = 0; i < 10; i++) { t = t.AddSeconds(1); f.Update(At(80, t), t); }
        Assert.Equal(100, f.Duty, 6);
        t = t.AddSeconds(1);
        Assert.Equal(95, f.Update(At(30, t), t)!.Value, 6);
        t = t.AddSeconds(1);
        Assert.Equal(90, f.Update(At(30, t), t)!.Value, 6);
    }

    [Fact]
    public void A_stalled_tick_does_not_let_the_fan_plunge()
    {
        var f = new FanCurveFollower(Line);
        f.Update(At(80, T0), T0);
        var t = T0.AddSeconds(60);
        Assert.Equal(90, f.Update(At(30, t), t)!.Value, 6); // as if only MaxStep (2 s) had passed
    }

    [Fact]
    public void Speed_drops_only_after_the_temperature_falls_2_degrees_below_the_point_that_raised_it()
    {
        var tuning = new FanTuning { MaxFallPerSecond = 100, MaxRisePerSecond = 100 }; // isolate hysteresis
        var f = new FanCurveFollower(Line, tuning);
        var t = T0;
        f.Update(At(60, t), t);
        Assert.Equal(68, f.Duty, 6);
        t = t.AddSeconds(1); f.Update(At(59, t), t);
        Assert.Equal(68, f.Duty, 6);
        t = t.AddSeconds(1); f.Update(At(58, t), t);
        Assert.Equal(68, f.Duty, 6);
        t = t.AddSeconds(1); f.Update(At(57, t), t);
        Assert.Equal(Line.DutyAt(59), f.Duty, 6); // follows the curve 2 °C behind on the way down
        t = t.AddSeconds(1); f.Update(At(58, t), t); // small bounce back up: no change
        Assert.Equal(Line.DutyAt(59), f.Duty, 6);
        t = t.AddSeconds(1); f.Update(At(61, t), t); // a real rise is followed at once
        Assert.Equal(Line.DutyAt(61), f.Duty, 6);
    }

    [Fact]
    public void Missing_reading_goes_to_full_speed_at_once()
    {
        var f = new FanCurveFollower(Line);
        f.Update(At(40, T0), T0);
        var t = T0.AddSeconds(1);
        Assert.Equal(100, f.Update(null, t));
        Assert.Equal(FanSafety.NoReading, f.Safety);
        t = t.AddSeconds(1);
        Assert.Equal(100, f.Update(At(double.NaN, t), t));
    }

    [Fact]
    public void Stale_reading_goes_to_full_speed_and_recovers_slowly()
    {
        var f = new FanCurveFollower(Line);
        f.Update(At(40, T0), T0);
        var t = T0.AddSeconds(5);
        Assert.Equal(36, f.Update(At(40, T0), t)!.Value, 6); // exactly 5 s old: still fine
        t = T0.AddSeconds(6);
        Assert.Equal(100, f.Update(At(40, T0), t));
        Assert.Equal(FanSafety.Stale, f.Safety);
        t = t.AddSeconds(1);
        Assert.Equal(95, f.Update(At(40, t), t)!.Value, 6); // back to normal, stepping down
        Assert.Equal(FanSafety.None, f.Safety);
    }

    [Fact]
    public void Critical_temperature_goes_to_full_speed_whatever_the_curve()
    {
        var quiet = new FanCurve([new(30, 20), new(100, 30)]);
        var f = new FanCurveFollower(quiet);
        f.Update(At(40, T0), T0);
        var t = T0.AddSeconds(1);
        Assert.Equal(100, f.Update(At(90, t), t));
        Assert.Equal(FanSafety.Critical, f.Safety);
    }

    [Fact]
    public void Does_nothing_until_the_first_good_reading()
    {
        var f = new FanCurveFollower(Line);
        Assert.Null(f.Update(null, T0));
        Assert.Null(f.Update(At(40, T0.AddSeconds(-30)), T0));
        Assert.False(f.Armed);
        Assert.Equal(FanSafety.WaitingForSensor, f.Safety);
        Assert.Equal(100, f.Update(At(95, T0), T0)); // first reading already critical
    }
}

public class FanControllerTests
{
    static (FanController C, ManualTime Time) Make()
    {
        var time = new ManualTime();
        return (new FanController(time: time), time);
    }

    [Fact]
    public void Sends_only_when_the_whole_percent_changes()
    {
        var (c, time) = Make();
        using var _ = c;
        var fans = new FakeFans(1);
        double temp = 45;
        c.Set("a", fans, 0, FanPresets.Balanced, () => new TemperatureReading(temp, time.Now));
        c.Tick();
        Assert.Equal([(0, 35)], fans.Sent);
        for (int i = 0; i < 5; i++) { time.Advance(1); temp = 45.05; c.Tick(); }
        Assert.Single(fans.Sent);
        time.Advance(1); temp = 50; c.Tick();
        Assert.Equal(2, fans.Sent.Count);
        Assert.Equal(42, fans.Sent[^1].Duty); // 35 + (50-45)/15*20 = 41.67 → 42
    }

    [Fact]
    public void Resends_as_a_keep_alive_every_30_seconds()
    {
        var (c, time) = Make();
        using var _ = c;
        var fans = new FakeFans(1);
        c.Set("a", fans, 0, FanPresets.Balanced, () => new TemperatureReading(45, time.Now));
        for (int i = 0; i < 30; i++) { c.Tick(); time.Advance(1); }
        Assert.Single(fans.Sent);
        c.Tick();
        Assert.Equal(2, fans.Sent.Count);
    }

    [Fact]
    public void A_sensor_that_dies_after_arming_sends_full_speed()
    {
        var (c, time) = Make();
        using var _ = c;
        var fans = new FakeFans(1);
        bool alive = true;
        c.Set("a", fans, 0, FanPresets.Silent, () => alive ? new TemperatureReading(40, time.Now) : throw new InvalidOperationException("driver gone"));
        c.Tick();
        time.Advance(1); alive = false; c.Tick();
        Assert.Equal(100, fans.Sent[^1].Duty);
        Assert.Equal(FanSafety.NoReading, c.Status[0].Safety);
    }

    [Fact]
    public void A_sensor_that_never_reports_leaves_the_fan_alone()
    {
        var (c, _) = Make();
        using var __ = c;
        var fans = new FakeFans(1);
        c.Set("a", fans, 0, FanPresets.Silent, () => null);
        c.Tick(); c.Tick();
        Assert.Empty(fans.Sent);
        Assert.Equal(FanSafety.WaitingForSensor, c.Status[0].Safety);
        Assert.Null(c.Status[0].Duty);
    }

    [Fact]
    public void Not_supported_marks_the_channel_and_is_never_retried()
    {
        var (c, time) = Make();
        using var _ = c;
        var fans = new FakeFans(1) { NotSupported = true };
        c.Set("a", fans, 0, FanPresets.Silent, () => new TemperatureReading(40, time.Now));
        for (int i = 0; i < 5; i++) { c.Tick(); time.Advance(1); }
        Assert.True(c.Status[0].Unsupported);
        fans.NotSupported = false; // even if it would work now, it's not tried again this session
        c.Tick();
        Assert.Empty(fans.Sent);
        c.Dispose();
        Assert.Equal(0, fans.Restores); // nothing was changed, nothing to restore
    }

    [Fact]
    public void Other_write_errors_are_shown_and_retried()
    {
        var (c, time) = Make();
        using var _ = c;
        var fans = new FakeFans(1) { Broken = true };
        c.Set("a", fans, 0, FanPresets.Silent, () => new TemperatureReading(40, time.Now));
        c.Tick();
        Assert.Equal("unplugged", c.Status[0].Error);
        fans.Broken = false;
        time.Advance(1); c.Tick();
        Assert.Single(fans.Sent);
        Assert.Null(c.Status[0].Error);
    }

    [Fact]
    public void Removing_a_header_releases_only_that_header()
    {
        var (c, time) = Make();
        using var _ = c;
        var mb = new FakeHeaders(3);
        c.Set("h0", mb, 0, FanPresets.Silent, () => new TemperatureReading(40, time.Now));
        c.Set("h1", mb, 1, FanPresets.Silent, () => new TemperatureReading(40, time.Now));
        c.Tick();
        Assert.True(c.Remove("h0"));
        Assert.Empty(mb.Released); // queued for the control thread, not written from the caller's
        time.Advance(1); c.Tick();
        Assert.Equal([0], mb.Released);
        Assert.Equal(0, mb.WholeRestores);
        Assert.True(mb.Duty.ContainsKey(1));
    }

    [Fact]
    public void Removing_one_hub_fan_restores_the_hub_and_resends_the_others()
    {
        var (c, time) = Make();
        using var _ = c;
        var hub = new FakeFans(2);
        c.Set("f0", hub, 0, FanPresets.Silent, () => new TemperatureReading(40, time.Now));
        c.Set("f1", hub, 1, FanPresets.Silent, () => new TemperatureReading(40, time.Now));
        c.Tick();
        Assert.Equal(2, hub.Sent.Count);
        c.Remove("f0");
        time.Advance(1); c.Tick();
        Assert.Equal(1, hub.Restores);
        Assert.Equal((1, hub.Sent[1].Duty), hub.Sent[^1]); // f1 sent again after the hub went back to auto
        Assert.Equal(3, hub.Sent.Count);
    }

    [Fact]
    public void Pause_hands_everything_back_and_resume_takes_it_again()
    {
        var (c, time) = Make();
        using var _ = c;
        var mb = new FakeHeaders(1);
        c.Set("h0", mb, 0, FanPresets.Silent, () => new TemperatureReading(40, time.Now));
        c.Tick();
        c.Pause();
        Assert.False(c.PauseApplied); // carried out by the control thread, not the caller
        time.Advance(1); c.Tick();
        Assert.True(c.PauseApplied);
        Assert.Equal([0], mb.Released);
        Assert.Empty(mb.Duty);
        time.Advance(1); c.Tick();
        Assert.Empty(mb.Duty); // stays released while paused
        c.Resume();
        time.Advance(1); c.Tick();
        Assert.True(mb.Duty.ContainsKey(0));
    }

    [Fact]
    public void RestoreAll_hands_back_every_touched_fan_and_stops_writing()
    {
        var (c, time) = Make();
        var mb = new FakeHeaders(2);
        var hub = new FakeFans(1);
        c.Set("h0", mb, 0, FanPresets.Silent, () => new TemperatureReading(40, time.Now));
        c.Set("h1", mb, 1, FanPresets.Silent, () => null); // never armed: untouched
        c.Set("f0", hub, 0, FanPresets.Silent, () => new TemperatureReading(40, time.Now));
        c.Tick();
        c.RestoreAll();
        c.RestoreAll(); // idempotent
        Assert.Equal([0], mb.Released);
        Assert.Equal(1, hub.Restores);
        int sent = hub.Sent.Count;
        time.Advance(1); c.Tick();
        Assert.Equal(sent, hub.Sent.Count);
        Assert.Throws<ObjectDisposedException>(() => c.Set("x", hub, 0, FanPresets.Silent, () => null));
        c.Dispose();
    }

    [Fact]
    public void Dispose_stops_the_thread_and_restores()
    {
        var hub = new FakeFans(1);
        using var c = new FanController { Interval = TimeSpan.FromMilliseconds(10) };
        c.Set("f0", hub, 0, FanPresets.Silent, () => new TemperatureReading(40, DateTime.UtcNow));
        using var ticked = new ManualResetEventSlim();
        c.Ticked += ticked.Set;
        c.Start();
        Assert.True(ticked.Wait(TimeSpan.FromSeconds(5)));
        c.Dispose();
        Assert.Equal(1, hub.Restores);
    }
}
