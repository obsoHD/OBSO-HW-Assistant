using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;
using ObsoHwAssistant.Controls;

namespace ObsoHwAssistant.Modules.Lighting;

/// <summary>
/// The stage (a live picture of the user's devices) and the effect gallery with its controls.
/// <para>
/// Drawing: one <see cref="CompositionTarget.Rendering"/> handler, subscribed only while the page is
/// on screen and the window isn't minimised, throttled to 30 fps for the stage and 20 fps for the one
/// card thumbnail under the pointer. Live colours come from the engine's mirror of what it sent;
/// previews are drawn by a <see cref="StagePreview"/> (the engine's own code on virtual devices) and
/// never reach the hardware.
/// </para>
/// </summary>
public partial class LightingPage
{
    sealed record StageSlot(int Twin, ILightingDevice? Device, bool Lit);

    sealed class CardView(EffectInfo info, RadioButton card, LightingStage thumb, ToggleButton star)
    {
        public EffectInfo Info { get; } = info;
        public RadioButton Card { get; } = card;
        public LightingStage Thumb { get; } = thumb;
        public ToggleButton Star { get; } = star;
    }

    enum StageMode { None, Live, Dark, Preview, Simulated }

    const double StageInterval = 1 / 30.0;
    const double ThumbInterval = 1 / 20.0;
    const double ThumbSensor = 0.62;

    static readonly (string Key, string Label, double Min, double Max)[] SensorChoices =
    [
        ("cpu.temp", "CPU temperature (35–85 °C)", 35, 85), ("gpu.temp", "GPU temperature (35–83 °C)", 35, 83),
        ("cpu.load", "CPU load (0–100 %)", 0, 100), ("gpu.load", "GPU load (0–100 %)", 0, 100),
        ("cpu.power", "CPU power (10–150 W)", 10, 150), ("fan.max", "Fastest fan (400–2000 rpm)", 400, 2000),
    ];

    readonly Dictionary<string, CardView> _cards = new(StringComparer.Ordinal);
    readonly List<StageSlot> _slots = [];
    StagePreview? _stagePreview;
    (StagePreview Preview, KeyLayout Keys, int Keyboard, int Fan) _thumbRig;
    IReadOnlyList<StageItem> _thumbItems = [];
    bool _effectsReady, _loadingKnobs, _running, _anyLit;
    Window? _window;
    EffectInfo _selected = EffectGallery.All[0];
    string _filter = "all";
    CardView? _hovered; // pointer or keyboard focus: its thumbnail animates
    object? _pick; // clicked but not applied yet, so only on the picture: a LightingTheme or the selected EffectInfo
    readonly Dictionary<string, int> _stageIndex = new(StringComparer.Ordinal); // device entry id → stage item
    int _knobVersion;
    object? _stageTheme; // the theme _stagePreview was given last
    StageMode _mode = StageMode.None;
    double _lastStage = double.NegativeInfinity, _lastThumb = double.NegativeInfinity;
    LightingTheme? _thumbTheme;
    object? _thumbRigTheme;
    bool _thumbsDirty = true;
    double _thumbsDirtyAt;
    readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    LightingTheme? _pendingSave;
    // The effect the controls are live on: edits re-apply it (to the same target) as you make them.
    string? _appliedEffect;
    LightingTheme? _lastSeenTheme;
    string? _ownThemeId;

    void InitEffects()
    {
        _thumbRig = PreviewRigs.Thumbnail();
        _thumbItems = ItemsOf(_thumbRig.Preview, [("Keyboard", DeviceKind.Keyboard, _thumbRig.Keys), ("Fan", DeviceKind.FanHub, null)], lit: true);

        foreach (var info in EffectGallery.All) _cards[info.Id] = MakeCard(info);
        foreach (var (_, label, _, _) in SensorChoices) SensorPick.Items.Add(new ComboBoxItem { Content = label });
        SensorPick.SelectedIndex = 0;
        BuildChips();
        ApplyFilter();

        Palette.Changed += () => KnobsChanged();
        IsVisibleChanged += (_, _) => UpdateRunning();
        _saveTimer.Tick += (_, _) => SaveNow();
        SelectEffect(_selected);
        _effectsReady = true;
    }

    void EffectsLoaded()
    {
        if (_window is not null) _window.StateChanged -= OnWindowState;
        _window = Window.GetWindow(this);
        if (_window is not null)
        {
            _window.StateChanged -= OnWindowState; // Loaded fires each time the page is shown
            _window.StateChanged += OnWindowState;
        }
        BuildPresets();
        BuildStage();
        RefreshFavourites();
        if (!ReferenceEquals(_lastSeenTheme, Module.EffectiveTheme))
        {
            _lastSeenTheme = Module.EffectiveTheme;
            SeedFromTheme(_lastSeenTheme);
        }
        UpdateRunning();
    }

    void EffectsUnloaded()
    {
        if (_window is not null) _window.StateChanged -= OnWindowState;
        _window = null;
        if (_pendingSave is not null) SaveNow();
        UpdateRunning();
    }

    void OnWindowState(object? sender, EventArgs e) => UpdateRunning();

