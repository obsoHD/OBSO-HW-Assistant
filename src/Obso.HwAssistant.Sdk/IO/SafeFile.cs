using System.Text;

namespace Obso.HwAssistant.Sdk.IO;

/// <summary>Why <see cref="SafeFile"/> refused to touch a file.</summary>
public enum SafeFileProblem
{
    /// <summary>The path is not inside the root it was checked against, or the root is not a usable folder.</summary>
    OutsideRoot,
    /// <summary>The root folder itself (or a folder above it) is a junction or symbolic link.</summary>
    RootIsLink,
    /// <summary>A folder between the root and the file is a junction or symbolic link.</summary>
    FolderIsLink,
    /// <summary>The file is a symbolic link, junction or other reparse point.</summary>
    FileIsLink,
    /// <summary>The file has more than one hard link, so writing it could change another file too.</summary>
    HardLinked,
    /// <summary>The file is larger than the caller allows.</summary>
    TooLarge,
    /// <summary>Another program holds a folder on the way in a way that prevents locking it.</summary>
    InUse,
    /// <summary>A folder that should be writable by administrators only is not.</summary>
    NotAdminOnly,
}

/// <summary>A file operation was refused because the path is not safe for an elevated process to use.</summary>
public sealed class SafeFileException(SafeFileProblem problem, string message, Exception? inner = null) : IOException(message, inner)
{
    public SafeFileProblem Problem { get; } = problem;
}

/// <summary>
/// File access for an elevated process in folders that unelevated programs can change (%APPDATA%).
/// Every operation names a trusted <c>root</c> and a path inside it, and:
/// <list type="bullet">
/// <item>refuses if the root, any folder above it, or any folder from the root down to the file is a
/// junction, symbolic link or other reparse point;</item>
/// <item>on Windows, holds a handle to every folder from the root down while it works (opened without
/// following links and without delete sharing), so none of them can be renamed or swapped for a link
/// half way through;</item>
/// <item>refuses an existing file that is a link or has more than one hard link;</item>
/// <item>writes into a new random file in the same folder (<see cref="FileMode.CreateNew"/> never opens
/// an existing file), flushes it to disk and then moves it over the target, so the target is either the
/// old or the new content, never half of each; the temp file is removed if anything fails;</item>
/// <item>reads at most a caller-given number of bytes, from the handle that was checked.</item>
/// </list>
/// Moving or deleting a link moves or deletes the link itself, never what it points to.
/// </summary>
public static class SafeFile
{
    /// <summary>Default read limit for small settings-style files: 1 MiB.</summary>
    public const long DefaultMaxBytes = 1024 * 1024;

    static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Writes <paramref name="text"/> as UTF-8 (no BOM). See <see cref="WriteAtomic"/>.</summary>
    public static void WriteAllTextAtomic(string root, string path, string text) => WriteAllTextAtomic(root, path, text, Utf8NoBom);

    /// <summary>Writes <paramref name="text"/> in <paramref name="encoding"/> (with its preamble, if any). See <see cref="WriteAtomic"/>.</summary>
    public static void WriteAllTextAtomic(string root, string path, string text, Encoding encoding) =>
        WriteAtomic(root, path, s =>
        {
            using var w = new StreamWriter(s, encoding, bufferSize: 4096, leaveOpen: true);
            w.Write(text);
        });

