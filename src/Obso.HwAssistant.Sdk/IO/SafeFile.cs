using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Obso.HwAssistant.Sdk.IO;

/// <summary>Why <see cref="SafeFile"/> refused to touch a file.</summary>
public enum SafeFileProblem
{
    /// <summary>The path is not inside the root it was checked against, or the root is not a usable folder.</summary>
    OutsideRoot,
    /// <summary>The root folder itself (or a folder above it) is a junction or symbolic link, or the root isn't really where its path says.</summary>
    RootIsLink,
    /// <summary>A folder between the root and the file is a junction or symbolic link.</summary>
    FolderIsLink,
    /// <summary>The file is a symbolic link, junction or other reparse point.</summary>
    FileIsLink,
    /// <summary>The file has more than one hard link, so writing it could change another file too.</summary>
    HardLinked,
    /// <summary>The file is larger than the caller allows.</summary>
    TooLarge,
    /// <summary>Another program holds the file or a folder on the way in a way that prevents using it.</summary>
    InUse,
    /// <summary>A folder that should be writable by administrators only is not.</summary>
    NotAdminOnly,
    /// <summary>
    /// A root allowed to be redirected (<see cref="SafeFile.AllowRedirectedRoot"/>) really is a folder that can't
    /// be trusted: one in a system folder, or one the current user doesn't own and can't write to.
    /// <see cref="SafeFileException.ActualPath"/> says where it really is.
    /// </summary>
    RootUntrusted,
}

/// <summary>A file operation was refused because the path is not safe for an elevated process to use.</summary>
public sealed class SafeFileException(SafeFileProblem problem, string message, Exception? inner = null) : IOException(message, inner)
{
    public SafeFileProblem Problem { get; } = problem;

    /// <summary>For <see cref="SafeFileProblem.RootUntrusted"/> and a moved root: where the root really is.</summary>
    public string? ActualPath { get; init; }
}

/// <summary>
/// File access for an elevated process in folders that unelevated programs can change (%APPDATA%).
/// Every operation names a trusted <c>root</c> and a path inside it, and:
/// <list type="bullet">
/// <item>refuses if the root, any folder above it, or any folder from the root down to the file is a
/// junction, symbolic link or other reparse point, or if the root isn't really where its path says
/// (unless the root was allowed to be redirected, <see cref="AllowRedirectedRoot"/>);</item>
/// <item>on Windows, holds every folder from the root down for the whole operation (no delete sharing,
/// each opened relative to its held parent without following links), and creates, opens, renames and
/// deletes files relative to the held folder's handle, never by path, so even a held folder turned into
/// a junction in place can't redirect anything;</item>
/// <item>refuses an existing file that is a link or has more than one hard link;</item>
/// <item>writes into a new random file in the same folder (create-new, never opens an existing file),
/// flushes it to disk and then renames it over the target, so the target is either the old or the new
/// content; the temp file is deleted if anything fails;</item>
/// <item>reads at most a caller-given number of bytes, from the handle that was checked.</item>
/// </list>
/// Renaming or deleting a link acts on the link itself, never on what it points to. Outside Windows the
/// same checks are made by path (best effort).
/// </summary>
public static class SafeFile
{
    /// <summary>Default read limit for small settings-style files: 1 MiB.</summary>
    public const long DefaultMaxBytes = 1024 * 1024;

    /// <summary>
    /// Lets <paramref name="root"/> (a per-user folder such as %APPDATA%) sit behind a junction, a moved
    /// profile folder or a <c>subst</c> / mapped drive. Without this, a root whose real location differs
    /// from its path is refused. With it, the path itself is not trusted either (it may come from HKCU):
    /// redirected or not, the real location must be on a local fixed drive, outside system folders, and
    /// either inside the user's profile folder or a folder the current user owns and can write to (so a
    /// program running as the user could write there anyway); otherwise operations fail with
    /// <see cref="SafeFileProblem.RootUntrusted"/>.
    /// Decided on the first operation under the root and pinned for the rest of the process: if the root
    /// later resolves anywhere else, it is refused. Call before the first operation; calling again does nothing.
    /// </summary>
    public static void AllowRedirectedRoot(string root) => RedirectedRoots.Allow(CheckRoot(root));

