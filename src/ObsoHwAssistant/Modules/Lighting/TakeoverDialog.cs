using System.Windows;
using System.Windows.Controls;
using Obso.HwAssistant.Sdk.Devices;

namespace ObsoHwAssistant.Modules.Lighting;

/// <summary>
/// "Take over from …?": lists exactly what will be stopped, reconfigured or closed, and what won't be
/// touched, with Take over / Cancel. Cancel is the default (Esc and Enter both cancel until the user
/// moves to Take over).
/// </summary>
public sealed class TakeoverDialog : Window
{
    TakeoverDialog(string title, string intro, IReadOnlyList<string> actions, string untouched, string confirm)
    {
        Title = title;
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        SetResourceReference(BackgroundProperty, "Bg");
        SetResourceReference(ForegroundProperty, "Text");
        SetResourceReference(FontFamilyProperty, "UiFont");

        var body = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        body.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("H2"), TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBlock { Text = intro, Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 4, 0, 10) });
        body.Children.Add(new TextBlock { Text = "WHAT OBSO WILL DO", Style = (Style)FindResource("Caption") });
        foreach (var a in actions)
            body.Children.Add(new TextBlock { Text = "•  " + a, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        body.Children.Add(new TextBlock { Text = "NOT TOUCHED", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 14, 0, 0) });
        body.Children.Add(new TextBlock { Text = untouched, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        body.Children.Add(new TextBlock
        {
            Text = "All of it is recorded. Hand back (here, in Settings, or by uninstalling OBSO) restores the original start types and starts the services again.",
            Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 14, 0, 0),
        });

        var ok = new Button { Content = confirm, Style = (Style)FindResource("GhostButton"), Margin = new Thickness(0, 0, 10, 0), MinWidth = 110 };
        var cancel = new Button { Content = "Cancel", Style = (Style)FindResource("GhostButton"), IsCancel = true, IsDefault = true, MinWidth = 90 };
        ok.Click += (_, _) => DialogResult = true;
        ok.SetResourceReference(Control.ForegroundProperty, "WarnText");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0), Children = { ok, cancel } };
        body.Children.Add(buttons);
        Content = body;
        Loaded += (_, _) => cancel.Focus();
    }

    /// <summary>Shows the dialog; true if the user chose <paramref name="confirm"/>.</summary>
    public static bool Ask(DependencyObject? owner, string title, string intro, IReadOnlyList<string> actions, string untouched, string confirm = "Take over")
    {
        var d = new TakeoverDialog(title, intro, actions, untouched, confirm) { Owner = owner is null ? null : GetWindow(owner) };
        return d.ShowDialog() == true;
    }

    const string Caption = "OBSO HW Assistant";

    /// <summary>"Take over…": builds the plan, asks, saves the record and carries it out.</summary>
    public static async Task TakeOverAsync(AppController app, RgbApp rgb, FrameworkElement from)
    {
        var owner = GetWindow(from);
        TakeoverPlan plan;
        try { plan = await app.Takeover.PlanAsync(rgb); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            MessageBox.Show(owner, $"Couldn't check {rgb.Name}'s services: {e.Message}", Caption, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (plan.IsEmpty)
        {
            MessageBox.Show(owner, $"{rgb.Name} has nothing running that OBSO can stop. If it still holds a device, close it from its tray icon.", Caption, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!Ask(owner, $"Take over from {rgb.Name}?", $"So OBSO HW Assistant can light the devices {rgb.Name} controls now.", plan.Describe(), rgb.Untouched))
            return;
        // The dialog may have been open for a while: look again (processes may have exited and their
        // ids been reused), and do only what the user saw.
        TakeoverPlan fresh;
        try { fresh = (await app.Takeover.PlanAsync(rgb)).Within(plan); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            MessageBox.Show(owner, $"Nothing was changed: couldn't check {rgb.Name}'s services again ({e.Message}).", Caption, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (fresh.IsEmpty)
        {
            await app.Lighting.RefreshConflictsAsync();
            return;
        }
        IReadOnlyList<string> errors;
        try { errors = await app.Takeover.TakeOverAsync(fresh); }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(owner, $"Nothing was changed: the record of what OBSO takes over couldn't be saved ({e.Message}).", Caption, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (errors.Count > 0)
            MessageBox.Show(owner, $"Not everything could be stopped:\n\n{string.Join("\n", errors)}\n\nWhat did stop is recorded and can be handed back.", Caption, MessageBoxButton.OK, MessageBoxImage.Warning);
        await app.Lighting.RefreshConflictsAsync();
    }

    /// <summary>"Hand back": restores everything, then offers to start the closed program again.</summary>
    public static async Task HandBackAsync(AppController app, string appId, FrameworkElement from)
    {
        var owner = GetWindow(from);
        var name = app.Takeover.For(appId)?.DisplayName ?? appId;
        var result = await app.Takeover.HandBackAsync(appId);
        if (result.Errors.Count > 0)
            MessageBox.Show(owner, $"Not everything could be handed back to {name}:\n\n{string.Join("\n", result.Errors)}\n\nIt's still listed, so you can try again.", Caption, MessageBoxButton.OK, MessageBoxImage.Warning);
        else if (result.Relaunch is { } path
            && MessageBox.Show(owner, $"{name} has its services back. Start {name} again now?", Caption, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            try { app.Takeover.Relaunch(appId, path); }
            catch (Exception e) when (e is System.IO.IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                MessageBox.Show(owner, $"Couldn't start {name}: {e.Message}", Caption, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        await app.Lighting.RefreshConflictsAsync();
    }

    /// <summary>"Turn off for OBSO": switches Windows' Dynamic Lighting off after asking, recording that it was on.</summary>
    public static async Task TurnOffDynamicLightingAsync(AppController app, FrameworkElement from)
    {
        var owner = GetWindow(from);
        if (!Ask(owner, "Turn off Windows Dynamic Lighting?", "So OBSO HW Assistant can light the devices Windows drives with Dynamic Lighting.",
            ["Switch off \"Use Dynamic Lighting on my devices\" (Settings → Personalisation → Dynamic Lighting)."],
            "Your Dynamic Lighting effect, colours and per-device choices are kept. Windows may only notice the change after you sign out and back in. " +
            "Hand back switches it on again, unless you've changed it yourself since.", "Turn off"))
            return;
        try { app.Takeover.TurnOffDynamicLighting(); }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            MessageBox.Show(owner, $"Couldn't turn Dynamic Lighting off: {e.Message}", Caption, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        app.SettingsEdited();
        await app.Lighting.RefreshConflictsAsync();
    }
}
