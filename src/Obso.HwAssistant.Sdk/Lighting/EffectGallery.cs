using System.Text.RegularExpressions;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>An effect as the gallery shows it: its group, inputs and a one-line summary.</summary>
public sealed record EffectInfo(ILightingEffect Effect, EffectCategory Category, EffectInputs Inputs, string Summary)
{
    public string Id => Effect.Id;
    public string Name => Effect.Name;
    /// <summary>True when the effect draws at each LED's real position, so it moves across devices.</summary>
    public bool OnCanvas => Effect.Space == EffectSpace.Canvas;
}

/// <summary>
/// Gallery view of the built-in effects (category and inputs come from each effect). Metadata only:
/// nothing here is read while rendering.
/// </summary>
public static partial class EffectGallery
{
    /// <summary>Every built-in effect, in <see cref="Effects.All"/> order.</summary>
    public static IReadOnlyList<EffectInfo> All { get; } = [.. Effects.All.Select(Describe)];

    public static EffectInfo? Find(string? id) =>
        All.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Gallery data for any effect: its own category and inputs, and a one-line summary.</summary>
    public static EffectInfo Describe(ILightingEffect effect)
    {
        ArgumentNullException.ThrowIfNull(effect);
        return new EffectInfo(effect, effect.Category, effect.Inputs, FirstSentence(effect.Description));
    }

    /// <summary>The first sentence of a description, for a one-line card.</summary>
    public static string FirstSentence(string text)
    {
        text = (text ?? "").Trim();
        var m = SentenceEnd().Match(text);
        return m.Success ? text[..(m.Index + 1)] : text;
    }

    [GeneratedRegex(@"[.!?](\s|$)")]
    private static partial Regex SentenceEnd();

    /// <summary>
    /// True if every word of <paramref name="search"/> appears in the effect's name, description or
    /// category (case-insensitive). An empty search matches everything.
    /// </summary>
    public static bool Matches(EffectInfo info, string? search)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (string.IsNullOrWhiteSpace(search)) return true;
        foreach (var word in search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            bool hit = info.Name.Contains(word, StringComparison.OrdinalIgnoreCase)
                || info.Effect.Description.Contains(word, StringComparison.OrdinalIgnoreCase)
                || info.Category.ToString().Contains(word, StringComparison.OrdinalIgnoreCase)
                || info.Id.Contains(word, StringComparison.OrdinalIgnoreCase);
            if (!hit) return false;
        }
        return true;
    }
}

/// <summary>
/// The user's favourite effects, as stored in settings: a list of effect ids. The settings file is
/// user-writable and read by an elevated app, so whatever was read goes through <see cref="Repair"/>.
/// </summary>
public static partial class EffectFavourites
{
    /// <summary>More than there are effects, so a newer version's favourites survive a downgrade.</summary>
    public const int Max = 64;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,47}$")]
    private static partial Regex IdPattern();

    /// <summary>
    /// Lower-cased, trimmed, valid ids only, each once, in their order, at most <see cref="Max"/>.
    /// Null (a hand-edited or older file) gives an empty list. Ids of effects this version doesn't
    /// know are kept: the gallery simply doesn't show them.
    /// </summary>
    public static List<string> Repair(IEnumerable<string?>? ids)
    {
        var result = new List<string>();
        if (ids is null) return result;
        foreach (var raw in ids)
        {
            var id = (raw ?? "").Trim().ToLowerInvariant();
            if (!IdPattern().IsMatch(id) || result.Contains(id)) continue;
            result.Add(id);
            if (result.Count == Max) break;
        }
        return result;
    }

    /// <summary>Adds or removes <paramref name="id"/>; returns true if it is a favourite now.</summary>
    public static bool Toggle(List<string> favourites, string id)
    {
        ArgumentNullException.ThrowIfNull(favourites);
        id = (id ?? "").Trim().ToLowerInvariant();
        if (!IdPattern().IsMatch(id)) return false;
        if (favourites.Remove(id)) return false;
        if (favourites.Count >= Max) favourites.RemoveAt(0);
        favourites.Add(id);
        return true;
    }
}
