using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using Obso.HwAssistant.Sdk.Devices;
using Obso.HwAssistant.Sdk.Lighting;
using ObsoHwAssistant.Controls;

namespace ObsoHwAssistant.Modules.Lighting;

/// <summary>
/// "Calibrate keys…" (#60): lights one matrix cell of the keyboard at a time (bright white, the rest
/// dim) and asks which key lit up. The answer is a key press in this window, a click on the key in the
/// picture, or Not a key / Underglow / Skip. Key presses are read only from this window's own
/// <see cref="UIElement.PreviewKeyDown"/> while it has focus (no keyboard hook, nothing global), are
/// marked handled so they do nothing else, and only the key's layout name is kept. Finish shows what
/// changed against the built-in layout, with Save (for this PC), Export JSON and Discard.
/// </summary>
public sealed class KeyCalibrationWindow : Window
{
    const string Caption = "OBSO HW Assistant";
    static readonly Rgb RecordedColour = new(0x40, 0xD6, 0x8C);
    static readonly Rgb ExpectedColour = new(0x70, 0x5A, 0x20);

    readonly LightingModule _module;
    readonly FoundDevice _device;
    readonly KeyLayout _shipped;
    readonly Dictionary<string, int> _shippedCell;
    readonly bool _canProbe;
    KeyCalibration? _session;
    bool _running;      // the engine is lighting cells for us
    bool _settled;      // saved, discarded or cancelled: close without asking
    KeyLayout? _result;

