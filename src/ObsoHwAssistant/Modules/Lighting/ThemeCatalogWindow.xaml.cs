using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Obso.HwAssistant.Sdk.Lighting;
using ObsoHwAssistant.Controls;

namespace ObsoHwAssistant.Modules.Lighting;

/// <summary>
/// Browse and install community themes. Network is used only from here, and only after the window opens
/// or the user presses a button in it. Previews are fetched on request (one small file each), verified
/// like an install, and then animated with the same <see cref="LedStrip"/> the gallery uses.
/// </summary>
public partial class ThemeCatalogWindow : Window, IDisposable
{


    readonly ThemeLibrary _library;
    readonly Action _installed;
    readonly DispatcherTimer _frame;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly Dictionary<string, (byte[] Data, LightingTheme Theme)> _verified = [];
    readonly List<(LightingTheme Theme, LedStrip Strip)> _live = [];
    // Cancelled when the window closes, which aborts any request in flight. After that no UI is touched.
    // Deliberate choice: closing the window cancels downloads, so an install that has not started saving
    // never does. Saving itself is one synchronous write on the UI thread, so a close can't interrupt it:
    // an install that has begun finishes, and the Lighting gallery is refreshed right after.
    readonly CancellationTokenSource _cts = new();
    bool _closed;
    IReadOnlyList<CatalogEntry> _entries = [];

    public ThemeCatalogWindow(ThemeLibrary library, Action installed)
    {
        _library = library;
        _installed = installed;
        InitializeComponent();
        _frame = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) => RenderFrame(), Dispatcher);
        Loaded += async (_, _) => await LoadAsync();
        Closed += (_, _) => { _closed = true; _frame.Stop(); _cts.Cancel(); Dispose(); };
    }

    public void Dispose()
    {
        _cts.Dispose();
        GC.SuppressFinalize(this);
    }

    void RenderFrame()
    {
        double t = _clock.Elapsed.TotalSeconds;
        foreach (var (theme, strip) in _live) strip.Render(theme, t, null);
    }

    async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    async Task LoadAsync()
    {
        RefreshButton.IsEnabled = false;
        SetStatus("Loading the catalog…", error: false);
        List.Children.Clear();
        _live.Clear();
        _frame.Stop();
        try
        {
            _entries = await CatalogClient.GetIndexAsync(_cts.Token);
            if (_closed) return;
            SetStatus(_entries.Count == 0 ? "The catalog has no themes yet." : $"{_entries.Count} theme{(_entries.Count == 1 ? "" : "s")} available.", error: false);
            BuildList();
        }
        catch (Exception) when (_closed) { return; }
        catch (Exception ex) { SetStatus(Reason(ex), error: true); }
        finally { if (!_closed) RefreshButton.IsEnabled = true; }
    }

    void BuildList()
    {
        List.Children.Clear();
        _live.Clear();
        foreach (var entry in _entries) List.Children.Add(BuildCard(entry));
        if (_live.Count > 0 && !_closed) _frame.Start(); else _frame.Stop();
    }

    Border BuildCard(CatalogEntry entry)
    {
        var installed = _library.Find(entry.Id) is not null;
        var body = new StackPanel();

        if (_verified.TryGetValue(entry.Id, out var v))
        {
            var strip = new LedStrip(16, 10, 2) { Margin = new Thickness(0, 0, 0, 10) };
            _live.Add((v.Theme, strip));
            body.Children.Add(strip);
        }
        else
        {
            var preview = new Button { Style = (Style)FindResource("GhostButton"), Content = "Preview", Margin = new Thickness(0, 0, 0, 10), HorizontalAlignment = HorizontalAlignment.Stretch, ToolTip = "Downloads and checks the theme, then plays it here. Nothing is saved." };
            System.Windows.Automation.AutomationProperties.SetName(preview, $"Preview {entry.Name}");
            preview.Click += async (_, _) => await FetchAsync(entry, install: false, preview);
            body.Children.Add(preview);
        }

        body.Children.Add(new TextBlock { Text = entry.Name, Style = (Style)FindResource("ItemTitle"), ToolTip = entry.Name });
        var effect = Effects.Find(entry.Effect)?.Name ?? entry.Effect;
        var category = entry.Category.Length > 0 ? $"{char.ToUpperInvariant(entry.Category[0])}{entry.Category[1..]} · " : "";
        body.Children.Add(new TextBlock { Text = $"{category}{effect} · by {(entry.Author.Length > 0 ? entry.Author : "unknown")}", Style = (Style)FindResource("Hint"), TextTrimming = TextTrimming.CharacterEllipsis });
        if (entry.Description.Length > 0)
            body.Children.Add(new TextBlock { Text = entry.Description, Style = (Style)FindResource("Hint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), MaxHeight = 66 });

        if (installed)
            body.Children.Add(new TextBlock { Text = "Installed", FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("OkText"), Margin = new Thickness(0, 10, 0, 0) });
        else
        {
            var install = new Button { Style = (Style)FindResource("GhostButton"), Content = "Install", Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
            System.Windows.Automation.AutomationProperties.SetName(install, $"Install {entry.Name}");
            install.Click += async (_, _) => await FetchAsync(entry, install: true, install);
            body.Children.Add(install);
        }

        return new Border { Style = (Style)FindResource("CardBorder"), Width = 214, Margin = new Thickness(0, 0, 10, 10), Padding = new Thickness(12), Child = body };
    }

    async Task FetchAsync(CatalogEntry entry, bool install, Button button)
    {
        button.IsEnabled = false;
        SetStatus($"Downloading “{entry.Name}”…", error: false);
        try
        {
            if (!_verified.TryGetValue(entry.Id, out var v))
            {
                v = await CatalogClient.GetThemeAsync(entry, _cts.Token);
                if (_closed) return;
                _verified[entry.Id] = v;
            }
            if (install)
            {
                _library.Install(v.Data); // validates again, re-serialises, saves under the id, reloads the library
                _installed();
                SetStatus($"Installed “{entry.Name}”. Pick it under Themes to use it.", error: false);
            }
            else SetStatus($"Previewing “{entry.Name}”.", error: false);
            BuildList();
        }
        catch (Exception) when (_closed) { }
        catch (Exception ex)
        {
            SetStatus(Reason(ex), error: true);
            button.IsEnabled = true;
        }
    }

    static string Reason(Exception e) => e switch
    {
        CatalogException or ThemeException => e.Message,
        IOException or UnauthorizedAccessException => $"Couldn't save the theme: {e.Message}",
        _ => $"Something went wrong: {e.Message}",
    };

    void SetStatus(string text, bool error)
    {
        Status.Text = text;
        Status.Foreground = (Brush)FindResource(error ? "DangerText" : "Text2");
    }
}