    /// <summary>Animates only while the page can be seen: loaded, visible and the window not minimised.</summary>
    void UpdateRunning()
    {
        bool run = IsLoaded && IsVisible && _window is { WindowState: not WindowState.Minimized };
        if (run == _running) return;
        _running = run;
        if (run)
        {
            CompositionTarget.Rendering += OnRendering;
            Module.MirrorFrames(true);
            _lastStage = double.NegativeInfinity;
        }
        else
        {
            CompositionTarget.Rendering -= OnRendering;
            Module.MirrorFrames(false);
        }
    }

    void OnRendering(object? sender, EventArgs e)
    {
        double now = _clock.Elapsed.TotalSeconds;
        if (now - _lastStage >= StageInterval - 0.004)
        {
            _lastStage = now;
            StageTick(now);
        }
        if (now - _lastThumb >= ThumbInterval - 0.004)
        {
            _lastThumb = now;
            if (_thumbsDirty && now - _thumbsDirtyAt > 0.25) RefreshThumbnails();
            if (_hovered is { } card && _thumbTheme is { } theme) DrawThumb(card, theme, now);
            if (_hoverStrip is { } hs) hs.Strip.Render(hs.Theme, now, Module.SensorFor(hs.Theme));
        }
    }

    // ── Stage ──

    static string StateNote(DeviceState state) => state switch
    {
        DeviceState.Off => "not lit: switched off below",
        DeviceState.Blocked => "not lit: in use by other software",
        DeviceState.Failed => "not lit: stopped after errors",
        _ => "not lit: no driver yet",
    };

    /// <summary>Nominal zones for a device that isn't open, so it can be drawn as an outline.</summary>
    static LightingZone[] NominalZones(DeviceEntry e, KeyLayout? keys)
    {
        if (e.Zones is { Count: > 0 } specs && specs.Any(z => z.Leds > 0))
            return [.. specs.Where(z => z.Leds > 0).Take(8).Select(z => new LightingZone(z.Name, Math.Min(z.Leds, 512)))];
        if (keys is not null) return [new LightingZone("keys", keys.Matrix.Rows * keys.Matrix.Cols)];
        var rows = e.Param("rows");
        var cols = e.Param("rowLength");
        if (rows is > 0 && cols is > 0 && rows * cols <= 512) return [new LightingZone("keys", rows.Value * cols.Value)];
        int n = e.Kind switch
        {
            DeviceKind.Keyboard => 22, DeviceKind.Mouse => 3, DeviceKind.Headset => 2, DeviceKind.Gpu => 12,
            DeviceKind.Motherboard => 8, DeviceKind.Memory => 8, DeviceKind.FanHub => 16, DeviceKind.LedStrip => 30,
            DeviceKind.Cooler => 24, DeviceKind.Mousepad => 16, DeviceKind.Monitor => 24, DeviceKind.Speaker => 16, _ => 8,
        };
        return e.Kind == DeviceKind.FanHub ? [new("fan 1", n), new("fan 2", n), new("fan 3", n)] : [new("leds", n)];
    }

    static List<StageItem> ItemsOf(StagePreview preview, IReadOnlyList<(string Name, DeviceKind Kind, KeyLayout? Keys)> devices, bool lit)
    {
        var items = new List<StageItem>();
        for (int i = 0; i < devices.Count; i++)
        {
            var points = preview.Points(i);
            var (name, kind, keys) = devices[i];
            var geo = new DeviceGeometry([.. Enumerable.Range(0, points.Length).Select(z => keys is not null && z == 0 ? LedLayout.FromKeys(keys) : LedLayout.Default(kind, points[z].Length))]);
            items.Add(new StageItem(name, kind, lit, geo, keys, points, preview.PlacementOf(i)));
        }
        return items;
    }