    static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Test hook: runs (on the calling thread) once the folders of a write are held, before the temp file is made.</summary>
    [ThreadStatic] internal static Action<string>? FoldersHeldHook;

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
        using var guard = FolderGuard.Open(rootFull, folder, create: true)!;
        if (OperatingSystem.IsWindows()) WriteWindows(guard, name, write);
        else WritePortable(guard, name, write);
    }

    [SupportedOSPlatform("windows")]
    static void WriteWindows(FolderGuard guard, string name, Action<Stream> write)
    {
        var target = Path.Combine(guard.Path, name);
        CheckChild(guard, name);
        FoldersHeldHook?.Invoke(guard.Path);

        var tmpName = $".{name}.{Path.GetRandomFileName()}.tmp";
        var tmp = WindowsFiles.OpenChild(guard.Handle, tmpName, target, WindowsFiles.GenericWrite | WindowsFiles.Delete, 0,
            WindowsFiles.FileCreate, WindowsFiles.NonDirectoryFile | WindowsFiles.SynchronousIo)!;
        var fs = new FileStream(tmp, FileAccess.Write, bufferSize: 4096);
        var done = false;
        try
        {
            write(fs);
            fs.Flush(flushToDisk: true);
            CheckChild(guard, name); // again, right before the rename
            WindowsFiles.Rename(tmp, guard.Handle, name, replace: true, target);
            done = true;
        }
        finally
        {
            if (!done)
            {
                try { WindowsFiles.DeleteOpen(tmp, target); }
                catch (Exception) { /* cleanup must not hide the real error */ }
            }
            try { fs.Dispose(); }
            catch (Exception) when (!done) { /* the temp file is already deleted */ }
        }
    }

    static void WritePortable(FolderGuard guard, string name, Action<Stream> write)
    {
        var target = Path.Combine(guard.Path, name);
        CheckPortableFile(target, maxBytes: null);
        FoldersHeldHook?.Invoke(guard.Path);
        var tmp = Path.Combine(guard.Path, $".{name}.{Path.GetRandomFileName()}.tmp");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(fs);
                fs.Flush(flushToDisk: true);
            }
            CheckPortableFile(target, maxBytes: null);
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
        var (rootFull, folder, name) = Split(root, path);
        using var guard = FolderGuard.Open(rootFull, folder, create: false);
        if (guard is null) return null;
        FileStream? fs;
        if (OperatingSystem.IsWindows())
        {
            var h = WindowsFiles.OpenChild(guard.Handle, name, Path.Combine(folder, name), WindowsFiles.GenericRead, WindowsFiles.ShareAll,
                WindowsFiles.FileOpen, WindowsFiles.SynchronousIo);
            if (h is null) return null;
            fs = Checked(h, Path.Combine(folder, name), maxBytes, hardLinks: true);
        }
        else
        {
            var full = Path.Combine(folder, name);
            if (!Exists(full)) return null;
            CheckPortableFile(full, maxBytes);
            fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        using (fs) return ReadLimited(fs, maxBytes);
    }

    /// <summary>As <see cref="ReadAllBytesLimited"/>, decoded as text (UTF-8 unless the file has another BOM).</summary>
    public static string? ReadAllTextLimited(string root, string path, long maxBytes) =>
        ReadAllBytesLimited(root, path, maxBytes) is { } bytes ? Decode(bytes) : null;

    /// <summary>
    /// Reads a file outside any trusted root (another program's manifest, say) as untrusted text: not
    /// through a link at its end, at most <paramref name="maxBytes"/>. Folders on the way are not checked.
    /// </summary>
    public static string ReadUntrustedText(string path, long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        path = Path.GetFullPath(path);
        FileStream fs;
        if (OperatingSystem.IsWindows())
        {
            var h = WindowsFiles.OpenNoFollow(path, WindowsFiles.GenericRead, out var missing);
            if (missing) { h.Dispose(); throw new FileNotFoundException($"{path} doesn't exist.", path); }
            fs = Checked(h, path, maxBytes, hardLinks: false);
        }
        else
        {
            CheckPortableFile(path, maxBytes);
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        using (fs) return Decode(ReadLimited(fs, maxBytes));
    }

    /// <summary>
    /// Renames <paramref name="path"/> to <c>name.&lt;tag&gt;-yyyyMMdd-HHmmss[-n]</c> in the same folder, never
    /// replacing anything. Returns the new path, or null if there was nothing to rename.
    /// </summary>
    public static string? MoveAside(string root, string path, string tag)
    {
        if (tag.Length == 0 || tag.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || tag.Contains('.', StringComparison.Ordinal))
            throw new ArgumentException("Invalid tag.", nameof(tag));
        var (rootFull, folder, name) = Split(root, path);
        using var guard = FolderGuard.Open(rootFull, folder, create: false);
        if (guard is null) return null;
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        string NameFor(int i) => $"{name}.{tag}-{stamp}{(i == 0 ? "" : "-" + i)}";

        if (OperatingSystem.IsWindows())
        {
            using var h = WindowsFiles.OpenChild(guard.Handle, name, Path.Combine(folder, name),
                WindowsFiles.Delete | WindowsFiles.FileReadAttributes, WindowsFiles.ShareAll, WindowsFiles.FileOpen, 0);
            if (h is null) return null;
            for (var i = 0; i < 100; i++)
            {
                try
                {
                    WindowsFiles.Rename(h, guard.Handle, NameFor(i), replace: false, Path.Combine(folder, name));
                    return Path.Combine(folder, NameFor(i));
                }
                catch (IOException e) when (e.HResult == WindowsFiles.AlreadyExistsHResult) { /* taken: try the next */ }
            }
        }
        else
        {
            var source = Path.Combine(folder, name);
            if (!Exists(source)) return null;
            for (var i = 0; i < 100; i++)
            {
                var dest = Path.Combine(folder, NameFor(i));
                if (Exists(dest)) continue;
                try { File.Move(source, dest, overwrite: false); return dest; }
                catch (IOException) when (Exists(dest)) { /* lost a race for that name: try the next */ }
            }
        }
        throw new IOException($"Couldn't find a free name to set {name} aside.");
    }

    /// <summary>
    /// Deletes <paramref name="path"/> (inside <paramref name="root"/>) if it exists. A link is deleted
    /// itself, never what it points to; a real folder is refused. Returns whether something was deleted.
    /// </summary>
    public static bool Delete(string root, string path)
    {
        var (rootFull, folder, name) = Split(root, path);
        using var guard = FolderGuard.Open(rootFull, folder, create: false);
        if (guard is null) return false;
        var full = Path.Combine(folder, name);
        if (OperatingSystem.IsWindows())
        {
            using var h = WindowsFiles.OpenChild(guard.Handle, name, full,
                WindowsFiles.Delete | WindowsFiles.FileReadAttributes, WindowsFiles.ShareAll, WindowsFiles.FileOpen, 0);
            if (h is null) return false;
            var info = WindowsFiles.Info(h, full);
            if (info.IsDirectory && !info.IsReparsePoint) throw new IOException($"{name} is a folder.");
            WindowsFiles.DeleteOpen(h, full);
            return true;
        }
        if (!Exists(full)) return false;
        var attributes = File.GetAttributes(full);
        var isLink = attributes.HasFlag(FileAttributes.ReparsePoint) || new FileInfo(full).LinkTarget is not null;
        if (attributes.HasFlag(FileAttributes.Directory) && !isLink) throw new IOException($"{name} is a folder.");
        if (attributes.HasFlag(FileAttributes.Directory)) Directory.Delete(full);
        else File.Delete(full);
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

    // ---- helpers ----

    [SupportedOSPlatform("windows")]
    static void CheckChild(FolderGuard guard, string name)
    {
        var full = Path.Combine(guard.Path, name);
        using var h = WindowsFiles.OpenChild(guard.Handle, name, full, WindowsFiles.FileReadAttributes, WindowsFiles.ShareAll, WindowsFiles.FileOpen, 0);
        if (h is not null) CheckInfo(WindowsFiles.Info(h, full), maxBytes: null, hardLinks: true);
    }

    /// <summary>Checks the open handle and wraps it in a stream; disposes it if the check fails.</summary>
    [SupportedOSPlatform("windows")]
    static FileStream Checked(SafeFileHandle h, string path, long maxBytes, bool hardLinks)
    {
        try
        {
            CheckInfo(WindowsFiles.Info(h, path), maxBytes, hardLinks);
            return new FileStream(h, FileAccess.Read);
        }
        catch
        {
            h.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    static void CheckInfo(WindowsFiles.FileInfo info, long? maxBytes, bool hardLinks)
    {
        var name = Path.GetFileName(info.Path);
        if (info.IsReparsePoint) throw new SafeFileException(SafeFileProblem.FileIsLink, $"{name} is a link to another file, so it was left alone.");
        if (info.IsDirectory) throw new IOException($"{name} is a folder.");
        if (hardLinks && info.Links > 1) throw new SafeFileException(SafeFileProblem.HardLinked, $"{name} is hard-linked to another file, so it was left alone.");
        if (maxBytes is { } max && info.Length > max) throw TooLarge(max);
    }

    /// <summary>Portable fallback: the same checks by path (no hard-link count).</summary>
    static void CheckPortableFile(string path, long? maxBytes)
    {
        if (!Exists(path)) return;
        var info = new FileInfo(path);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null)
            throw new SafeFileException(SafeFileProblem.FileIsLink, $"{info.Name} is a link to another file, so it was left alone.");
        if (info.Attributes.HasFlag(FileAttributes.Directory)) throw new IOException($"{info.Name} is a folder.");
        if (maxBytes is { } max && info.Length > max) throw TooLarge(max);
    }

    /// <summary>Reads at most <paramref name="maxBytes"/> + 1 bytes: the size was checked, but the file can still grow.</summary>
    static byte[] ReadLimited(FileStream fs, long maxBytes)
    {
        var buffer = new byte[Math.Min(fs.Length, maxBytes) + 1];
        int total = 0, n;
        while (total < buffer.Length && (n = fs.Read(buffer, total, buffer.Length - total)) > 0) total += n;
        if (total > maxBytes) throw TooLarge(maxBytes);
        return buffer[..total];
    }

    static string Decode(byte[] bytes)
    {
        using var r = new StreamReader(new MemoryStream(bytes), Utf8NoBom, detectEncodingFromByteOrderMarks: true);
        return r.ReadToEnd();
    }

    /// <summary>Whether <paramref name="path"/> exists as a file, folder or link (dangling links count).</summary>
    static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; } // doesn't follow a final link, so a dangling one counts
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
}