    /// <summary>
    /// Replaces <paramref name="path"/> (inside <paramref name="root"/>) with what <paramref name="write"/>
    /// puts into the stream, creating missing folders below the root. If <paramref name="write"/> throws,
    /// the existing file is left exactly as it was.
    /// </summary>
    public static void WriteAtomic(string root, string path, Action<Stream> write)
    {
        var (rootFull, folder, name) = Split(root, path);
        using var guard = FolderGuard.Open(rootFull, folder, create: true);
        var target = Path.Combine(folder, name);
        CheckExistingFile(target, maxBytes: null);

        var tmp = Path.Combine(folder, $".{name}.{Path.GetRandomFileName()}.tmp");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(fs);
                fs.Flush(flushToDisk: true);
            }
            CheckExistingFile(target, maxBytes: null); // again, right before the move
            File.Move(tmp, target, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch (Exception) { /* cleanup must not hide the real error */ }
        }
    }

    /// <summary>
    /// Reads <paramref name="path"/> (inside <paramref name="root"/>). Returns null if it, or a folder on the
    /// way, doesn't exist. Throws <see cref="SafeFileException"/> if it is a link, has more than one hard link
    /// or is larger than <paramref name="maxBytes"/>.
    /// </summary>
    public static byte[]? ReadAllBytesLimited(string root, string path, long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        var (rootFull, folder, _) = Split(root, path);
        using var guard = FolderGuard.Open(rootFull, folder, create: false);
        if (guard is null) return null;
        using var fs = OpenCheckedForRead(Path.GetFullPath(path), maxBytes);
        if (fs is null) return null;

        // The size was checked on the open handle, but the file can still grow: never read past the limit.
        var buffer = new byte[Math.Min(fs.Length, maxBytes) + 1];
        int total = 0, n;
        while (total < buffer.Length && (n = fs.Read(buffer, total, buffer.Length - total)) > 0) total += n;
        if (total > maxBytes) throw TooLarge(maxBytes);
        return buffer[..total];
    }

    /// <summary>As <see cref="ReadAllBytesLimited"/>, decoded as text (UTF-8 unless the file has another BOM).</summary>
    public static string? ReadAllTextLimited(string root, string path, long maxBytes)
    {
        var bytes = ReadAllBytesLimited(root, path, maxBytes);
        if (bytes is null) return null;
        using var r = new StreamReader(new MemoryStream(bytes), Utf8NoBom, detectEncodingFromByteOrderMarks: true);
        return r.ReadToEnd();
    }

    /// <summary>
    /// Renames <paramref name="path"/> to <c>name.&lt;tag&gt;-yyyyMMdd-HHmmss[-n]</c> in the same folder, never
    /// replacing anything. Returns the new path, or null if there was nothing to rename.
    /// </summary>
    public static string? MoveAside(string root, string path, string tag)
    {
        if (tag.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || tag.Contains('.', StringComparison.Ordinal))
            throw new ArgumentException("Invalid tag.", nameof(tag));
        var (rootFull, folder, name) = Split(root, path);
        using var guard = FolderGuard.Open(rootFull, folder, create: false);
        if (guard is null) return null;
        var source = Path.Combine(folder, name);
        if (!Exists(source)) return null;
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        for (var i = 0; i < 100; i++)
        {
            var dest = Path.Combine(folder, $"{name}.{tag}-{stamp}{(i == 0 ? "" : "-" + i)}");
            if (Exists(dest)) continue;
            try { File.Move(source, dest, overwrite: false); return dest; }
            catch (IOException) when (Exists(dest)) { /* lost a race for that name: try the next */ }
        }
        throw new IOException($"Couldn't find a free name to set {name} aside.");
    }

    /// <summary>
    /// Deletes <paramref name="path"/> (inside <paramref name="root"/>) if it exists. A link is deleted
    /// itself, never what it points to. Returns whether something was deleted.
    /// </summary>
    public static bool Delete(string root, string path)
    {
        var (rootFull, folder, name) = Split(root, path);
        using var guard = FolderGuard.Open(rootFull, folder, create: false);
        if (guard is null) return false;
        var target = Path.Combine(folder, name);
        if (!Exists(target)) return false;
        if (Directory.Exists(target) && !IsReparsePoint(target)) throw new IOException($"{name} is a folder.");
        if (Directory.Exists(target)) Directory.Delete(target); // a junction or directory symlink: removes the link only
        else File.Delete(target);
        return true;
    }

    /// <summary>Creates <paramref name="folder"/> and any missing folders between it and <paramref name="root"/>, refusing links.</summary>
    public static void CreateDirectory(string root, string folder)
    {
        var rootFull = CheckRoot(root);
        var full = Path.GetFullPath(folder);
        if (!IsInside(full, rootFull, allowEqual: true)) throw Outside();
        using var _ = FolderGuard.Open(rootFull, full, create: true);
    }

    /// <summary>Whether <paramref name="path"/> exists as a file, folder or link (dangling links count).</summary>
    static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; } // doesn't follow a final link, so a dangling one counts
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    static (string Root, string Folder, string Name) Split(string root, string path)
    {
        var rootFull = CheckRoot(root);
        if (string.IsNullOrWhiteSpace(path)) throw Outside();
        var full = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(full);
        var name = Path.GetFileName(full);
        if (folder is null || name.Length == 0 || !IsInside(full, rootFull, allowEqual: false)) throw Outside();
        return (rootFull, folder, name);
    }

    static string CheckRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new SafeFileException(SafeFileProblem.OutsideRoot, "The folder to save in is unknown.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    internal static bool IsInside(string full, string root, bool allowEqual)
    {
        var f = Path.TrimEndingDirectorySeparator(full);
        if (string.Equals(f, root, StringComparison.OrdinalIgnoreCase)) return allowEqual;
        return f.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    static SafeFileException Outside() => new(SafeFileProblem.OutsideRoot, "The file is not in the folder it should be in.");

    internal static SafeFileException TooLarge(long maxBytes) =>
        new(SafeFileProblem.TooLarge, $"The file is too large (limit {Math.Max(1, maxBytes / 1024)} KB).");

    /// <summary>Throws if an existing <paramref name="path"/> is a link, a folder, hard-linked or (if given) too large.</summary>
    static void CheckExistingFile(string path, long? maxBytes)
    {
        if (OperatingSystem.IsWindows())
        {
            using var h = WindowsFiles.OpenNoFollow(path, WindowsFiles.FileReadAttributes, out var missing);
            if (missing) return;
            CheckInfo(WindowsFiles.Info(h, path), maxBytes);
            return;
        }
        var info = new FileInfo(path);
        if (!Exists(path)) return;
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null)
            throw new SafeFileException(SafeFileProblem.FileIsLink, $"{info.Name} is a link to another file, so it was left alone.");
        if (info.Attributes.HasFlag(FileAttributes.Directory)) throw new IOException($"{info.Name} is a folder.");
        if (maxBytes is { } max && info.Length > max) throw TooLarge(max);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void CheckInfo(WindowsFiles.FileInfo info, long? maxBytes)
    {
        var name = Path.GetFileName(info.Path);
        if (info.IsReparsePoint) throw new SafeFileException(SafeFileProblem.FileIsLink, $"{name} is a link to another file, so it was left alone.");
        if (info.IsDirectory) throw new IOException($"{name} is a folder.");
        if (info.Links > 1) throw new SafeFileException(SafeFileProblem.HardLinked, $"{name} is hard-linked to another file, so it was left alone.");
        if (maxBytes is { } max && info.Length > max) throw TooLarge(max);
    }

    /// <summary>Opens an existing file for reading after checking it on the same handle; null if missing.</summary>
    static FileStream? OpenCheckedForRead(string path, long maxBytes)
    {
        if (OperatingSystem.IsWindows())
        {
            var h = WindowsFiles.OpenNoFollow(path, WindowsFiles.GenericRead, out var missing);
            if (missing) { h.Dispose(); return null; }
            try
            {
                CheckInfo(WindowsFiles.Info(h, path), maxBytes);
                return new FileStream(h, FileAccess.Read);
            }
            catch { h.Dispose(); throw; }
        }
        if (!Exists(path)) return null;
        CheckExistingFile(path, maxBytes);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }
}