    /// <summary>
    /// Lays out the stage: open devices where the engine paints them, then the detected devices that
    /// aren't open as outlines beside them. With nothing detected, an example keyboard and fan.
    /// </summary>
    void BuildStage()
    {
        _stagePreview?.Dispose();
        _stagePreview = null;
        _slots.Clear();
        _stageIndex.Clear();
        Stage.Highlight = -1;
        _stageTheme = null;
        var items = new List<StageItem>();
        var found = Module.Devices.GroupBy(d => d.Entry.Id, StringComparer.Ordinal).Select(g => g.First()).ToList();
        var preview = new StagePreview();
        var shown = new HashSet<string>(StringComparer.Ordinal);
        int lit = 0;

        void Add(FoundDevice d, ILightingDevice? device)
        {
            var keys = DeviceScanner.LayoutFor(d.Entry);
            var zones = device?.Zones ?? NominalZones(d.Entry, keys);
            var geo = DeviceGeometry.For(d.Entry, zones, keys).FitTo(d.Entry.Kind, zones);
            var name = $"{d.Entry.Vendor} {d.Entry.Product}";
            int twin = preview.Add(name, d.Entry.Kind, zones, geo);
            var note = device is null ? StateNote(Module.StateOf(d, out _)) : null;
            _stageIndex[d.Entry.Id] = items.Count;
            items.Add(new StageItem(name, d.Entry.Kind, device is not null, geo, geo.Zones.Count > 0 && geo.Zones[0].Shape == LayoutShape.Keys ? keys : null,
                preview.Points(twin), preview.PlacementOf(twin), note, [.. zones.Select(z => z.Name)],
                [.. zones.Select(z => Module.ConnectedTo(d.Entry, z.Name))]));
            _slots.Add(new StageSlot(twin, device, device is not null));
            shown.Add(d.Entry.Id);
            if (device is not null) lit++;
        }

        try
        {
            // Same order as the engine, so the canvas arrangement matches what the hardware gets
            var open = Module.EngineDevices
                .Select(device => (Found: found.FirstOrDefault(f => ReferenceEquals(Module.OpenDevice(f), device)), Device: device))
                .Where(p => p.Found is not null);
            foreach (var (d, device) in open) Add(d!, device);
            foreach (var d in found.Where(d => !shown.Contains(d.Entry.Id))) Add(d, null);
        }
        catch
        {
            preview.Dispose();
            throw;
        }

        if (items.Count == 0)
        {
            preview.Dispose();
            var rig = PreviewRigs.Thumbnail();
            preview = rig.Preview;
            items = ItemsOf(preview, [("Example keyboard", DeviceKind.Keyboard, rig.Keys), ("Example fan", DeviceKind.FanHub, null)], lit: false);
            _slots.Add(new StageSlot(rig.Keyboard, null, false));
            _slots.Add(new StageSlot(rig.Fan, null, false));
        }
        _stagePreview = preview;
        _anyLit = lit > 0;
        Stage.Items = items;
        AutomationProperties.SetHelpText(Stage, string.Join(", ", items.Select(i => i.Lit ? i.Name : $"{i.Name} ({i.Note ?? "example"})")));
        StageNote.Text = found.Count == 0 ? "No lighting devices found, so this shows an example keyboard and fan with your theme."
            : lit == 0 ? "None of your devices is lit by OBSO yet: switch one on under Devices. Until then you see how your theme would look."
            : lit == items.Count ? $"{lit} {(lit == 1 ? "device" : "devices")} connected and controlled by OBSO."
            : $"{lit} of {items.Count} devices controlled by OBSO. See Devices for the others.";
        _mode = StageMode.None;
        BuildTargets();
    }

    /// <summary>The theme to draw for what was picked: the theme itself, or what applying the selected effect would give. Cached until a knob moves.</summary>
    LightingTheme? PickedTheme
    {
        get
        {
            if (_pick is null) return null;
            if (_pick is LightingTheme t) return t;
            if (_pickedVersion == _knobVersion && ReferenceEquals(_pickedFor, _pick)) return _picked;
            _pickedVersion = _knobVersion;
            _pickedFor = _pick;
            try
            {
                var mask = SelectedMask();
                _picked = ThemeComposer.Apply(Module.EffectiveTheme, ChoiceFor(_selected.Id), mask is null ? null : [mask], ThemeComposer.LiveId, label: LabelOf);
            }
            catch (ThemeException) { _picked = ThemeFor(_selected); }
            return _picked;
        }
    }
    LightingTheme? _picked;
    object? _pickedFor;
    int _pickedVersion = -1;

    /// <summary>Shows a theme or the selected effect on the picture only, until it is applied or cancelled; null = back to the real thing.</summary>
    void Preview(object? pick)
    {
        if (ReferenceEquals(_pick, pick)) return;
        bool galleryPick = _pick is LightingTheme && pick is EffectInfo; // its card is still marked under Themes
        _pick = pick;
        _pickedFor = null;
        UpdateApplyButton();
        if (galleryPick) BuildGallery();
        else UpdateActive();
    }

    void ApplyPreview_Click(object sender, RoutedEventArgs e)
    {
        switch (_pick)
        {
            case EffectInfo: Apply(); break;
            case LightingTheme t:
                _pick = null;
                Module.SetActive(t.Id);
                _lastSeenTheme = Module.EffectiveTheme;
                SeedFromTheme(_lastSeenTheme);
                BuildGallery();
                break;
        }
    }

    void CancelPreview_Click(object sender, RoutedEventArgs e)
    {
        bool effect = _pick is EffectInfo;
        Preview(null);
        if (effect) SeedFromTheme(Module.EffectiveTheme); // the controls go back to what the devices show
        else BuildGallery();
    }