    // Calibration view
    readonly ContentControl _host = new();
    readonly TextBlock _instruction = new() { FontSize = 22, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _expected = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    readonly TextBlock _progressText = new() { Margin = new Thickness(0, 10, 0, 4) };
    readonly ProgressBar _progress = new() { Height = 6, Minimum = 0 };
    readonly TextBlock _feedback = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), MinHeight = 20 };
    readonly LightingStage _stage = new() { Height = 300, Margin = new Thickness(0, 12, 0, 0), Cursor = Cursors.Hand, ShowNames = false };
    readonly Button _notKey, _underglow, _skip, _undo, _finish;
    // Which key events record a key, pause capture or cancel (SDK, tested)
    readonly KeyCapture _capture = new();
    readonly TextBlock _pausedBanner = new()
    {
        Text = "Key capture paused. Keys don't record anything: Tab moves between the buttons, Space or Enter presses one, Esc cancels. Press Ctrl+Shift+P (or untick the switch) to capture keys again.",
        TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold,
    };
    readonly Border _pausedBox = new() { Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed };
    readonly CheckBox _pauseCapture = new() { Focusable = false, Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };

    public KeyCalibrationWindow(LightingModule module, FoundDevice device, KeyLayout shipped)
    {
        _module = module;
        _device = device;
        _shipped = shipped;
        _shippedCell = shipped.Keys.ToDictionary(k => k.Key, k => k.Row * shipped.Matrix.Cols + k.Col, StringComparer.Ordinal);
        _canProbe = module.CanProbeExtraRow(device);

        Title = $"Calibrate keys: {device.Entry.Vendor} {device.Entry.Product}";
        Width = 1000;
        Height = 760;
        MinWidth = 760;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        SetResourceReference(BackgroundProperty, "Bg");
        SetResourceReference(ForegroundProperty, "Text");
        SetResourceReference(FontFamilyProperty, "UiFont");

        _notKey = ActionButton("Not a key", "Nothing visible lit up: this cell has no LED.", () => Answer(s => s.RecordNotAKey(), "No key here."));
        _underglow = ActionButton("Underglow", "An underglow LED lit up (under or around the keyboard). They are numbered in the order you find them; go around the outline clockwise from the bottom-left corner if you can.",
            () => Answer(s => s.RecordUnderglow(), $"Underglow LED {_session?.NextUnderglow}."));
        _skip = ActionButton("Skip", "Not sure: keep what the built-in layout says for this cell.", () => Answer(s => s.Skip(), "Skipped: the built-in layout is kept for this cell."));
        _undo = ActionButton("Undo", "Take back the last answer and light that cell again.", Undo);
        _finish = ActionButton("Finish…", "See what changed and save it. Cells you didn't reach keep the built-in layout.", Finish);

        var item = StageItemFor(shipped);
        _stage.Items = [item];
        _stage.MouseLeftButtonUp += Stage_Click;
        _pauseCapture.Style = (Style)FindResource("Toggle");
        _pausedBox.Style = (Style)FindResource("WarnBanner");
        _pausedBanner.SetResourceReference(TextBlock.ForegroundProperty, "WarnText");
        _pausedBox.Child = _pausedBanner;
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_pausedBanner, System.Windows.Automation.AutomationLiveSetting.Assertive);
        _pauseCapture.Content = "Pause key capture (Ctrl+Shift+P)";
        _pauseCapture.ToolTip = "Pause reading key presses so you can use the buttons with the keyboard (Tab, Space, Enter). Ctrl+Shift+P switches back.";
        System.Windows.Automation.AutomationProperties.SetName(_pauseCapture, "Pause key capture");
        System.Windows.Automation.AutomationProperties.SetAcceleratorKey(_pauseCapture, "Ctrl+Shift+P");
        _pauseCapture.Click += (_, _) => SetCapturePaused(_pauseCapture.IsChecked == true);
        System.Windows.Automation.AutomationProperties.SetName(_stage, "Keyboard picture: click the key that is lit");

        _host.Content = StartView();
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, IsTabStop = false, Content = _host, Padding = new Thickness(28, 22, 28, 22) };

        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
        Closing += OnClosing;
        Closed += (_, _) => Stop();
    }

    static StageItem StageItemFor(KeyLayout layout)
    {
        var geometry = new DeviceGeometry([LedLayout.FromKeys(layout)]);
        var placement = new Placement(0.5, 0.5);
        return new StageItem("", DeviceKind.Keyboard, true, geometry, layout, LightingCanvas.Bake(geometry, placement), placement);
    }

    Button ActionButton(string text, string tip, Action click)
    {
        // Not focusable while capturing: every key press belongs to the calibration, so Space or Enter must
        // never press a button. Pausing key capture (Ctrl+Shift+P) makes them focusable for keyboard use.
        var b = new Button { Content = text, Style = (Style)FindResource("GhostButton"), Margin = new Thickness(0, 0, 10, 0), MinWidth = 100, Focusable = false, ToolTip = tip };
        System.Windows.Automation.AutomationProperties.SetName(b, text.TrimEnd('…'));
        System.Windows.Automation.AutomationProperties.SetHelpText(b, tip);
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>
    /// Pauses or resumes reading key presses. While paused, keys work as usual in this window (Tab moves
    /// between the buttons, Space and Enter press them); while capturing, the buttons can't take focus.
    /// </summary>
    void SetCapturePaused(bool paused)
    {
        _capture.Paused = paused;
        ShowCaptureState();
        if (!_running) return;
        if (paused) Update("Key capture paused.");
        else Update("Key capture on: press the lit key.");
    }

    /// <summary>Banner, toggle, button focusability and keyboard focus for the current capture state (also after Back).</summary>
    void ShowCaptureState()
    {
        bool paused = _capture.Paused;
        _pausedBox.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        _pauseCapture.IsChecked = paused;
        _pauseCapture.Focusable = paused;
        foreach (var b in new[] { _notKey, _underglow, _skip, _undo, _finish }) b.Focusable = paused;
        _pauseCapture.Content = paused ? "Resume key capture (Ctrl+Shift+P)" : "Pause key capture (Ctrl+Shift+P)";
        System.Windows.Automation.AutomationProperties.SetName(_pauseCapture, paused ? "Resume key capture" : "Pause key capture");
        if (!_running) return;
        if (paused) (_notKey.IsEnabled ? _notKey : _undo.IsEnabled ? _undo : _finish).Focus();
        else Keyboard.Focus(this);
    }

    // ── Start ──────────────────────────────────────────────────────────────────

    StackPanel StartView()
    {
        var p = new StackPanel { MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
        p.Children.Add(new TextBlock { Text = "Calibrate keys", Style = (Style)FindResource("H1") });
        p.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("PageIntro"), Margin = new Thickness(0, 6, 0, 0),
            Text = $"OBSO lights the keyboard's LEDs one at a time, bright white, with everything else dim. For each one, press the key that lit up, " +
                   $"or click it on the picture. If nothing visible lit up, click Not a key; if a light under or around the keyboard lit up, click Underglow. " +
                   $"There are {_shipped.Matrix.Rows * _shipped.Matrix.Cols} cells; you can stop at any time with Finish, and cells you didn't reach keep the built-in layout.",
        });
        p.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap,
            Text = "Key presses are read only by this window while it is in front, and only the key's name is kept. Keys Windows doesn't see " +
                   "(M1–M5, Fn, the logo, media keys) and keys Windows acts on itself (Esc, Win, Alt+Tab): click them on the picture. " +
                   "Esc cancels. Ctrl+Shift+P pauses key capture so the buttons can be used with Tab, Space and Enter. Your other devices keep their theme; the keyboard gets its theme back when this window closes.",
        });
        if (_module.IsDark)
            p.Children.Add(new TextBlock { Style = (Style)FindResource("WarnHint"), Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap,
                Text = "Lighting is off or paused right now (Lights on, screen off or locked), so nothing will light up until it is on again." });

        CheckBox? probe = null;
        if (_canProbe)
        {
            probe = new CheckBox
            {
                Style = (Style)FindResource("Toggle"), Margin = new Thickness(0, 16, 0, 0),
                Content = $"Probe for row {_shipped.Matrix.Rows + 1}",
                ToolTip = $"The built-in file says {_shipped.Matrix.Rows} rows, but some sources say this keyboard has {_shipped.Matrix.Rows + 1}. " +
                          "OBSO sends one dark frame for that row (the same kind of frame it always sends; nothing is saved on the keyboard) and goes on only if the keyboard accepts it.",
            };
            p.Children.Add(probe);
            p.Children.Add(new TextBlock { Style = (Style)FindResource("Hint"), Margin = new Thickness(52, 4, 0, 0), TextWrapping = TextWrapping.Wrap,
                Text = $"If the keyboard accepts it, row {_shipped.Matrix.Rows + 1} comes after the others. Saved layouts keep {_shipped.Matrix.Rows} rows (that's how OBSO drives this keyboard); export the full result to change the device file." });
        }
        var status = new TextBlock { Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap };
        var start = new Button { Content = "Start", Style = (Style)FindResource("PrimaryButton"), MinWidth = 110 };
        var cancel = new Button { Content = "Cancel", Style = (Style)FindResource("GhostButton"), MinWidth = 90, Margin = new Thickness(10, 0, 0, 0) };
        cancel.Click += (_, _) => { _settled = true; Close(); };
        start.Click += async (_, _) =>
        {
            start.IsEnabled = false;
            bool extra = false;
            if (probe?.IsChecked == true)
            {
                status.Text = "Asking the keyboard…";
                RowProbeResult? answer;
                try { answer = await _module.ProbeExtraRowAsync(_device); }
                catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { answer = null; status.Text = $"The keyboard didn't answer: {e.Message}"; }
                extra = answer == RowProbeResult.Accepted;
                if (!IsLoaded) return; // closed while the keyboard was answering
                MessageBox.Show(this, answer switch
                {
                    RowProbeResult.Accepted => $"The keyboard accepted a frame for row {_shipped.Matrix.Rows + 1}. Its cells come after the others; if nothing lights up there, answer Not a key.",
                    RowProbeResult.Rejected => $"The keyboard rejected a frame for row {_shipped.Matrix.Rows + 1}, so it has no more rows. Calibrating {_shipped.Matrix.Rows} rows.",
                    _ => $"The keyboard gave no clear answer for row {_shipped.Matrix.Rows + 1}, so it won't be used. Calibrating {_shipped.Matrix.Rows} rows.",
                }, Caption, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            if (!IsLoaded) return;
            _session = new KeyCalibration(_shipped, extra);
            if (!_module.BeginCalibration(_device, extra))
            {
                MessageBox.Show(this, "The keyboard isn't lit by OBSO right now (or another calibration is still ending), so it can't be calibrated. Switch it on under Devices and try again.",
                    Caption, MessageBoxButton.OK, MessageBoxImage.Warning);
                _settled = true;
                Close();
                return;
            }
            _running = true;
            _host.Content = CalibrationView();
            Update(null);
            Keyboard.Focus(this);
        };
        p.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 20, 0, 0), Children = { start, cancel } });
        p.Children.Add(status);
        return p;
    }

    // ── Calibrating ────────────────────────────────────────────────────────────

    StackPanel CalibrationView()
    {
        var p = new StackPanel();
        p.Children.Add(_instruction);
        _expected.SetResourceReference(TextBlock.ForegroundProperty, "Text2");
        p.Children.Add(_expected);
        _progressText.SetResourceReference(TextBlock.ForegroundProperty, "Text2");
        p.Children.Add(_progressText);
        p.Children.Add(_progress);
        p.Children.Add(_feedback);
        p.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0), Children = { _notKey, _underglow, _skip, _undo, _finish } });
        if (_pauseCapture.Parent is Panel old) old.Children.Remove(_pauseCapture);
        p.Children.Add(_pauseCapture);
        if (_pausedBox.Parent is Panel oldBox) oldBox.Children.Remove(_pausedBox);
        p.Children.Add(_pausedBox);
        p.Children.Add(_stage);
        p.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap,
            Text = "Green: keys recorded so far. Amber: where the built-in file puts the lit cell. Click a key to record it for the lit cell. Esc cancels. " +
                   "Ctrl+Shift+P pauses key capture so the buttons can be used with Tab, Space and Enter (and resumes it).",
        });
        return p;
    }

    void Update(string? feedback, bool error = false)
    {
        var s = _session!;
        int n = s.Position, total = s.Count;
        _progress.Maximum = total;
        _progress.Value = n;
        if (s.Current is { } cell)
        {
            int row = cell / s.Cols, col = cell % s.Cols;
            _instruction.Text = "Press the key that is lit white now.";
            _progressText.Text = $"Cell {n + 1} of {total} · row {row + 1}, column {col + 1}{(s.IsExtraRow(cell) ? " (probe row)" : "")}";
            var shippedKey = s.ShippedKeyAt(cell);
            var edge = (_shipped.Edge ?? []).FindIndex(e => e.Row == row && e.Col == col);
            _expected.Text = shippedKey is not null ? $"The built-in file says this cell is {Describe(shippedKey.Key)}."
                : edge >= 0 ? $"The built-in file says this cell is underglow LED {edge + 1}."
                : "The built-in file has nothing on this cell.";
            _module.SetCalibrationCell(cell);
        }
        else
        {
            _instruction.Text = "Every cell has an answer.";
            _progressText.Text = $"{total} of {total} cells";
            _expected.Text = "Click Finish to see what changed and save it.";
            _module.SetCalibrationCell(-1);
        }
        _feedback.Text = feedback ?? "";
        _feedback.SetResourceReference(TextBlock.ForegroundProperty, error ? "WarnText" : "OkText");
        _notKey.IsEnabled = _underglow.IsEnabled = _skip.IsEnabled = !s.IsDone;
        _undo.IsEnabled = n > 0;
        Paint();
    }

    string Describe(string key) =>
        _shipped.Keys.FirstOrDefault(k => k.Key == key)?.Label is { Length: > 0 } label && !string.Equals(label, key, StringComparison.OrdinalIgnoreCase) ? $"{label} ({key})" : key;

    /// <summary>The picture: recorded keys green, the built-in file's key for the lit cell amber.</summary>
    void Paint()
    {
        var s = _session!;
        var colours = _stage.Zone(0, 0);
        colours.Clear();
        foreach (var r in s.Records)
            if (r.Mark == CellMark.Key && _shippedCell.TryGetValue(r.Key!, out var at) && at < colours.Length) colours[at] = RecordedColour;
        if (s.Current is { } cell && cell < colours.Length && s.ShippedKeyAt(cell) is not null && colours[cell] == default) colours[cell] = ExpectedColour;
        _stage.Present();
    }

    void Answer(Func<KeyCalibration, CalibrationResult> record, string done)
    {
        if (_session is not { } s || !_running) return;
        var r = record(s);
        Update(r switch
        {
            CalibrationResult.Recorded => done,
            CalibrationResult.Finished => "Every cell has an answer already. Click Finish, or Undo to change one.",
            _ => "That couldn't be recorded.",
        }, r != CalibrationResult.Recorded);
    }

    void RecordKey(string name)
    {
        if (_session is not { } s || !_running) return;
        var r = s.RecordKey(name);
        string text;
        if (r == CalibrationResult.DuplicateKey && s.CellOf(name) is { } other)
            text = $"{Describe(name)} is already recorded (row {other / s.Cols + 1}, column {other % s.Cols + 1}). A key lights only one cell: Undo back to it to change it, or Skip this one.";
        else
            text = r switch
            {
                CalibrationResult.Recorded => $"Recorded {Describe(name)}.",
                CalibrationResult.Finished => "Every cell has an answer already. Click Finish, or Undo to change one.",
                _ => $"'{name}' can't be used as a key name.",
            };
        Update(text, r != CalibrationResult.Recorded);
    }

    void Undo()
    {
        if (_session is not { } s || !_running) return;
        Update(s.Undo() ? "Took back the last answer." : "Nothing to undo.");
    }

    void Stage_Click(object sender, MouseButtonEventArgs e)
    {
        if (!_running || _stage.HitTest(e.GetPosition(_stage)) is not { } hit) return;
        var key = _session!.ShippedKeyAt(hit.Led);
        _capture.Reset(); // a Shift held while clicking is not a key press of its own
        if (key is not null) RecordKey(key.Key);
    }

    // ── Keys: this window only ─────────────────────────────────────────────────

    void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_running) return;
        var key = e.Key switch { Key.System => e.SystemKey, Key.ImeProcessed => e.ImeProcessedKey, Key.DeadCharProcessed => e.DeadCharProcessedKey, _ => e.Key };
        var step = _capture.KeyDown(KeyInterop.VirtualKeyFromKey(key), e.IsRepeat, Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift));
        Do(step, e);
    }

    void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (!_running) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        Do(_capture.KeyUp(KeyInterop.VirtualKeyFromKey(key)), e);
    }

    void Do(CaptureStep step, KeyEventArgs e)
    {
        if (step.Handled) e.Handled = true; // while capturing nothing else in the app (or Windows' menu handling) acts on keys
        switch (step.Action)
        {
            case CaptureAction.TogglePause: SetCapturePaused(!_capture.Paused); break;
            case CaptureAction.Cancel: AskCancel(); break;
            case CaptureAction.Record: RecordPress(KeyInterop.KeyFromVirtualKey(step.VirtualKey), step.Extended); break;
        }
    }

    void RecordPress(Key key, bool? extended = null)
    {
        if (!_running) return;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        // Bit 24 of the key message: the "extended" flag that tells numpad Enter from Enter, and the
        // navigation block from the numpad with Num Lock off. Read from the message being handled now.
        bool ext = extended ?? ((ComponentDispatcher.CurrentKeyboardMessage.lParam.ToInt64() >> 24) & 1) != 0;
        if (KeyNames.FromVirtualKey(vk, ext) is { } name) RecordKey(name);
        else Update($"OBSO doesn't know that key ({key}). Click it on the picture, or Skip.", error: true);
    }

    void AskCancel()
    {
        if (MessageBox.Show(this, "Stop calibrating? Nothing is saved, and the keyboard goes back to its theme. (To record Esc for the lit cell, click it on the picture.)",
                Caption, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _settled = true;
        Close();
    }

    void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_settled || _session is not { Position: > 0 }) return;
        if (MessageBox.Show(this, "Close without saving? The answers so far are lost.", Caption, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            e.Cancel = true;
    }

    /// <summary>Hands the keyboard back to its theme. Safe to call more than once.</summary>
    void Stop()
    {
        if (!_running) return;
        _running = false;
        _module.EndCalibration();
    }

    // ── Finish ─────────────────────────────────────────────────────────────────

    void Finish()
    {
        if (_session is not { } s) return;
        KeyLayout full;
        try { full = s.BuildLayout(DateOnly.FromDateTime(DateTime.Now)); }
        catch (KeyLayoutException e)
        {
            Update($"There's nothing to save yet: {e.Message}", error: true);
            return;
        }
        Stop(); // the keyboard shows its theme again while the summary is open
        _result = full;
        _host.Content = SummaryView(full);
    }

    StackPanel SummaryView(KeyLayout full)
    {
        var s = _session!;
        int baseRows = s.BaseRows;
        var diff = KeyCalibration.Diff(_shipped, full);
        var p = new StackPanel { MaxWidth = 820, HorizontalAlignment = HorizontalAlignment.Left };
        p.Children.Add(new TextBlock { Text = "What changed", Style = (Style)FindResource("H1") });
        p.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("PageIntro"), Margin = new Thickness(0, 6, 0, 0),
            Text = $"Compared with the built-in layout. {s.Position} of {s.Count} cells answered{(full.Verified ? "; every cell was checked, so the layout is marked verified." : ".")}",
        });
        foreach (var line in diff.Describe())
            p.Children.Add(new TextBlock { Text = "•  " + line, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        bool grew = full.Matrix.Rows > baseRows;
        if (grew)
            p.Children.Add(new TextBlock
            {
                Style = (Style)FindResource("WarnHint"), Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap,
                Text = $"Keys or underglow were found in row {baseRows + 1}. OBSO drives this keyboard with {baseRows} rows until its device file says otherwise, " +
                       $"so Save keeps the first {baseRows} rows for this PC. Export the full layout and attach it to an issue or pull request to change the device file.",
            });
        p.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap,
            Text = $"Save keeps it for this PC only ({Path.Combine(DeviceScanner.UserLayoutsFolder, full.Id + ".json")}); the Lighting page then says \"Calibrated on this PC\" and can reset to the built-in layout. " +
                   "Export JSON writes a file in the same format as devices/layouts, for a pull request.",
        });
        var status = new TextBlock { Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap };

        var save = new Button { Content = "Save", Style = (Style)FindResource("PrimaryButton"), MinWidth = 100, Margin = new Thickness(0, 0, 10, 0) };
        var export = new Button { Content = "Export JSON…", Style = (Style)FindResource("GhostButton"), Margin = new Thickness(0, 0, 10, 0) };
        var back = new Button { Content = "Back", Style = (Style)FindResource("GhostButton"), Margin = new Thickness(0, 0, 10, 0), ToolTip = "Go back and keep calibrating." };
        var discard = new Button { Content = "Discard", Style = (Style)FindResource("GhostButton") };
        save.Click += (_, _) =>
        {
            try
            {
                var local = grew ? s.BuildLayout(DateOnly.FromDateTime(DateTime.Now), baseRows) : full;
                _module.SaveCalibratedLayout(_device, local);
                _settled = true;
                Close();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or KeyLayoutException)
            {
                status.Text = $"Couldn't save: {e.Message}";
                status.SetResourceReference(TextBlock.ForegroundProperty, "ErrorText");
            }
        };
        export.Click += (_, _) =>
        {
            if (Export(full) is { } path)
            {
                status.Text = $"Exported to {path}.";
                status.SetResourceReference(TextBlock.ForegroundProperty, "OkText");
            }
        };
        back.Click += (_, _) =>
        {
            if (!_module.BeginCalibration(_device, s.ProbesExtraRow))
            {
                status.Text = "The keyboard can't be lit for calibration right now (is it still switched on under Devices?).";
                return;
            }
            _running = true;
            _host.Content = CalibrationView();
            Update(_capture.Paused ? "Key capture is still paused." : null);
            Dispatcher.BeginInvoke(ShowCaptureState, System.Windows.Threading.DispatcherPriority.Loaded); // focus once the view is in place
        };
        discard.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Discard this calibration? Nothing is saved.", Caption, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            _settled = true;
            Close();
        };
        p.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 18, 0, 0), Children = { save, export, back, discard } });
        p.Children.Add(status);
        return p;
    }

    /// <summary>Writes the layout to a file the user picks: a new temp file next to it, then moved over it.</summary>
    string? Export(KeyLayout layout)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Export calibrated layout",
            Filter = "Key layout (*.json)|*.json",
            FileName = layout.Id + ".json",
            AddExtension = true,
            OverwritePrompt = true,
        };
        if (dlg.ShowDialog(this) != true) return null;
        var path = dlg.FileName;
        var tmp = Path.Combine(Path.GetDirectoryName(path) ?? ".", $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var json = KeyLayoutOverrides.Serialize(layout);
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var w = new StreamWriter(fs, new System.Text.UTF8Encoding(false)))
            {
                w.Write(json);
                w.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or KeyLayoutException or NotSupportedException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { /* cleanup is best effort */ }
            MessageBox.Show(this, $"Couldn't export: {e.Message}", Caption, MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
    }

    /// <summary>Opens the window for a keyboard. Does nothing if it has no built-in layout.</summary>
    public static void Show(LightingModule module, FoundDevice device, DependencyObject owner)
    {
        if (DeviceScanner.BuiltInLayoutFor(device.Entry) is not { } shipped) return;
        var w = new KeyCalibrationWindow(module, device, shipped) { Owner = GetWindow(owner) };
        w.ShowDialog();
    }
}
