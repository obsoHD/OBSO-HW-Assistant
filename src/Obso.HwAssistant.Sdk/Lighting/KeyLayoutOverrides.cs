using System.Text.Json;
using System.Text.Json.Serialization;
using Obso.HwAssistant.Sdk.IO;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>Which key layout a keyboard gets, and why.</summary>
/// <param name="Layout">The layout to use, or null (the device then gets a plain grid).</param>
/// <param name="IsOverride">True when <paramref name="Layout"/> is the user's calibrated file.</param>
/// <param name="Problem">Why a calibrated file there was not used, or null.</param>
public sealed record ChosenLayout(KeyLayout? Layout, bool IsOverride, string? Problem = null);

/// <summary>
/// Key layouts calibrated on this PC (<c>%APPDATA%\ObsoHwAssistant\layouts\&lt;layout-id&gt;.json</c>).
/// That folder is writable by any program running as the user, so a file there is untrusted input: it
/// is read through <see cref="SafeFile"/> (no links, size limit), parsed with the same strict
/// <see cref="KeyLayoutFile.Parse(byte[])"/> as built-in layouts, and used only if it is for the same
/// layout id and the same matrix size as the built-in file. Anything else falls back to the built-in
/// layout.
/// </summary>
public static class KeyLayoutOverrides
{
    /// <summary>Folder name under the app's settings folder.</summary>
    public const string FolderName = "layouts";

    static readonly JsonSerializerOptions WriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    /// <summary>The layout as JSON that <see cref="KeyLayoutFile.Parse(byte[])"/> reads back (validated first).</summary>
    public static string Serialize(KeyLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        KeyLayoutFile.Validate(layout);
        var json = JsonSerializer.Serialize(layout, WriteOptions) + "\n";
        if (System.Text.Encoding.UTF8.GetByteCount(json) > KeyLayoutFile.MaxBytes)
            throw new KeyLayoutException($"{layout.Id}: the layout would be larger than {KeyLayoutFile.MaxBytes / 1024} KB.");
        return json;
    }

    /// <summary>
    /// Picks between the built-in layout and a calibrated one (its file's bytes, or null if there is
    /// none). The calibrated one wins only if it parses strictly, has the same id and the same matrix
    /// size as the built-in one; otherwise the built-in one is used and <see cref="ChosenLayout.Problem"/> says why.
    /// </summary>
    public static ChosenLayout Choose(KeyLayout? shipped, byte[]? overrideBytes)
    {
        if (overrideBytes is null) return new ChosenLayout(shipped, false);
        if (shipped is null) return new ChosenLayout(null, false, "The calibrated layout was ignored: there is no built-in layout to match it against.");
        KeyLayout custom;
        try { custom = KeyLayoutFile.Parse(overrideBytes); }
        catch (KeyLayoutException e) { return new ChosenLayout(shipped, false, $"The calibrated layout was ignored: {e.Message}"); }
        if (!string.Equals(custom.Id, shipped.Id, StringComparison.Ordinal))
            return new ChosenLayout(shipped, false, $"The calibrated layout was ignored: it is for '{custom.Id}', not '{shipped.Id}'.");
        if (custom.Matrix.Rows != shipped.Matrix.Rows || custom.Matrix.Cols != shipped.Matrix.Cols)
            return new ChosenLayout(shipped, false,
                $"The calibrated layout was ignored: its matrix is {custom.Matrix.Rows}x{custom.Matrix.Cols}, the keyboard is driven as {shipped.Matrix.Rows}x{shipped.Matrix.Cols}.");
        return new ChosenLayout(custom, true);
    }

    /// <summary>Path of the calibrated file for <paramref name="id"/> in <paramref name="folder"/>. Throws for an illegal id.</summary>
    public static string PathFor(string folder, string id)
    {
        if (!KeyLayoutFile.IsValidId(id)) throw new KeyLayoutException("Invalid layout id.");
        return Path.Combine(folder, id + ".json");
    }

    /// <summary>
    /// Reads the calibrated file for <paramref name="id"/> (null if there is none) through
    /// <see cref="SafeFile"/>, at most <see cref="KeyLayoutFile.MaxBytes"/>. A file that is too large, a
    /// link or hard-linked throws <see cref="SafeFileException"/>.
    /// </summary>
    public static byte[]? Read(string root, string folder, string id) =>
        SafeFile.ReadAllBytesLimited(root, PathFor(folder, id), KeyLayoutFile.MaxBytes);

    /// <summary>
    /// The layout to use for a keyboard: the calibrated file if it is valid (see <see cref="Choose"/>),
    /// else <paramref name="shipped"/>. A file that can't be read safely is reported, not used.
    /// </summary>
    public static ChosenLayout Load(string root, string folder, KeyLayout? shipped)
    {
        if (shipped is null || !KeyLayoutFile.IsValidId(shipped.Id)) return new ChosenLayout(shipped, false);
        byte[]? bytes;
        try { bytes = Read(root, folder, shipped.Id); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new ChosenLayout(shipped, false, $"The calibrated layout couldn't be read: {e.Message}");
        }
        return Choose(shipped, bytes);
    }

    /// <summary>Saves <paramref name="layout"/> as the calibrated file for its id (atomic, through <see cref="SafeFile"/>).</summary>
    public static void Save(string root, string folder, KeyLayout layout) =>
        SafeFile.WriteAllTextAtomic(root, PathFor(folder, layout.Id), Serialize(layout));

    /// <summary>Removes the calibrated file for <paramref name="id"/>, so the built-in layout is used again. False if there was none.</summary>
    public static bool Delete(string root, string folder, string id) => SafeFile.Delete(root, PathFor(folder, id));
}
