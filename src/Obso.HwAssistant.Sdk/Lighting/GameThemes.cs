namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>Helpers for per-game lighting themes, which are keyed by a game's exe name.</summary>
public static class GameThemes
{
    /// <summary>
    /// "eldenring.exe", @"C:\Games\EldenRing.exe" or "EldenRing" → "eldenring". Only the file name is
    /// kept (paths are never stored). Null if nothing usable is left.
    /// </summary>
    public static string? Key(string? exe)
    {
        if (string.IsNullOrWhiteSpace(exe)) return null;
        var name = exe.Trim().Replace('/', '\\');
        name = name[(name.LastIndexOf('\\') + 1)..];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        name = name.Trim().ToLowerInvariant();
        return name.Length is > 0 and <= 100 && name.AsSpan().IndexOfAny(BadChars) < 0 ? name : null;
    }

    // Characters Windows forbids in file names (the same set on every platform, unlike Path.GetInvalidFileNameChars)
    static readonly System.Buffers.SearchValues<char> BadChars = System.Buffers.SearchValues.Create("<>:\"/\\|?*\0");

    /// <summary>
    /// Normalises a game → theme map read from settings: keys through <see cref="Key"/> (bad ones
    /// dropped), matched case-insensitively.
    /// </summary>
    public static Dictionary<string, string> Normalize(IEnumerable<KeyValuePair<string, string>>? map)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (map is null) return result;
        foreach (var (exe, theme) in map)
            if (Key(exe) is { } key && !string.IsNullOrWhiteSpace(theme)) result[key] = theme;
        return result;
    }
}

/// <summary>
/// Decides whether the running game's theme is shown. A game's theme applies while it runs, but a
/// theme the user picks explicitly while it runs (gallery, tray, hotkey) wins until that game exits
/// or another game starts. Not thread-safe: use from one thread.
/// </summary>
public sealed class GameThemeOverride
{
    string? _game;
    bool _userPicked;

    /// <summary>
    /// Call whenever the running game may have changed (every tick). <paramref name="gameKey"/> is the
    /// running game's key or null; <paramref name="mappedThemeId"/> the theme it is mapped to, if any.
    /// Returns the theme id to show instead of the user's theme, or null.
    /// </summary>
    public string? Update(string? gameKey, string? mappedThemeId)
    {
        if (!string.Equals(gameKey, _game, StringComparison.OrdinalIgnoreCase))
        {
            _game = gameKey;
            _userPicked = false;
        }
        return _userPicked || _game is null ? null : mappedThemeId;
    }

    /// <summary>The user picked a theme: it overrides the game's theme until the game changes.</summary>
    public void UserPicked() => _userPicked = true;

    /// <summary>
    /// The user just gave <paramref name="gameKey"/> a theme. If that game is the one running, an
    /// earlier explicit pick no longer applies, so the new mapping shows at the next <see cref="Update"/>.
    /// </summary>
    public void GameThemeSet(string? gameKey)
    {
        if (gameKey is not null && string.Equals(gameKey, _game, StringComparison.OrdinalIgnoreCase)) _userPicked = false;
    }

    /// <summary>Forgets everything (the lighting module restarted).</summary>
    public void Reset() { _game = null; _userPicked = false; }
}