    void StageTick(double now)
    {
        Module.MirrorFrames(true);
        if (_stagePreview is not { } preview) return;
        StageMode mode;
        if (PickedTheme is { } picked)
        {
            if (!ReferenceEquals(_stageTheme, picked)) { preview.SetTheme(picked); _stageTheme = picked; }
            // Without a reading, sweep through the range so a sensor theme shows what it does
            preview.SetSensor(picked.Sensor is null ? null : Module.SensorFor(picked) ?? 0.5 + 0.5 * Math.Sin(now * 0.9));
            preview.Brightness = 1;
            preview.Render(now);
            CopyPreview(preview, onlyLit: _anyLit);
            mode = StageMode.Preview;
        }
        else if (_anyLit)
        {
            for (int i = 0; i < _slots.Count; i++)
            {
                var slot = _slots[i];
                for (int z = 0; z < Stage.Items[i].Points.Length; z++)
                {
                    var span = Stage.Zone(i, z);
                    if (slot.Device is null || !Module.CopyFrame(slot.Device, z, span)) span.Clear();
                }
            }
            mode = Module.IsDark ? StageMode.Dark : StageMode.Live;
        }
        else
        {
            var theme = Module.EffectiveTheme;
            if (!ReferenceEquals(_stageTheme, theme)) { preview.SetTheme(theme); _stageTheme = theme; }
            preview.SetSensor(theme is null ? null : Module.SensorFor(theme));
            preview.Brightness = Module.IsDark ? 0 : 1;
            preview.Render(now);
            CopyPreview(preview, onlyLit: false);
            mode = StageMode.Simulated;
        }
        Stage.Present();
        ShowPill(mode);
    }

    void CopyPreview(StagePreview preview, bool onlyLit)
    {
        for (int i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            for (int z = 0; z < Stage.Items[i].Points.Length; z++)
            {
                var span = Stage.Zone(i, z);
                if (onlyLit && !slot.Lit) span.Clear();
                else preview.Colors(slot.Twin, z).CopyTo(span);
            }
        }
    }

    void ShowPill(StageMode mode)
    {
        if (_mode == mode) return;
        _mode = mode;
        var (text, bg, fg, tip) = mode switch
        {
            StageMode.Preview => ("PREVIEW", "InfoBg", "InfoText", "Only shown here. Your devices keep their lighting until you click Apply."),
            StageMode.Live => ("LIVE", "OkBg", "OkText", "Exactly the colours being sent to your devices."),
            StageMode.Dark => ("LIGHTS OFF", "NeutralBg", "NeutralText", Module.LightsOn ? "Off for now because of your settings under Games and schedule." : "Turn them back on with the switch above."),
            _ => ("SIMULATED", "NeutralBg", "NeutralText", "No device is lit by OBSO yet, so this shows how the theme would look."),
        };
        StagePillText.Text = text;
        StagePill.Background = (Brush)FindResource(bg);
        StagePillText.Foreground = StagePillDot.Fill = (Brush)FindResource(fg);
        StagePill.ToolTip = tip;
        AutomationProperties.SetName(StagePill, text);
    }

    // ── Gallery ──

    CardView MakeCard(EffectInfo info)
    {
        var thumb = new LightingStage { ShowNames = false, Pad = 6, Height = 64, Items = _thumbItems };
        AutomationProperties.SetName(thumb, $"Preview of {info.Name}");
        var thumbHost = new Border
        {
            CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Color.FromRgb(0x0c, 0x0c, 0x0b)), ClipToBounds = true,
            Child = thumb, Margin = new Thickness(0, 0, 0, 9),
        };
        var star = new ToggleButton
        {
            Style = (Style)FindResource("StarToggle"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 4, 4, 0), ToolTip = "Favourite: keep it under Favourites",
        };
        AutomationProperties.SetName(star, $"Favourite {info.Name}");
        // Click bubbles: handled here, so starring (mouse or Space) never reaches the card and applies the effect
        star.Click += (_, e) => { e.Handled = true; ToggleFavourite(info); };

        var chip = new Border
        {
            Style = (Style)FindResource("StatusChip"), Margin = new Thickness(8, 0, 0, 0),
            Child = new TextBlock { Style = (Style)FindResource("ChipText"), Text = info.Category.ToString().ToUpperInvariant() },
        };
        DockPanel.SetDock(chip, Dock.Right);
        var badges = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        if (info.Inputs.HasFlag(EffectInputs.Sensor)) badges.Children.Add(Badge("SENSOR", "InfoBg", "InfoText", "Follows a sensor reading (Monitors must be on)."));
        if (info.Inputs.HasFlag(EffectInputs.Keys)) badges.Children.Add(Badge("KEYS", "InfoBg", "InfoText", "Reacts to key presses."));
        if (info.Inputs.HasFlag(EffectInputs.Audio)) badges.Children.Add(Badge("AUDIO", "InfoBg", "InfoText", "Reacts to what the PC is playing."));
        if (info.Inputs.HasFlag(EffectInputs.Screen)) badges.Children.Add(Badge("SCREEN", "InfoBg", "InfoText", "Follows the colours on your screen."));
        if (info.Inputs.HasFlag(EffectInputs.LockState)) badges.Children.Add(Badge("LOCK KEYS", "InfoBg", "InfoText", "Shows Caps, Num and Scroll Lock (their state only, never key presses)."));
        if (info.OnCanvas) badges.Children.Add(Badge("2D", "NeutralBg", "NeutralText", "Moves across all your devices by where each LED really is."));

