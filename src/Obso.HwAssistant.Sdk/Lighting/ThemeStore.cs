using Obso.HwAssistant.Sdk.IO;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>
/// Writes a theme file into the user's themes folder without following links. The app runs elevated,
/// so a junction or symlink planted in (or above) the folder must not turn a theme save into a write
/// somewhere else. The checks live in <see cref="SafeFile"/>; this adds the file-name rule and
/// theme-specific messages.
/// </summary>
public static class ThemeStore
{
    /// <summary>
    /// Saves <paramref name="content"/> as <c>folder/fileName</c> through <see cref="SafeFile.WriteAllTextAtomic(string, string, string)"/>:
    /// refuses if <paramref name="folder"/>, any folder between it and <paramref name="stopAt"/>, <paramref name="stopAt"/>
    /// itself or a folder above it is a reparse point, or if the target is a link or hard-linked. The data goes to a
    /// random new file in the same folder (CreateNew never opens an existing file), and is then moved over the target.
    /// </summary>
    public static void Write(string folder, string stopAt, string fileName, string content)
    {
        if (fileName.Length == 0 || fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains("..", StringComparison.Ordinal))
            throw new ThemeException("Invalid theme file name.");
        if (string.IsNullOrWhiteSpace(stopAt)) throw new ThemeException("Windows didn't report where your AppData folder is, so no theme was saved.");
        try { SafeFile.WriteAllTextAtomic(stopAt, Path.Combine(folder, fileName), content); }
        catch (SafeFileException e)
        {
            throw new ThemeException(e.Problem switch
            {
                SafeFileProblem.OutsideRoot => "The themes folder is not where it should be.",
                SafeFileProblem.RootIsLink => "Your AppData folder is a link to another location, so OBSO HW Assistant won't install themes into it. Copy the theme file into the themes folder yourself.",
                SafeFileProblem.RootUntrusted => $"Your AppData folder is redirected to a location OBSO HW Assistant can't trust ({e.ActualPath}), so no theme was saved. See README, Troubleshooting.",
                SafeFileProblem.FolderIsLink => "The themes folder is a link to somewhere else, so nothing was saved.",
                SafeFileProblem.FileIsLink => "The target theme file is a link, so nothing was saved.",
                SafeFileProblem.HardLinked => "The target theme file is hard-linked to another file, so nothing was saved.",
                _ => e.Message,
            });
        }
    }
}
