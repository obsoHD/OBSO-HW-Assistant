using System.Text.Json;

namespace Obso.HwAssistant.Sdk.IO;

/// <summary>
/// Loads a JSON file that unelevated programs can change, as untrusted input: read through
/// <see cref="SafeFile"/> (no links, no hard links, size limit), parsed with the caller's options (set
/// <see cref="JsonSerializerOptions.MaxDepth"/>). A file that can't be used is renamed aside
/// (<c>name.corrupt-&lt;time&gt;</c>), never deleted, so the caller can start from defaults without losing it.
/// </summary>
public static class SafeJsonFile
{
    /// <summary>Tag used in the name of a file set aside by <see cref="Load{T}"/>.</summary>
    public const string CorruptTag = "corrupt";

    /// <summary>
    /// Returns the parsed file, or null if it doesn't exist or was unusable (too large, a link, hard-linked,
    /// not valid JSON for <typeparamref name="T"/>, or "null"); an unusable file is renamed aside first and
    /// its new path reported through <paramref name="setAside"/>. Other I/O errors (in use, access denied)
    /// are thrown, and the file is left alone.
    /// </summary>
    public static T? Load<T>(string root, string path, long maxBytes, JsonSerializerOptions options, Action<string, Exception>? setAside = null)
        where T : class
    {
        string? text;
        try { text = SafeFile.ReadAllTextLimited(root, path, maxBytes); }
        catch (SafeFileException e) when (e.Problem is SafeFileProblem.TooLarge or SafeFileProblem.FileIsLink or SafeFileProblem.HardLinked)
        {
            SetAside(root, path, e, setAside);
            return null;
        }
        if (text is null) return null;
        try
        {
            if (JsonSerializer.Deserialize<T>(text, options) is { } value) return value;
            SetAside(root, path, new JsonException("The file holds no settings."), setAside);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            SetAside(root, path, e, setAside);
        }
        return null;
    }

    /// <summary>Renames an unusable file aside; returns the new path, or null if there was nothing to rename.</summary>
    public static string? SetAside(string root, string path, Exception reason, Action<string, Exception>? report = null)
    {
        var moved = SafeFile.MoveAside(root, path, CorruptTag);
        if (moved is not null) report?.Invoke(moved, reason);
        return moved;
    }
}
