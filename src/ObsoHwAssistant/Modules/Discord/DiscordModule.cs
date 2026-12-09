using System.Windows;
using ObsoHwAssistant.Core;
using ObsoHwAssistant.Services;

namespace ObsoHwAssistant.Modules.Discord;

/// <summary>Discord Rich Presence as a personal status board.</summary>
public sealed class DiscordModule(AppController app) : AppModule(app)
{
    public const string ModuleId = "discord";
    public override string Id => ModuleId;
    public override string Name => "Discord status";
    public override string Description => "Saved statuses on your Discord profile, and \"Playing <game>\" while you play. Needs your own Discord application id.";
    public override bool EnabledByDefault => false;
    public override bool IsExtra => true;

    DiscordPage? _page;
    public DiscordPresence Presence { get; } = new();

    protected override void OnStop() => Presence.Dispose(); // clears the status and disconnects

    public override void OnTick() => Push();

    public void Push()
    {
        if (!IsRunning) return;
        try { Presence.Apply(App.Settings.Discord, App.Game, App.GameStartedUtc); } catch { /* Discord not running etc.: status text says so */ }
    }

    /// <summary>Make a saved status live (or null to show nothing).</summary>
    public void SetStatus(string? id)
    {
        App.Settings.Discord.ActiveId = id;
        App.SettingsEdited();
    }

    public override FrameworkElement CreatePage() => _page ??= new DiscordPage(App);
}
