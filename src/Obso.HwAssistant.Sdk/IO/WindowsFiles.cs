using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Obso.HwAssistant.Sdk.IO;

/// <summary>
/// The Windows-only part of <see cref="SafeFile"/>: opening files and folders without following links
/// and reading their attributes, size and hard-link count from the open handle. Only called behind
/// <see cref="OperatingSystem.IsWindows"/>; the rest of the SDK stays portable.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsFiles
{
    internal const uint GenericRead = 0x80000000;
    internal const uint FileReadAttributes = 0x80;
    internal const uint FileListDirectory = 0x1;

    const uint ShareRead = 1, ShareWrite = 2, ShareDelete = 4;
    const uint OpenExisting = 3;
    const uint FlagBackupSemantics = 0x02000000, FlagOpenReparsePoint = 0x00200000;
    const int ErrorFileNotFound = 2, ErrorPathNotFound = 3, ErrorAccessDenied = 5, ErrorSharingViolation = 32;

    internal readonly record struct FileInfo(string Path, FileAttributes Attributes, long Length, uint Links)
    {
        public bool IsReparsePoint => Attributes.HasFlag(FileAttributes.ReparsePoint);
        public bool IsDirectory => Attributes.HasFlag(FileAttributes.Directory);
    }

    /// <summary>
    /// Opens a file (or with <paramref name="directory"/>, a folder) without following a link at the end of
    /// the path. A file is opened sharing everything; a folder without delete sharing, so while the handle
    /// is open nobody can rename, delete or replace it. <paramref name="missing"/> is set (and an invalid
    /// handle returned) if it doesn't exist.
    /// </summary>
    internal static SafeFileHandle OpenNoFollow(string path, uint access, out bool missing, bool directory = false)
    {
        var share = directory ? ShareRead | ShareWrite : ShareRead | ShareWrite | ShareDelete;
        var flags = FlagOpenReparsePoint | (directory ? FlagBackupSemantics : 0);
        var h = NativeMethods.CreateFileW(path, access, share, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        missing = false;
        if (!h.IsInvalid) return h;
        var err = Marshal.GetLastPInvokeError();
        h.Dispose();
        switch (err)
        {
            case ErrorFileNotFound or ErrorPathNotFound:
                missing = true;
                return new SafeFileHandle(IntPtr.Zero, ownsHandle: false);
            case ErrorSharingViolation:
                throw new SafeFileException(SafeFileProblem.InUse, $"{System.IO.Path.GetFileName(path)} is in use by another program.");
            case ErrorAccessDenied:
                throw new UnauthorizedAccessException($"Access to {path} was denied.");
            default:
                throw new IOException($"{Marshal.GetPInvokeErrorMessage(err)} ({path})", unchecked((int)0x80070000) | err);
        }
    }

    internal static FileInfo Info(SafeFileHandle h, string path)
    {
        if (!NativeMethods.GetFileInformationByHandle(h, out var i))
        {
            var err = Marshal.GetLastPInvokeError();
            throw new IOException($"{Marshal.GetPInvokeErrorMessage(err)} ({path})", unchecked((int)0x80070000) | err);
        }
        return new FileInfo(path, (FileAttributes)i.FileAttributes, ((long)i.FileSizeHigh << 32) | i.FileSizeLow, i.NumberOfLinks);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh;
        public uint LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh, FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh, FileIndexLow;
    }

    static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);
    }
}

/// <summary>
/// Checks (and on Windows holds open) every folder from a trusted root down to a target folder, refusing
/// junctions and symbolic links, and checks that no folder above the root is a link either.
/// </summary>
internal sealed class FolderGuard : IDisposable
{
    readonly List<SafeFileHandle> _handles = [];

    FolderGuard() { }

    /// <summary>
    /// Returns a guard that holds <paramref name="root"/> and every folder down to <paramref name="folder"/>.
    /// Missing folders are created with <paramref name="create"/>; without it, returns null if one is missing.
    /// </summary>
    public static FolderGuard? Open(string root, string folder, bool create)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!SafeFile.IsInside(folder, root, allowEqual: true))
            throw new SafeFileException(SafeFileProblem.OutsideRoot, "The file is not in the folder it should be in.");

        for (var up = Directory.GetParent(root); up is not null; up = up.Parent)
            if (up.Exists && up.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new SafeFileException(SafeFileProblem.RootIsLink, $"A folder above {root} is a link to another location, so nothing was saved there.");

        var parts = new List<string> { root };
        var rest = folder.Length > root.Length ? folder[(root.Length + 1)..] : "";
        foreach (var segment in rest.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            parts.Add(Path.Combine(parts[^1], segment));

        var guard = new FolderGuard();
        try
        {
            for (var i = 0; i < parts.Count; i++)
            {
                var dir = parts[i];
                if (!Directory.Exists(dir) && !File.Exists(dir))
                {
                    if (!create) { guard.Dispose(); return null; }
                    if (i == 0) throw new SafeFileException(SafeFileProblem.OutsideRoot, $"{root} doesn't exist, so nothing was saved there.");
                    Directory.CreateDirectory(dir); // one level: its parent is already held
                }
                guard.Hold(dir, isRoot: i == 0);
            }
            return guard;
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    void Hold(string dir, bool isRoot)
    {
        FileAttributes attributes;
        if (OperatingSystem.IsWindows())
        {
            var h = WindowsFiles.OpenNoFollow(dir, WindowsFiles.FileListDirectory | WindowsFiles.FileReadAttributes, out var missing, directory: true);
            if (missing) { h.Dispose(); throw new DirectoryNotFoundException($"{dir} disappeared while saving."); }
            _handles.Add(h);
            attributes = WindowsFiles.Info(h, dir).Attributes;
        }
        else
        {
            var info = new DirectoryInfo(dir);
            attributes = info.Attributes;
            if (info.LinkTarget is not null) attributes |= FileAttributes.ReparsePoint;
        }
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
            throw isRoot
                ? new SafeFileException(SafeFileProblem.RootIsLink, $"{dir} is a link to another location, so nothing was saved there.")
                : new SafeFileException(SafeFileProblem.FolderIsLink, $"The folder {Path.GetFileName(dir)} is a link to another location, so nothing was saved there.");
        if (!attributes.HasFlag(FileAttributes.Directory)) throw new IOException($"{dir} is not a folder.");
    }

    public void Dispose()
    {
        foreach (var h in _handles) h.Dispose();
        _handles.Clear();
    }
}
