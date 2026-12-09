using Microsoft.Win32.SafeHandles;

namespace Obso.HwAssistant.Sdk.IO;

/// <summary>
/// Holds every folder from a trusted root down to a target folder. On Windows the root is opened without
/// following a link and must really be where its path says (<c>GetFinalPathNameByHandle</c>), and each
/// folder below it is opened relative to its held parent with <c>OBJ_DONT_REPARSE</c> and
/// <c>FILE_OPEN_REPARSE_POINT</c>, without delete sharing. Junctions and symbolic links are refused.
/// A root allowed to be redirected (<see cref="SafeFile.AllowRedirectedRoot"/>) is opened following links
/// and its real location judged and pinned by <see cref="RedirectedRoots"/> instead.
/// Operations then work relative to <see cref="Handle"/>, never by path.
/// </summary>
internal sealed class FolderGuard : IDisposable
{
    readonly List<SafeFileHandle> _handles = [];

    FolderGuard(string path) => Path = path;

    /// <summary>The held folder's path (for messages and the portable fallback only).</summary>
    public string Path { get; }

    /// <summary>Handle of the held folder (Windows only).</summary>
    public SafeFileHandle Handle => _handles[^1];

    /// <summary>
    /// Returns a guard that holds <paramref name="root"/> and every folder down to <paramref name="folder"/>.
    /// Missing folders are created with <paramref name="create"/>; without it, returns null if one is missing.
    /// The root itself is never created.
    /// </summary>
    public static FolderGuard? Open(string root, string folder, bool create)
    {
        folder = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(folder));
        if (!SafeFile.IsInside(folder, root, allowEqual: true))
            throw new SafeFileException(SafeFileProblem.OutsideRoot, "The file is not in the folder it should be in.");

        // A root allowed to be redirected is judged by where its handle really is (RedirectedRoots), not by its path
        var redirect = OperatingSystem.IsWindows() ? RedirectedRoots.Find(root) : null;
        if (redirect is null)
            for (var up = Directory.GetParent(root); up is not null; up = up.Parent)
                if (up.Exists && up.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new SafeFileException(SafeFileProblem.RootIsLink, $"A folder above {root} is a link to another location, so nothing was saved there.");

        var rest = folder.Length > root.Length ? folder[(root.Length + 1)..] : "";
        var segments = rest.Split(System.IO.Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

        FolderGuard? guard = new FolderGuard(folder);
        try
        {
            var ok = OperatingSystem.IsWindows() ? guard.HoldWindows(root, segments, create, redirect) : CheckPortable(root, segments, create);
            if (!ok) return null;
            var held = guard;
            guard = null; // ownership goes to the caller
            return held;
        }
        finally
        {
            guard?.Dispose();
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    bool HoldWindows(string root, string[] segments, bool create, RedirectedRoots.Entry? redirect)
    {
        const uint access = WindowsFiles.FileListDirectory | WindowsFiles.FileReadAttributes | WindowsFiles.Synchronize;
        var h = redirect is null
            ? WindowsFiles.OpenNoFollow(root, access, out var missing, directory: true)
            : WindowsFiles.OpenFollowingFolder(root, access | WindowsFiles.ReadControl, out missing);
        if (missing)
        {
            h.Dispose();
            if (!create) return false;
            throw new SafeFileException(SafeFileProblem.OutsideRoot, $"{root} doesn't exist, so nothing was saved there.");
        }
        _handles.Add(h);
        Check(WindowsFiles.Info(h, root), isRoot: true);

        // A link above the root would make the path-based ancestor check above racy: ask where the held
        // handle really is instead.
        var actual = System.IO.Path.TrimEndingDirectorySeparator(WindowsFiles.FinalPath(h, root));
        var expected = System.IO.Path.TrimEndingDirectorySeparator(WindowsFiles.LongPath(root));
        if (redirect is not null)
            RedirectedRoots.Verify(redirect, root, expected, actual, h); // pinned per process; a later swap is refused
        else if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            throw new SafeFileException(SafeFileProblem.RootIsLink, $"{root} really is {actual}, so nothing was saved there.") { ActualPath = actual };

        var path = root;
        foreach (var segment in segments)
        {
            path = System.IO.Path.Combine(path, segment);
            var child = WindowsFiles.OpenChild(_handles[^1], segment, path, access, WindowsFiles.ShareHeld,
                create ? WindowsFiles.FileOpenIf : WindowsFiles.FileOpen, WindowsFiles.DirectoryFile);
            if (child is null) return false;
            _handles.Add(child);
            Check(WindowsFiles.Info(child, path), isRoot: false);
        }
        return true;
    }

    static bool CheckPortable(string root, string[] segments, bool create)
    {
        var path = root;
        for (var i = -1; i < segments.Length; i++)
        {
            if (i >= 0) path = System.IO.Path.Combine(path, segments[i]);
            if (!Directory.Exists(path) && !File.Exists(path))
            {
                if (!create) return false;
                if (i < 0) throw new SafeFileException(SafeFileProblem.OutsideRoot, $"{root} doesn't exist, so nothing was saved there.");
                Directory.CreateDirectory(path);
            }
            var info = new DirectoryInfo(path);
            var attributes = info.Attributes;
            if (info.LinkTarget is not null) attributes |= FileAttributes.ReparsePoint;
            Check(attributes, path, isRoot: i < 0);
        }
        return true;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void Check(WindowsFiles.FileInfo info, bool isRoot) => Check(info.Attributes, info.Path, isRoot);

    static void Check(FileAttributes attributes, string dir, bool isRoot)
    {
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
            throw isRoot
                ? new SafeFileException(SafeFileProblem.RootIsLink, $"{dir} is a link to another location, so nothing was saved there.")
                : new SafeFileException(SafeFileProblem.FolderIsLink, $"The folder {System.IO.Path.GetFileName(dir)} is a link to another location, so nothing was saved there.");
        if (!attributes.HasFlag(FileAttributes.Directory)) throw new IOException($"{dir} is not a folder.");
    }

    public void Dispose()
    {
        foreach (var h in _handles) h.Dispose();
        _handles.Clear();
    }
}