        var content = new StackPanel
        {
            Children =
            {
                new Grid { Children = { thumbHost, star } },
                new DockPanel { Children = { chip, new TextBlock { Text = info.Name, Style = (Style)FindResource("ItemTitle"), VerticalAlignment = VerticalAlignment.Center } } },
                new TextBlock { Text = info.Summary, Style = (Style)FindResource("Hint"), TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3, 0, 0) },
            },
        };
        if (badges.Children.Count > 0) content.Children.Add(badges);
        var card = new RadioButton
        {
            Style = (Style)FindResource("EffectCard"), GroupName = "effect", Margin = new Thickness(0, 0, 10, 10), Content = content,
            ToolTip = info.Effect.Description,
        };
        AutomationProperties.SetName(card, $"{info.Name} effect, {info.Category}");
        AutomationProperties.SetHelpText(card, $"{info.Effect.Description} Click to preview it on the picture, then apply it.");
        var view = new CardView(info, card, thumb, star);
        card.Click += (_, e) => { if (ReferenceEquals(e.OriginalSource, card)) PickEffect(info); };
        card.MouseEnter += (_, _) => Hover(view, true);
        card.MouseLeave += (_, _) => Hover(view, card.IsKeyboardFocusWithin);
        card.IsKeyboardFocusWithinChanged += (_, e) => Hover(view, (bool)e.NewValue || card.IsMouseOver);
        EffectCards.Children.Add(card);
        return view;
    }

    Border Badge(string text, string bg, string fg, string tip) => new()
    {
        Style = (Style)FindResource("StatusChip"), Background = (Brush)FindResource(bg), Margin = new Thickness(0, 0, 6, 0), ToolTip = tip,
        Child = new TextBlock { Style = (Style)FindResource("ChipText"), Text = text, Foreground = (Brush)FindResource(fg) },
    };

    void Hover(CardView view, bool on)
    {
        if (on)
        {
            if (_hovered == view) return;
            if (_hovered is { } old) DrawThumb(old, ThemeFor(old.Info), StillOf(old));
            _hovered = view;
            _thumbTheme = ThemeFor(view.Info);
        }
        else if (_hovered == view)
        {
            _hovered = null;
            DrawThumb(view, ThemeFor(view.Info), StillOf(view));
            _thumbTheme = null;
        }
    }

    /// <summary>Moments a still thumbnail may show; each card uses the brightest (ripples and comets come and go).</summary>
    static readonly double[] StillCandidates = [3.2, 1.4, 2.3, 4.6, 5.9, 7.7];
    readonly Dictionary<string, double> _stillTime = new(StringComparer.Ordinal);

    double StillOf(CardView card) => _stillTime.GetValueOrDefault(card.Info.Id, StillCandidates[0]);

    void DrawThumb(CardView card, LightingTheme? theme, double time)
    {
        var rig = _thumbRig.Preview;
        if (!ReferenceEquals(_thumbRigTheme, theme)) { rig.SetTheme(theme); _thumbRigTheme = theme; }
        rig.SetSensor(card.Info.Inputs.HasFlag(EffectInputs.Sensor) ? (card != _hovered ? ThumbSensor : 0.5 + 0.5 * Math.Sin(time * 0.9)) : null);
        rig.Render(time);
        rig.Colors(_thumbRig.Keyboard, 0).CopyTo(card.Thumb.Zone(0, 0));
        rig.Colors(_thumbRig.Fan, 0).CopyTo(card.Thumb.Zone(1, 0));
        card.Thumb.Present();
    }

    /// <summary>Redraws every card's still frame with the current colours and knobs.</summary>
    void RefreshThumbnails()
    {
        _thumbsDirty = false;
        // Filtered-out cards are drawn when they are shown again (ApplyFilter marks the thumbnails dirty)
        foreach (var card in _cards.Values.Where(c => c.Card.Visibility == Visibility.Visible))
        {
            var theme = ThemeFor(card.Info);
            if (card == _hovered) { _thumbTheme = theme; continue; }
            _stillTime[card.Info.Id] = BrightestMoment(card.Info, theme);
            DrawThumb(card, theme, StillOf(card));
        }
    }

    /// <summary>The candidate moment at which the effect lights the thumbnail most.</summary>
    double BrightestMoment(EffectInfo info, LightingTheme? theme)
    {
        var rig = _thumbRig.Preview;
        if (!ReferenceEquals(_thumbRigTheme, theme)) { rig.SetTheme(theme); _thumbRigTheme = theme; }
        rig.SetSensor(info.Inputs.HasFlag(EffectInputs.Sensor) ? ThumbSensor : null);
        double best = StillCandidates[0];
        long bestSum = -1;
        foreach (var t in StillCandidates)
        {
            rig.Render(t);
            long sum = 0;
            foreach (var c in rig.Colors(_thumbRig.Keyboard, 0)) sum += c.R + c.G + c.B;
            foreach (var c in rig.Colors(_thumbRig.Fan, 0)) sum += c.R + c.G + c.B;
            if (sum > bestSum * 1.15) { bestSum = sum; best = t; } // prefer the first moment unless another is clearly brighter
        }
        return best;
    }

    EffectChoice ChoiceFor(string effectId)
    {
        var (key, _, min, max) = SensorChoices[Math.Clamp(SensorPick.SelectedIndex, 0, SensorChoices.Length - 1)];
        return new EffectChoice(effectId, Palette.Colors, SpeedSlider.Value / 100, IntensitySlider.Value / 100, Dial.Value, key, min, max);
    }

    LightingTheme? ThemeFor(EffectInfo info)
    {
        try { return ThemeComposer.Everywhere(ChoiceFor(info.Id)); }
        catch (ThemeException) { return null; }
    }

    void BuildChips()
    {
        EffectChips.Children.Clear();
        var favs = _app.Settings.Lighting.FavouriteEffects;
        void Add(string key, string label, int count, string? tip = null)
        {
            var b = new RadioButton { Style = (Style)FindResource("SegButton"), GroupName = "effect-category", Content = $"{label} {count}", IsChecked = _filter == key, ToolTip = tip };
            AutomationProperties.SetName(b, $"{label}, {count} effects");
            b.Checked += (_, _) => { _filter = key; ApplyFilter(); };
            EffectChips.Children.Add(b);
        }
        Add("all", "All", EffectGallery.All.Count);
        Add("favourites", "★ Favourites", EffectGallery.All.Count(e => favs.Contains(e.Id)), "Effects you starred");
        foreach (var c in Enum.GetValues<EffectCategory>())
            Add(c.ToString(), c.ToString(), EffectGallery.All.Count(e => e.Category == c));
    }

    void ApplyFilter()
    {
        var favs = _app.Settings.Lighting.FavouriteEffects;
        var search = EffectSearch.Text;
        int shown = 0;
        foreach (var card in _cards.Values)
        {
            var info = card.Info;
            bool inGroup = _filter switch
            {
                "all" => true,
                "favourites" => favs.Contains(info.Id),
                var c => info.Category.ToString() == c,
            };
            bool show = inGroup && EffectGallery.Matches(info, search);
            card.Card.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show) shown++;
        }
        EffectsEmpty.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        // Cards that just came back into view may have missed a palette change while hidden
        _thumbsDirty = true;
        _thumbsDirtyAt = _clock.Elapsed.TotalSeconds;
        (EffectsEmptyTitle.Text, EffectsEmptyText.Text) = _filter == "favourites" && string.IsNullOrWhiteSpace(search)
            ? ("No favourites yet", "Star an effect (top right of its card) to keep it here.")
            : ("No effects match", "Try another word, or pick All.");
    }

    void EffectSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        EffectSearchHint.Visibility = EffectSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_effectsReady) ApplyFilter();
    }

    void ToggleFavourite(EffectInfo info)
    {
        var favs = _app.Settings.Lighting.FavouriteEffects;
        EffectFavourites.Toggle(favs, info.Id);
        _app.SaveSoon();
        RefreshFavourites();
    }

    void RefreshFavourites()
    {
        var favs = _app.Settings.Lighting.FavouriteEffects;
        foreach (var card in _cards.Values) card.Star.IsChecked = favs.Contains(card.Info.Id);
        BuildChips();
        ApplyFilter();
    }

    /// <summary>Below about 700 DIPs the controls move under the gallery.</summary>
    void EffectsLayout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < 700;
        Grid.SetRow(ControlsPanel, narrow ? 1 : 0);
        Grid.SetColumn(ControlsPanel, narrow ? 0 : 2);
        ControlsPanel.Margin = narrow ? new Thickness(0, 6, 0, 0) : new Thickness(0);
        ControlsColumn.Width = new GridLength(narrow ? 0 : 300);
        ControlsGap.Width = new GridLength(narrow ? 0 : 16);
    }

    // ── Controls ──

    /// <summary>An effect card was clicked: select it and show it on the picture (unless the devices show it already).</summary>
    void PickEffect(EffectInfo info)
    {
        SelectEffect(info);
        Preview(_appliedEffect == info.Id ? null : info);
    }

    void SelectEffect(EffectInfo info)
    {
        if (_selected.Id != info.Id) _appliedEffect = null;
        _selected = info;
        if (_cards.TryGetValue(info.Id, out var card) && card.Card.IsChecked != true) card.Card.IsChecked = true;
        SelectedName.Text = info.Name;
        SelectedChipText.Text = info.Category.ToString().ToUpperInvariant();
        SelectedDescription.Text = info.Effect.Description;
        var ps = info.Effect.Params;
        var palette = ps.FirstOrDefault(p => p.Kind == EffectParamKind.Palette);
        PaletteLabel.Text = palette?.Meaning is { } pm ? $"Colours · {pm}" : "Colours";
        Palette.MinColors = (int)Math.Max(1, palette?.Min ?? 1);
        SpeedRow.Visibility = ps.Any(p => p.Kind == EffectParamKind.Speed) ? Visibility.Visible : Visibility.Collapsed;
        var intensity = ps.FirstOrDefault(p => p.Kind == EffectParamKind.Intensity);
        IntensityRow.Visibility = intensity is null ? Visibility.Collapsed : Visibility.Visible;
        IntensityLabel.Text = intensity?.Meaning ?? "Intensity";
        DirectionRow.Visibility = ps.Any(p => p.Kind == EffectParamKind.Direction) ? Visibility.Visible : Visibility.Collapsed;
        SensorRow.Visibility = info.Inputs.HasFlag(EffectInputs.Sensor) ? Visibility.Visible : Visibility.Collapsed;
        UpdateKnobTexts();
        UpdateApplyButton();
    }

    void UpdateKnobTexts()
    {
        SpeedText.Text = $"{SpeedSlider.Value:0} %";
        IntensityText.Text = $"{IntensitySlider.Value:0} %";
        DirectionText.Text = DirectionDial.Describe(Dial.Value);
    }

    void Knob_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_effectsReady || _loadingKnobs) return;
        UpdateKnobTexts();
        KnobsChanged();
    }

    void SensorPick_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_effectsReady && !_loadingKnobs) KnobsChanged();
    }

    /// <summary>Any knob moved: previews and thumbnails follow; once the effect is applied, so do the lights.</summary>
    void KnobsChanged()
    {
        if (_loadingKnobs) return;
        _knobVersion++;
        _thumbsDirty = true;
        _thumbsDirtyAt = _clock.Elapsed.TotalSeconds;
        if (_hovered is { } h) _thumbTheme = ThemeFor(h.Info);
        if (_appliedEffect == _selected.Id) Apply();
        else Preview(_selected);
    }

    /// <summary>Starts the controls from what a theme shows (its top layer when it has layers).</summary>
    void SeedFromTheme(LightingTheme? t)
    {
        if (t is null) return;
        _ownThemeId = null;
        var look = t.ResolvedLayers.Count > 0 ? t.ResolvedLayers[^1].Look : t.Look;
        _loadingKnobs = true;
        try
        {
            Palette.Colors = look.Colors;
            SpeedSlider.Value = Math.Round(look.Speed * 100);
            IntensitySlider.Value = Math.Round(look.Intensity * 100);
            Dial.Value = look.Direction;
            int sensor = Array.FindIndex(SensorChoices, c => c.Key == t.Sensor);
            if (sensor >= 0) SensorPick.SelectedIndex = sensor;
            SelectTarget(null);
        }
        finally { _loadingKnobs = false; }
        var info = EffectGallery.Find(look.Effect.Id) ?? EffectGallery.All[0];
        SelectEffect(info);
        // A plain theme: moving a knob edits it live (it becomes "My lighting")
        _appliedEffect = t.ResolvedLayers.Count == 0 && t.Parts is null ? info.Id : null;
        UpdateApplyButton();
        _knobVersion++;
        _thumbsDirty = true;
    }

    /// <summary>Every app tick: the tray, a hotkey or a game may have changed what the lights show.</summary>
    void EffectsAppChanged()
    {
        var t = Module.EffectiveTheme;
        if (ReferenceEquals(t, _lastSeenTheme)) return;
        _lastSeenTheme = t;
        if (_pick is EffectInfo) _pick = null; // the controls it was made with are about to change
        UpdateActive();
        if (t is not null && t.Id != _ownThemeId) SeedFromTheme(t);
    }

    // ── Apply ──

    string? SelectedMask() => (TargetPick.SelectedItem as ComboBoxItem)?.Tag as string;

    string TargetName() => (TargetPick.SelectedItem as ComboBoxItem)?.Content as string ?? "all devices";

    void SelectTarget(string? mask)
    {
        foreach (ComboBoxItem item in TargetPick.Items)
            if ((item.Tag as string) == mask) { TargetPick.SelectedItem = item; return; }
        TargetPick.SelectedIndex = 0;
    }

    /// <summary>"Apply to": all devices, each lit device, and the key groups (when a lit keyboard has those keys).</summary>
    void BuildTargets()
    {
        var keep = SelectedMask();
        _loadingKnobs = true;
        try
        {
            TargetPick.Items.Clear();
            TargetPick.Items.Add(new ComboBoxItem { Content = "All devices", Tag = null });
            var lit = Stage.Items.Where(i => i.Lit).ToList();
            foreach (var slot in _slots.Select((s, i) => (s, i)).Where(p => p.s.Lit))
            {
                var found = Module.Devices.FirstOrDefault(d => ReferenceEquals(Module.OpenDevice(d), slot.s.Device));
                if (found is null) continue;
                TargetPick.Items.Add(new ComboBoxItem { Content = Stage.Items[slot.i].Name, Tag = found.Entry.Id });
            }
            var keys = lit.SelectMany(i => i.Points).SelectMany(z => z).Select(p => p.Key).OfType<string>().ToList();
            foreach (var (mask, label) in ThemeComposer.KeyGroups)
            {
                bool has = LayerMasks.Groups.TryGetValue(mask, out var test) && keys.Any(test);
                var item = new ComboBoxItem { Content = has ? label : $"{label} (needs a per-key keyboard)", Tag = mask, IsEnabled = has };
                if (!has) item.Opacity = 0.5;
                TargetPick.Items.Add(item);
            }
            SelectTarget(keep);
        }
        finally { _loadingKnobs = false; }
        UpdateApplyButton();
    }

    void TargetPick_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_effectsReady || _loadingKnobs) return;
        _appliedEffect = null; // a new target only takes effect on Apply
        _knobVersion++;
        Preview(_selected);
        UpdateApplyButton();
    }

    void UpdateApplyButton()
    {
        if (ApplyButton is null) return;
        var mask = SelectedMask();
        ApplyButton.Content = mask is null ? "Apply to all devices" : $"Apply to {TargetName()}";
        ApplyPreviewButton.Content = _pick is EffectInfo && mask is not null ? ApplyButton.Content : "Apply";
        AutomationProperties.SetName(ApplyButton, $"Apply {_selected.Name} to {(mask is null ? "all devices" : TargetName())}");
    }

    void Apply_Click(object sender, RoutedEventArgs e) => Apply();

    /// <summary>
    /// Lights the devices with the selected effect at once (to all devices, or as a masked layer on
    /// top of what shows now) and saves it as "My lighting" a moment later, so dragging a slider
    /// doesn't write a file per step.
    /// </summary>
    void Apply()
    {
        var mask = SelectedMask();
        try
        {
            var id = ThemeComposer.PickLiveId(i => Module.Library.Find(i)?.Theme);
            var t = ThemeComposer.Apply(Module.EffectiveTheme, ChoiceFor(_selected.Id), mask is null ? null : [mask], id, label: LabelOf);
            _ownThemeId = t.Id;
            _lastSeenTheme = t;
            Module.ShowComposed(t);
            _pendingSave = t;
            _saveTimer.Stop();
            _saveTimer.Start();
            _appliedEffect = _selected.Id;
            _pick = null;
            UpdateActive();
            EffectStatus.Foreground = (Brush)FindResource("Muted");
            EffectStatus.Text = mask is null ? $"{_selected.Name} is on all your devices. Changes apply as you make them."
                : $"{_selected.Name} is on {TargetName()}, on top of the rest. Changes apply as you make them.";
        }
        catch (ThemeException ex)
        {
            EffectStatus.Foreground = (Brush)FindResource("DangerText");
            EffectStatus.Text = ex.Message;
        }
    }

    string LabelOf(string mask)
    {
        if (mask.StartsWith('@')) return ThemeComposer.GroupLabel(mask);
        var d = Module.Devices.FirstOrDefault(x => string.Equals(x.Entry.Id, mask, StringComparison.OrdinalIgnoreCase));
        return d is null ? mask : $"{d.Entry.Vendor} {d.Entry.Product}";
    }

    void SaveNow()
    {
        _saveTimer.Stop();
        if (_pendingSave is not { } t) return;
        _pendingSave = null;
        try
        {
            Module.SaveComposed(t);
            _lastSeenTheme = Module.EffectiveTheme;
            BuildGallery();
        }
        catch (ThemeException ex)
        {
            EffectStatus.Foreground = (Brush)FindResource("DangerText");
            EffectStatus.Text = $"It's on your devices, but couldn't be saved: {ex.Message}";
        }
    }

    void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        SaveRow.Visibility = Visibility.Visible;
        if (SaveName.Text.Length == 0) SaveName.Text = $"My {_selected.Name.ToLowerInvariant()}";
        SaveName.Focus();
        SaveName.SelectAll();
    }

    void SaveName_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { SaveTheme_Click(sender, e); e.Handled = true; }
    }

    /// <summary>Saves what the devices show now under a name of its own.</summary>
    void SaveTheme_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingSave is not null) SaveNow();
        var name = SaveName.Text.Trim();
        if (name.Length == 0) { SaveName.Focus(); return; }
        if (Module.EffectiveTheme is not { } current) return;
        var id = new string([.. name.ToLowerInvariant().Select(ch => ch is >= 'a' and <= 'z' or >= '0' and <= '9' ? ch : '-')]).Trim('-');
        while (id.Contains("--", StringComparison.Ordinal)) id = id.Replace("--", "-", StringComparison.Ordinal);
        if (id.Length < 2) id = "my-theme";
        if (id.Length > 40) id = id[..40].TrimEnd('-');
        if (id == ThemeComposer.LiveId) id += "-copy";
        if (Module.Library.Find(id) is { BuiltIn: true }) id += "-mine";
        if (Module.Library.Find(id) is { BuiltIn: false } existing
            && MessageBox.Show(Window.GetWindow(this), $"Replace your theme \"{existing.Theme.Name}\"?", "OBSO HW Assistant", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        try
        {
            var copy = ThemeFile.Parse(ThemeFile.Serialize(current));
            copy.Id = id;
            copy.Name = name;
            copy.Author = "";
            ThemeFile.Validate(copy);
            Module.SaveComposed(copy);
            _lastSeenTheme = Module.EffectiveTheme;
            _ownThemeId = id;
            SaveRow.Visibility = Visibility.Collapsed;
            SaveName.Clear();
            BuildGallery();
            BuildPresets();
            EffectStatus.Foreground = (Brush)FindResource("Muted");
            EffectStatus.Text = $"Saved as “{name}”. It's under Themes → My themes.";
        }
        catch (ThemeException ex)
        {
            EffectStatus.Foreground = (Brush)FindResource("DangerText");
            EffectStatus.Text = ex.Message;
        }
    }

    /// <summary>Palette presets: the colours of every theme in the library.</summary>
    void BuildPresets() =>
        Palette.SetPresets([.. Module.Library.Themes.Select(e => (e.Theme.Name, e.Theme.Colors)).DistinctBy(p => string.Join(",", p.Colors))]);
}
