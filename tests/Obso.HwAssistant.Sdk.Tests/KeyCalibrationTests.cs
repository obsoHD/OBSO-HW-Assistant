using System.Text;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Tests;

public class KeyCalibrationTests
{
    static readonly DateOnly Day = new(2026, 12, 9);

    static KeyLayout BlackWidow() => KeyLayoutFile.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "devices", "layouts", "razer-blackwidow-v4.json")));

    /// <summary>2 x 3: a (0,0), b (0,2), c (1,1); underglow on (1,0) and (1,2).</summary>
    static KeyLayout Tiny() => KeyLayoutFile.Parse("""
        { "schema": 1, "id": "tiny", "name": "Tiny", "matrix": { "rows": 2, "cols": 3 },
          "keys": [ { "key": "a", "label": "A", "row": 0, "col": 0, "x": 0, "y": 0 },
                    { "key": "b", "row": 0, "col": 2, "x": 1, "y": 0, "w": 2 },
                    { "key": "c", "row": 1, "col": 1, "x": 0, "y": 1 } ],
          "edge": [ { "row": 1, "col": 0 }, { "row": 1, "col": 2 } ] }
        """);

    /// <summary>Answers every cell the way the shipped layout says.</summary>
    static void AnswerAsShipped(KeyCalibration s)
    {
        var edge = s.Shipped.Edge ?? [];
        while (s.Current is { } cell)
        {
            int row = cell / s.Cols, col = cell % s.Cols;
            var key = s.ShippedKeyAt(cell);
            int e = edge.FindIndex(x => x.Row == row && x.Col == col);
            var r = key is not null ? s.RecordKey(key.Key) : e >= 0 ? s.RecordUnderglow(e + 1) : s.RecordNotAKey();
            Assert.Equal(CalibrationResult.Recorded, r);
        }
    }

    static KeyLayout RoundTrip(KeyLayout l) => KeyLayoutFile.Parse(Encoding.UTF8.GetBytes(KeyLayoutOverrides.Serialize(l)));

    [Fact]
    public void Visits_every_cell_row_by_row_and_one_more_row_when_probing()
    {
        var s = new KeyCalibration(BlackWidow());
        Assert.Equal(7 * 23, s.Count);
        Assert.Equal(Enumerable.Range(0, 161), s.Order);
        Assert.Equal(0, s.Current);

        var probe = new KeyCalibration(BlackWidow(), probeExtraRow: true);
        Assert.Equal(8, probe.Rows);
        Assert.Equal(7, probe.BaseRows);
        Assert.Equal(8 * 23, probe.Count);
        Assert.True(probe.IsExtraRow(7 * 23));
        Assert.False(probe.IsExtraRow(7 * 23 - 1));
    }

    [Fact]
    public void Answers_advance_and_undo_steps_back()
    {
        var s = new KeyCalibration(Tiny());
        Assert.Equal(CalibrationResult.Recorded, s.RecordKey("a"));
        Assert.Equal(CalibrationResult.Recorded, s.RecordNotAKey());
        Assert.Equal(CalibrationResult.Recorded, s.Skip());
        Assert.Equal(3, s.Current);
        Assert.Equal([new CellRecord(0, CellMark.Key, "a"), new CellRecord(1, CellMark.NotAKey), new CellRecord(2, CellMark.Skip)], s.Records);

        Assert.True(s.Undo());
        Assert.Equal(2, s.Current);
        Assert.True(s.Undo());
        Assert.True(s.Undo());
        Assert.Equal(0, s.Current);
        Assert.False(s.Undo());
        Assert.Equal(CalibrationResult.Recorded, s.RecordKey("a")); // freed by the undo
    }

    [Fact]
    public void A_key_name_can_be_assigned_only_once_and_must_be_legal()
    {
        var s = new KeyCalibration(Tiny());
        Assert.Equal(CalibrationResult.Recorded, s.RecordKey("a"));
        Assert.Equal(CalibrationResult.DuplicateKey, s.RecordKey("a"));
        Assert.Equal(1, s.Current); // nothing recorded
        Assert.Equal(0, s.CellOf("a"));
        Assert.Equal(CalibrationResult.BadName, s.RecordKey("Not A Key"));
        Assert.Equal(CalibrationResult.BadName, s.RecordKey("underglow-3")); // reserved for underglow LEDs
        Assert.Equal(CalibrationResult.BadName, s.RecordKey(""));
        Assert.Equal(1, s.Position);
    }

    [Fact]
    public void Underglow_places_are_unique_and_count_up()
    {
        var s = new KeyCalibration(Tiny());
        Assert.Equal(1, s.NextUnderglow);
        Assert.Equal(CalibrationResult.Recorded, s.RecordUnderglow());
        Assert.Equal(2, s.NextUnderglow);
        Assert.Equal(CalibrationResult.DuplicateUnderglow, s.RecordUnderglow(1));
        Assert.Equal(CalibrationResult.DuplicateUnderglow, s.RecordUnderglow(0));
        Assert.Equal(CalibrationResult.Recorded, s.RecordUnderglow(5));
        Assert.Equal(6, s.NextUnderglow);
    }

    [Fact]
    public void Nothing_is_recorded_once_every_cell_has_an_answer()
    {
        var s = new KeyCalibration(Tiny());
        for (int i = 0; i < 6; i++) Assert.Equal(CalibrationResult.Recorded, s.RecordNotAKey());
        Assert.True(s.IsDone);
        Assert.Null(s.Current);
        Assert.Equal(CalibrationResult.Finished, s.RecordKey("a"));
        Assert.Equal(CalibrationResult.Finished, s.RecordUnderglow());
        Assert.Equal(CalibrationResult.Finished, s.Skip());
    }

    [Fact]
    public void Confirming_the_shipped_blackwidow_layout_gives_the_same_layout_verified()
    {
        var shipped = BlackWidow();
        var s = new KeyCalibration(shipped);
        AnswerAsShipped(s);
        var result = RoundTrip(s.BuildLayout(Day));

        Assert.True(result.Verified);
        Assert.Equal(shipped.Id, result.Id);
        Assert.Equal(shipped.Matrix.Rows, result.Matrix.Rows);
        var diff = KeyCalibration.Diff(shipped, result);
        Assert.True(diff.IsEmpty, string.Join("; ", diff.Describe()));
        foreach (var k in shipped.Keys)
        {
            var r = result.Keys.Single(x => x.Key == k.Key);
            Assert.Equal((k.Row, k.Col, k.X, k.Y, k.W, k.H, k.Label), (r.Row, r.Col, r.X, r.Y, r.W, r.H, r.Label));
        }
        Assert.Equal(shipped.Edge!.Select(e => (e.Row, e.Col)), result.Edge!.Select(e => (e.Row, e.Col)));
    }

    [Fact]
    public void Swapped_keys_show_as_moved_and_keep_their_drawing()
    {
        var shipped = Tiny();
        var s = new KeyCalibration(shipped);
        s.RecordKey("b");      // (0,0) is really b
        s.RecordNotAKey();
        s.RecordKey("a");      // (0,2) is really a
        var result = RoundTrip(s.BuildLayout(Day));

        var a = result.Keys.Single(k => k.Key == "a");
        Assert.Equal((0, 2, 0.0, 0.0, 1.0, "A"), (a.Row, a.Col, a.X, a.Y, a.W, a.Label)); // position from the shipped file
        var diff = KeyCalibration.Diff(shipped, result);
        Assert.Equal([new KeyMove("b", 0, 2, 0, 0), new KeyMove("a", 0, 0, 0, 2)], diff.Moved.OrderBy(m => m.ToCol).ToArray());
        Assert.Empty(diff.Added);
        Assert.Empty(diff.Removed);
        Assert.False(result.Verified); // three cells not reached
    }

    [Fact]
    public void Skipped_and_unreached_cells_keep_the_shipped_key_unless_it_was_found_elsewhere()
    {
        var shipped = Tiny();
        var s = new KeyCalibration(shipped);
        s.Skip();              // (0,0): keep a
        s.RecordKey("c");      // (0,1): c is here, not on (1,1)
        // (0,2) b and row 1 not reached
        var result = RoundTrip(s.BuildLayout(Day));

        Assert.Equal((0, 0), result.Keys.Where(k => k.Key == "a").Select(k => (k.Row, k.Col)).Single());
        Assert.Equal((0, 2), result.Keys.Where(k => k.Key == "b").Select(k => (k.Row, k.Col)).Single());
        Assert.Equal((0, 1), result.Keys.Where(k => k.Key == "c").Select(k => (k.Row, k.Col)).Single()); // not also on (1,1)
        Assert.Equal(2, result.Edge!.Count); // shipped underglow kept
        Assert.False(result.Verified);
    }

    [Fact]
    public void Not_a_key_on_a_shipped_key_removes_it_and_an_unknown_key_is_added_beside_the_board()
    {
        var shipped = Tiny();
        var s = new KeyCalibration(shipped);
        s.RecordNotAKey();          // a has no LED there
        s.RecordKey("media-play");  // not in the drawing
        s.RecordKey("b");
        s.RecordUnderglow();
        s.RecordKey("c");
        s.RecordUnderglow();
        var result = RoundTrip(s.BuildLayout(Day));

        Assert.True(result.Verified);
        var diff = KeyCalibration.Diff(shipped, result);
        Assert.Equal(["a"], diff.Removed);
        Assert.Equal(["media-play"], diff.Added);
        var extra = result.Keys.Single(k => k.Key == "media-play");
        Assert.True(extra.X >= shipped.Keys.Max(k => k.X + k.W)); // right of the board
        Assert.Equal((0, 1), (extra.Row, extra.Col));
    }

    [Fact]
    public void Underglow_is_ordered_by_its_place_not_by_the_cell_order()
    {
        var shipped = Tiny();
        var s = new KeyCalibration(shipped);
        s.RecordKey("a");
        s.RecordUnderglow(2);   // (0,1)
        s.RecordKey("b");
        s.RecordUnderglow(1);   // (1,0)
        s.RecordKey("c");
        s.RecordUnderglow(3);   // (1,2)
        var result = RoundTrip(s.BuildLayout(Day));
        Assert.Equal([(1, 0), (0, 1), (1, 2)], result.Edge!.Select(e => (e.Row, e.Col)));
        var diff = KeyCalibration.Diff(shipped, result);
        Assert.Equal((2, 3, true), (diff.UnderglowBefore, diff.UnderglowAfter, diff.UnderglowCellsChanged));

        // Underglow spreads around the outline in that order
        var leds = LedLayout.FromKeys(result).Leds;
        Assert.Equal("underglow-1", leds[1 * 3 + 0].Key);
        Assert.Equal("underglow-2", leds[0 * 3 + 1].Key);
    }

    [Fact]
    public void Keys_found_in_the_probe_row_grow_the_matrix_and_can_be_left_out()
    {
        var shipped = Tiny();
        var s = new KeyCalibration(shipped, probeExtraRow: true);
        AnswerAsShipped(s); // the probe row has nothing in the shipped file: "not a key" throughout
        Assert.True(s.IsDone);
        Assert.Equal(2, s.BuildLayout(Day).Matrix.Rows); // nothing found below: same size

        var t = new KeyCalibration(shipped, probeExtraRow: true);
        for (int i = 0; i < 6; i++)
        {
            var key = t.ShippedKeyAt(t.Current!.Value);
            if (key is not null) t.RecordKey(key.Key); else t.RecordNotAKey();
        }
        t.RecordUnderglow();     // (2,0)
        t.RecordKey("x");        // (2,1)
        t.RecordNotAKey();
        var grown = RoundTrip(t.BuildLayout(Day));
        Assert.Equal(3, grown.Matrix.Rows);
        Assert.Equal((2, 1), grown.Keys.Where(k => k.Key == "x").Select(k => (k.Row, k.Col)).Single());
        var diff = KeyCalibration.Diff(shipped, grown);
        Assert.Equal((2, 3), (diff.RowsBefore, diff.RowsAfter));
        Assert.Contains(diff.Describe(), l => l.Contains("rows", StringComparison.OrdinalIgnoreCase));

        var trimmed = RoundTrip(t.BuildLayout(Day, maxRows: 2));
        Assert.Equal(2, trimmed.Matrix.Rows);
        Assert.DoesNotContain(trimmed.Keys, k => k.Key == "x");
        Assert.Null(trimmed.Edge); // the only underglow was in the left-out row, the shipped edge cells were answered "not a key"
    }

    [Fact]
    public void A_session_with_no_keys_left_cannot_build_a_layout()
    {
        var s = new KeyCalibration(Tiny());
        for (int i = 0; i < 6; i++) s.RecordNotAKey();
        Assert.Throws<KeyLayoutException>(() => s.BuildLayout(Day));
    }

    [Fact]
    public void The_key_name_table_covers_every_shipped_key_windows_can_report()
    {
        var reported = KeyNames.All;
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "devices", "layouts"), "*.json"))
        {
            var layout = KeyLayoutFile.Parse(File.ReadAllBytes(file));
            foreach (var k in layout.Keys)
                if (!KeyNames.NotReportedByWindows.Contains(k.Key))
                    Assert.True(reported.Contains(k.Key), $"{layout.Id}: no virtual key maps to '{k.Key}'");
        }
        foreach (var k in PreviewRigs.CompactKeyboard().Keys.Where(k => !KeyNames.NotReportedByWindows.Contains(k.Key))) Assert.Contains(k.Key, reported);
        Assert.All(reported, n => Assert.True(KeyLayoutFile.IsValidKey(n), n));
    }

    [Fact]
    public void The_extended_flag_tells_the_numpad_from_the_main_block()
    {
        Assert.Equal("enter", KeyNames.FromVirtualKey(0x0D, extended: false));
        Assert.Equal("num-enter", KeyNames.FromVirtualKey(0x0D, extended: true));
        Assert.Equal("home", KeyNames.FromVirtualKey(0x24, extended: true));
        Assert.Equal("num7", KeyNames.FromVirtualKey(0x24, extended: false)); // Num Lock off
        Assert.Equal("num7", KeyNames.FromVirtualKey(0x67, extended: false)); // Num Lock on
        Assert.Equal("lshift", KeyNames.FromVirtualKey(0xA0, false));
        Assert.Equal("rctrl", KeyNames.FromVirtualKey(0xA3, true));
        Assert.Equal("w", KeyNames.FromVirtualKey('W', false));
        Assert.Null(KeyNames.FromVirtualKey(0xFF, false));
    }

    // ── Engine ──────────────────────────────────────────────────────────────────

    sealed class ProbeKeyboard(int rows, int cols, RowProbeResult answer = RowProbeResult.Accepted) : ILightingDevice, IMatrixRowProbe
    {
        public string Name => "Probe keyboard";
        public DeviceKind Kind => DeviceKind.Keyboard;
        public IReadOnlyList<LightingZone> Zones { get; } = [new("keys", rows * cols)];
        public Rgb[] Sent { get; } = new Rgb[rows * cols];
        public readonly List<(int Row, Rgb[] Leds)> RowsSent = [];
        public int Flushes;
        public int Rows => rows;
        public int Columns => cols;
        public void SetZone(int zone, ReadOnlySpan<Rgb> leds) => leds.CopyTo(Sent);
        public void Flush() => Flushes++;
        public RowProbeResult SendRow(int row, ReadOnlySpan<Rgb> leds) { RowsSent.Add((row, leds.ToArray())); return answer; }
        public void Dispose() { }
    }

    const string StaticRed = """{ "schema": 1, "id": "red", "name": "Red", "palette": ["#FF0000"], "effect": "static" }""";

    [Fact]
    public void Calibration_lights_one_cell_on_one_device_and_the_theme_comes_back_after()
    {
        using var engine = new LightingEngine { Manual = true };
        var kb = new FakeDevice(DeviceKind.Keyboard, 6);
        var mouse = new FakeDevice(DeviceKind.Mouse, 2);
        engine.Attach(kb);
        engine.Attach(mouse);
        engine.SetTheme(ThemeFile.Parse(StaticRed));

        Assert.True(engine.BeginCalibration(kb));
        Assert.True(engine.IsCalibrating);
        Assert.False(engine.BeginCalibration(mouse)); // one at a time
        engine.SetCalibrationCell(4);
        engine.RenderFrame(0);
        var dim = new Rgb(LightingEngine.CalibrationDim, LightingEngine.CalibrationDim, LightingEngine.CalibrationDim);
        Assert.Equal([dim, dim, dim, dim, new Rgb(255, 255, 255), dim], kb.Sent[0]);
        Assert.All(mouse.Sent[0], c => Assert.Equal(new Rgb(255, 0, 0), c)); // untouched
        Assert.Equal(1, kb.Flushes); // through the normal path

        engine.SetCalibrationCell(-1);
        engine.RenderFrame(0.1);
        Assert.All(kb.Sent[0], c => Assert.Equal(dim, c));

        engine.EndCalibration();
        Assert.False(engine.IsCalibrating);
        engine.RenderFrame(0.2);
        Assert.All(kb.Sent[0], c => Assert.Equal(new Rgb(255, 0, 0), c));
        Assert.True(engine.BeginCalibration(mouse)); // the old one is finished
    }

    [Fact]
    public void Calibration_obeys_master_global_and_device_brightness()
    {
        using var engine = new LightingEngine { Manual = true };
        var kb = new FakeDevice(DeviceKind.Keyboard, 3);
        engine.Attach(kb, 0.5);
        engine.GlobalBrightness = 0.5;
        engine.BeginCalibration(kb);
        engine.SetCalibrationCell(0);
        engine.RenderFrame(0);
        Assert.Equal(new Rgb(255, 255, 255).Scale(0.25), kb.Sent[0][0]);
        Assert.Equal(new Rgb(LightingEngine.CalibrationDim, LightingEngine.CalibrationDim, LightingEngine.CalibrationDim).Scale(0.25), kb.Sent[0][1]);
    }

    [Fact]
    public void Calibration_needs_an_attached_device()
    {
        using var engine = new LightingEngine { Manual = true };
        Assert.False(engine.BeginCalibration(new FakeDevice(DeviceKind.Keyboard, 3)));
        Assert.False(engine.IsCalibrating);
    }

    [Fact]
    public void The_extra_row_is_lit_only_when_probing_and_dark_again_afterwards()
    {
        using var engine = new LightingEngine { Manual = true };
        var kb = new ProbeKeyboard(2, 3);
        engine.Attach(kb);
        engine.SetTheme(ThemeFile.Parse(StaticRed));
        Assert.Equal(RowProbeResult.Accepted, engine.ProbeExtraRow(kb));
        Assert.Equal(2, kb.RowsSent.Single().Row);
        Assert.All(kb.RowsSent.Single().Leds, c => Assert.Equal(Rgb.Black, c));
        kb.RowsSent.Clear();

        // Without the extra row, cells past the zone light nothing and row 2 is never sent
        engine.BeginCalibration(kb);
        engine.SetCalibrationCell(7);
        engine.RenderFrame(0);
        Assert.Empty(kb.RowsSent);
        engine.EndCalibration();
        engine.RenderFrame(0.1);
        Assert.Empty(kb.RowsSent);

        Assert.True(engine.BeginCalibration(kb, extraRow: true));
        engine.SetCalibrationCell(6 + 1); // row 2, column 1
        engine.RenderFrame(0);
        var (row, leds) = kb.RowsSent.Single();
        Assert.Equal(2, row);
        Assert.Equal(new Rgb(255, 255, 255), leds[1]);
        Assert.NotEqual(new Rgb(255, 255, 255), leds[0]);
        Assert.DoesNotContain(new Rgb(255, 255, 255), kb.Sent); // nothing lit in the normal rows
        engine.RenderFrame(0.1);
        Assert.Single(kb.RowsSent); // unchanged: not sent again

        engine.SetCalibrationCell(2);
        engine.RenderFrame(0.2);
        Assert.Equal(2, kb.RowsSent.Count);
        Assert.DoesNotContain(new Rgb(255, 255, 255), kb.RowsSent[^1].Leds);
        Assert.Equal(new Rgb(255, 255, 255), kb.Sent[2]);

        engine.EndCalibration();
        engine.RenderFrame(0.3);
        Assert.All(kb.RowsSent[^1].Leds, c => Assert.Equal(Rgb.Black, c)); // dark again
        Assert.All(kb.Sent, c => Assert.Equal(new Rgb(255, 0, 0), c));
    }

    [Fact]
    public void Only_a_probe_capable_attached_device_can_be_probed()
    {
        using var engine = new LightingEngine { Manual = true };
        var plain = new FakeDevice(DeviceKind.Keyboard, 6);
        var probe = new ProbeKeyboard(2, 3, RowProbeResult.Rejected);
        engine.Attach(plain);
        Assert.Null(engine.ProbeExtraRow(plain));
        Assert.Null(engine.ProbeExtraRow(probe)); // not attached
        engine.Attach(probe);
        Assert.Equal(RowProbeResult.Rejected, engine.ProbeExtraRow(probe));
    }
    [Fact]
    public void Ending_a_calibration_of_a_device_that_went_away_frees_the_engine_at_once()
    {
        using var engine = new LightingEngine { Manual = true };
        var kb = new FakeDevice(DeviceKind.Keyboard, 3);
        var other = new FakeDevice(DeviceKind.Keyboard, 3);
        engine.Attach(kb);
        engine.Attach(other);
        Assert.True(engine.BeginCalibration(kb));
        engine.Detach(kb);
        engine.EndCalibration();
        Assert.True(engine.BeginCalibration(other));
    }

    [Fact]
    public void Blackout_also_darkens_the_extra_row_and_it_comes_back_on_the_next_frame()
    {
        using var engine = new LightingEngine { Manual = true };
        var kb = new ProbeKeyboard(2, 3);
        engine.Attach(kb);
        engine.BeginCalibration(kb, extraRow: true);
        engine.SetCalibrationCell(6);
        engine.RenderFrame(0);
        engine.RenderBlack();
        Assert.All(kb.RowsSent[^1].Leds, c => Assert.Equal(Rgb.Black, c));
        engine.RenderFrame(0.1);
        Assert.Equal(new Rgb(255, 255, 255), kb.RowsSent[^1].Leds[0]);
    }
}
