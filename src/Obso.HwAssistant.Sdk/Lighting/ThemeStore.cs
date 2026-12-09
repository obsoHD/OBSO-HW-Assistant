namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>
/// Writes a theme file into the user's themes folder without following links. The app runs elevated,
/// so a junction or symlink planted in (or above) the folder must not turn a theme save into a write
/// somewhere else.
/// </summary>
public static class ThemeStore
{
    /// <summary>
    /// Saves <paramref name="content"/> as <c>folder/fileName</c>. Refuses if <paramref name="folder"/>, or any
    /// parent of it up to and including <paramref name="stopAt"/>, is a reparse point, or if the target is.
    /// The data goes to a random new file in the same folder (CreateNew never opens an existing file), and
    /// is then moved over the target.
    /// </summary>
    public static void Write(string folder, string stopAt, string fileName, string content)
    {
        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains("..", StringComparison.Ordinal))
            throw new ThemeException("Invalid theme file name.");
        if (string.IsNullOrWhiteSpace(stopAt)) throw new ThemeException("Windows didn't report where your AppData folder is, so no theme was saved.");
        folder = Path.GetFullPath(folder);
        stopAt = Path.GetFullPath(stopAt);
        if (!folder.StartsWith(stopAt.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(folder.TrimEnd(Path.DirectorySeparatorChar), stopAt.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new ThemeException("The themes folder is not where it should be.");

        CheckNoLinks(folder, stopAt); // before creating anything, so nothing is created through a link
        Directory.CreateDirectory(folder);
        CheckNoLinks(folder, stopAt);

        var target = Path.Combine(folder, fileName);
        var tmp = Path.Combine(folder, Path.GetRandomFileName() + ".tmp");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var w = new StreamWriter(fs)) w.Write(content);
            if (IsLink(new FileInfo(target))) throw new ThemeException("The target theme file is a link, so nothing was saved.");
            File.Move(tmp, target, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch (Exception) { /* cleanup must not hide the real error */ }
        }
    }

    static void CheckNoLinks(string folder, string stopAt)
    {
        for (var dir = new DirectoryInfo(folder); dir is not null; dir = dir.Parent)
        {
            var isRoot = string.Equals(dir.FullName.TrimEnd(Path.DirectorySeparatorChar), stopAt.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
            if (IsLink(dir))
                throw new ThemeException(isRoot
                    ? "Your AppData folder is a link to another location, so OBSO HW Assistant won't install themes into it. Copy the theme file into the themes folder yourself."
                    : "The themes folder is a link to somewhere else, so nothing was saved.");
            if (isRoot) break;
        }
    }

    static bool IsLink(FileSystemInfo info) => info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint);
}
