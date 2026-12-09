using DiscordRPC;

namespace ObsoHwAssistant.Services;

/// <summary>
/// Discord Rich Presence as a personal status board. Shows, in priority order:
///   1. "Playing &lt;game&gt;" while the game detector sees a game (if enabled), with Steam artwork
///   2. the active saved status, e.g. "Listening to a meeting"
///   3. nothing
/// The member list shows the headline ("Listening to a meeting") rather than the Discord app's name.
/// Called every tick; changes are pushed at most every 2 s, so anything held back goes out on the next tick.
/// </summary>
public sealed class DiscordPresence : IDisposable
{
    DiscordRpcClient? _client;
    string _appId = "";
    RichPresence? _lastSent;
    bool _cleared;
    DateTime _lastSentAt = DateTime.MinValue;
    DateTime _statusSince = DateTime.UtcNow;
    string? _statusSinceId;

    public string Status { get; private set; } = "Off";
    /// <summary>Discord display name once connected (for the preview).</summary>
    public string? UserName { get; private set; }
    public event Action? StatusChanged;

    public void Apply(DiscordSettings s, GameInfo? game, DateTime? gameStartedUtc)
    {
        if (!s.Enabled || !ulong.TryParse(s.ApplicationId.Trim(), out _))
        {
            Stop(s.Enabled ? "Paste your Discord Application ID to connect" : "Off");
            return;
        }
        EnsureClient(s.ApplicationId.Trim());

        var p = Build(s, game, gameStartedUtc);
        if (DateTime.UtcNow - _lastSentAt < TimeSpan.FromSeconds(2)) return;
        if (p == null)
        {
            if (!_cleared) { _client!.ClearPresence(); _cleared = true; _lastSent = null; _lastSentAt = DateTime.UtcNow; }
            return;
        }
        if (_lastSent != null && Same(_lastSent, p)) return;
        _client!.SetPresence(p);
        _lastSent = p;
        _cleared = false;
        _lastSentAt = DateTime.UtcNow;
    }

    /// <summary>What would be shown right now (also drives the in-app preview).</summary>
    public Shown? Describe(DiscordSettings s, GameInfo? game, DateTime? gameStartedUtc)
    {
        var active = s.Active;
        if (game != null && s.ShowGames)
            return new Shown(DiscordActivityKind.Playing, game.Name, NullIfBlank(s.GameMessage),
                s.GameArtwork && game.ArtworkUrl != null ? game.ArtworkUrl : active?.LargeImageUrl, game.Name,
                active?.SmallImageUrl, active?.SmallImageText, gameStartedUtc ?? DateTime.UtcNow, active, IsGame: true);
        if (active == null) return null;
        // Elapsed counts from when this status was switched on
        if (_statusSinceId != active.Id) { _statusSinceId = active.Id; _statusSince = DateTime.UtcNow; }
        return new Shown(active.Kind, NullIfBlank(active.Headline), NullIfBlank(active.Message), active.LargeImageUrl, active.LargeImageText,
            active.SmallImageUrl, active.SmallImageText, active.ShowElapsed ? _statusSince : null, active, IsGame: false);
    }

    static string? NullIfBlank(string? t) => string.IsNullOrWhiteSpace(t) ? null : t.Trim();

    RichPresence? Build(DiscordSettings s, GameInfo? game, DateTime? gameStartedUtc)
    {
        if (Describe(s, game, gameStartedUtc) is not { } d) return null;
        // Discord requires 2..128 chars for text fields
        static string? Clip(string? t) => string.IsNullOrWhiteSpace(t) ? null : t.Length < 2 ? t + " " : t.Length > 128 ? t[..128] : t;
        static string? Url(string? u) => Uri.TryCreate(u?.Trim(), UriKind.Absolute, out var x) && x.Scheme == "https" ? x.ToString() : null;

        var p = new RichPresence
        {
            Details = Clip(d.Headline),
            State = Clip(d.Message),
            Type = (ActivityType)(int)d.Kind,
            StatusDisplay = d.Headline != null ? StatusDisplayType.Details : StatusDisplayType.Name,
            Assets = new Assets
            {
                LargeImageKey = Url(d.LargeImage),
                LargeImageText = Clip(d.LargeImageText),
                SmallImageKey = Url(d.SmallImage),
                SmallImageText = Clip(d.SmallImageText),
            },
        };
        if (d.Since is { } since) p.Timestamps = new Timestamps(since);
        var buttons = new List<Button>();
        if (d.Status is { } st)
        {
            if (!string.IsNullOrWhiteSpace(st.Button1Label) && Url(st.Button1Url) is { } u1) buttons.Add(new Button { Label = st.Button1Label.Trim(), Url = u1 });
            if (!string.IsNullOrWhiteSpace(st.Button2Label) && Url(st.Button2Url) is { } u2) buttons.Add(new Button { Label = st.Button2Label.Trim(), Url = u2 });
        }
        if (buttons.Count > 0) p.Buttons = buttons.ToArray();
        return p;
    }

    static bool Same(RichPresence a, RichPresence b) =>
        a.Details == b.Details && a.State == b.State && a.Type == b.Type && a.StatusDisplay == b.StatusDisplay &&
        a.Assets?.LargeImageKey == b.Assets?.LargeImageKey && a.Assets?.LargeImageText == b.Assets?.LargeImageText &&
        a.Assets?.SmallImageKey == b.Assets?.SmallImageKey && a.Assets?.SmallImageText == b.Assets?.SmallImageText &&
        a.Timestamps?.Start == b.Timestamps?.Start &&
        string.Join("|", a.Buttons?.Select(x => x.Label + x.Url) ?? []) == string.Join("|", b.Buttons?.Select(x => x.Label + x.Url) ?? []);

    void EnsureClient(string appId)
    {
        if (_client != null && _appId == appId) return;
        _client?.Dispose();
        _appId = appId;
        _lastSent = null;
        _cleared = false;
        _lastSentAt = DateTime.MinValue;
        _client = new DiscordRpcClient(appId) { SkipIdenticalPresence = true };
        _client.OnReady += (_, e) =>
        {
            UserName = string.IsNullOrEmpty(e.User.DisplayName) ? e.User.Username : e.User.DisplayName;
            SetStatus($"Connected as {e.User.Username}");
        };
        _client.OnConnectionFailed += (_, _) => SetStatus("Can't reach Discord — is it running?");
        _client.OnClose += (_, e) => SetStatus($"Disconnected: {e.Reason}");
        _client.OnError += (_, e) => SetStatus($"Error: {e.Message}");
        SetStatus("Connecting…");
        _client.Initialize();
    }

    void Stop(string status)
    {
        if (_client != null)
        {
            try { _client.ClearPresence(); } catch { }
            _client.Dispose();
            _client = null;
            _lastSent = null;
        }
        SetStatus(status);
    }

    void SetStatus(string s)
    {
        if (Status == s) return;
        Status = s;
        StatusChanged?.Invoke();
    }

    public void Dispose() => Stop("Off");
}

/// <summary>The resolved presence: what Discord shows (and the preview mirrors).</summary>
public sealed record Shown(
    DiscordActivityKind Kind, string? Headline, string? Message,
    string? LargeImage, string? LargeImageText, string? SmallImage, string? SmallImageText,
    DateTime? Since, DiscordStatus? Status, bool IsGame);
