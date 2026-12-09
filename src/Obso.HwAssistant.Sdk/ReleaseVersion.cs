namespace Obso.HwAssistant.Sdk;

/// <summary>Release tag parsing and comparison for the update check, as major.minor.patch.</summary>
public static class ReleaseVersion
{
    /// <summary>"v1.2.3", "1.2", "v1.2.3-beta.1" → 1.2.3 / 1.2.0 / 1.2.3; null if it isn't a version.</summary>
    public static Version? ParseTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag) || tag.Length > 64) return null;
        var t = tag.Trim();
        if (t.StartsWith('v') || t.StartsWith('V')) t = t[1..];
        int cut = t.IndexOfAny(['-', '+']);
        if (cut >= 0) t = t[..cut];
        return Version.TryParse(t, out var v) ? Normalize(v) : null;
    }

    public static bool IsNewer(Version latest, Version current) => Normalize(latest) > Normalize(current);

    /// <summary>major.minor.patch, missing parts as 0, revision dropped.</summary>
    public static Version Normalize(Version v) => new(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build));
}
