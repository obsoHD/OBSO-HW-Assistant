using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Obso.HwAssistant.Sdk.IO;

/// <summary>
/// The Windows-only part of <see cref="SafeFile"/>. Everything below a held folder is opened, created,
/// renamed and deleted relative to that folder's handle (NtCreateFile with a root directory,
/// <c>OBJ_DONT_REPARSE</c> and <c>FILE_OPEN_REPARSE_POINT</c>, NtSetInformationFile renames with a root
/// directory and POSIX-semantics deletes on the open handle), never by path, so turning a held folder into a junction can't redirect anything.
/// Only called behind <see cref="OperatingSystem.IsWindows"/>; the rest of the SDK stays portable.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsFiles
{
    internal const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    internal const uint Delete = 0x00010000, ReadControl = 0x00020000, Synchronize = 0x00100000;
    internal const uint FileReadAttributes = 0x80, FileListDirectory = 0x1;

    internal const uint ShareRead = 1, ShareWrite = 2, ShareDelete = 4, ShareAll = ShareRead | ShareWrite | ShareDelete;
    /// <summary>Share mode of a held folder: no delete sharing, so it can't be renamed or deleted while held.</summary>
    internal const uint ShareHeld = ShareRead | ShareWrite;

    internal const uint FileOpen = 1, FileCreate = 2, FileOpenIf = 3;
    internal const uint DirectoryFile = 0x1, SynchronousIo = 0x20, NonDirectoryFile = 0x40, OpenReparsePoint = 0x00200000;

    const uint ObjCaseInsensitive = 0x40, ObjDontReparse = 0x1000;
    const uint OpenExisting = 3, FlagBackupSemantics = 0x02000000, FlagOpenReparsePoint = 0x00200000;

    const int StatusInvalidParameter = unchecked((int)0xC000000D);
    const int StatusReparsePointEncountered = unchecked((int)0xC000050B);
    const int StatusInvalidInfoClass = unchecked((int)0xC0000003), StatusNotSupported = unchecked((int)0xC00000BB);
    const int ErrorFileNotFound = 2, ErrorPathNotFound = 3, ErrorAccessDenied = 5, ErrorSharingViolation = 32;
    const int ErrorFileExists = 80, ErrorAlreadyExists = 183;

    /// <summary>HResult of the <see cref="IOException"/> thrown when a rename target already exists.</summary>
    internal const int AlreadyExistsHResult = unchecked((int)0x800700B7);

    static volatile bool _dontReparseUnsupported;

    internal readonly record struct FileInfo(string Path, FileAttributes Attributes, long Length, uint Links)
    {
        public bool IsReparsePoint => Attributes.HasFlag(FileAttributes.ReparsePoint);
        public bool IsDirectory => Attributes.HasFlag(FileAttributes.Directory);
    }

    /// <summary>
    /// Opens a path without following a link at its end (CreateFileW). Used for the root of a held chain
    /// (whose real location is then checked with <see cref="FinalPath"/>) and for one-off reads.
    /// <paramref name="missing"/> is set (and an invalid handle returned) if it doesn't exist.
    /// </summary>
    internal static SafeFileHandle OpenNoFollow(string path, uint access, out bool missing, bool directory = false) =>
        Open(path, access, out missing, directory, follow: false);

    /// <summary>
    /// Opens a folder, following links: only for a root allowed to be redirected, whose real location is
    /// then judged from the handle (<see cref="FinalPath"/>, <see cref="RedirectedRoots"/>).
    /// </summary>
    internal static SafeFileHandle OpenFollowingFolder(string path, uint access, out bool missing) =>
        Open(path, access, out missing, directory: true, follow: true);

    static SafeFileHandle Open(string path, uint access, out bool missing, bool directory, bool follow)
    {
        var share = directory ? ShareHeld : ShareAll;
        var flags = (follow ? 0 : FlagOpenReparsePoint) | (directory ? FlagBackupSemantics : 0);
        var h = NativeMethods.CreateFileW(path, access, share, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        missing = false;
        if (!h.IsInvalid) return h;
        int err;
        using (h) err = Marshal.GetLastPInvokeError();
        if (err is ErrorFileNotFound or ErrorPathNotFound)
        {
            missing = true;
            return new SafeFileHandle(IntPtr.Zero, ownsHandle: false);
        }
        throw Win32Error(err, path);
    }

    /// <summary>
    /// Opens or creates <paramref name="name"/> (one path component) inside the folder held by
    /// <paramref name="folder"/>, never following a link: the name is resolved from the handle, not a path.
    /// Returns null if it doesn't exist (with <see cref="FileOpen"/>).
    /// </summary>
    internal static SafeFileHandle? OpenChild(SafeFileHandle folder, string name, string displayPath, uint access, uint share,
        uint disposition, uint options, byte[]? securityDescriptor = null)
    {
        if (name.Length == 0 || name is "." or ".." || name.IndexOfAny(['\\', '/', ':']) >= 0)
            throw new ArgumentException("Invalid file name.", nameof(name));
        var status = NtOpen(folder, name, access | Synchronize, share, disposition, options | OpenReparsePoint, securityDescriptor, out var h);
        if (status >= 0) return h;
        h.Dispose();
        if (status == StatusReparsePointEncountered)
            throw new SafeFileException(SafeFileProblem.FolderIsLink, $"{displayPath} is behind a link, so it was left alone.");
        var err = NativeMethods.RtlNtStatusToDosError(status);
        if (err is ErrorFileNotFound or ErrorPathNotFound && disposition == FileOpen) return null;
        throw Win32Error(err, displayPath);
    }

    static int NtOpen(SafeFileHandle folder, string name, uint access, uint share, uint disposition, uint options, byte[]? sd, out SafeFileHandle handle)
    {
        var attributes = ObjCaseInsensitive | (_dontReparseUnsupported ? 0 : ObjDontReparse);
        var status = NtOpenOnce(folder, name, access, share, disposition, options, sd, attributes, out handle);
        if (status == StatusInvalidParameter && (attributes & ObjDontReparse) != 0)
        {
            // Windows before 10 1803 doesn't know OBJ_DONT_REPARSE. A single name opened relative to a held
            // folder with FILE_OPEN_REPARSE_POINT follows no link anyway, so it's only defence in depth.
            handle.Dispose();
            _dontReparseUnsupported = true;
            status = NtOpenOnce(folder, name, access, share, disposition, options, sd, ObjCaseInsensitive, out handle);
        }
        return status;
    }

    static int NtOpenOnce(SafeFileHandle folder, string name, uint access, uint share, uint disposition, uint options, byte[]? sd, uint attributes, out SafeFileHandle handle)
    {
        var nameBuffer = Marshal.StringToHGlobalUni(name);
        var unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        var sdBuffer = IntPtr.Zero;
        var addRef = false;
        try
        {
            Marshal.StructureToPtr(new UnicodeString { Length = (ushort)(name.Length * 2), MaximumLength = (ushort)(name.Length * 2 + 2), Buffer = nameBuffer }, unicode, false);
            if (sd is not null)
            {
                sdBuffer = Marshal.AllocHGlobal(sd.Length);
                Marshal.Copy(sd, 0, sdBuffer, sd.Length);
            }
            folder.DangerousAddRef(ref addRef);
            var oa = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = folder.DangerousGetHandle(),
                ObjectName = unicode,
                Attributes = attributes,
                SecurityDescriptor = sdBuffer,
            };
            return NativeMethods.NtCreateFile(out handle, access, ref oa, out _, IntPtr.Zero, 0x80 /* NORMAL */, share, disposition, options, IntPtr.Zero, 0);
        }
        finally
        {
            if (addRef) folder.DangerousRelease();
            Marshal.FreeHGlobal(nameBuffer);
            Marshal.FreeHGlobal(unicode);
            if (sdBuffer != IntPtr.Zero) Marshal.FreeHGlobal(sdBuffer);
        }
    }

    internal static FileInfo Info(SafeFileHandle h, string path)
    {
        if (!NativeMethods.GetFileInformationByHandle(h, out var i)) throw Win32Error(Marshal.GetLastPInvokeError(), path);
        return new FileInfo(path, (FileAttributes)i.FileAttributes, ((long)i.FileSizeHigh << 32) | i.FileSizeLow, i.NumberOfLinks);
    }

    /// <summary>
    /// Renames the open file <paramref name="h"/> (opened with DELETE) to <paramref name="newName"/> inside the
    /// folder held by <paramref name="folder"/>. Throws an <see cref="IOException"/> with
    /// <see cref="AlreadyExistsHResult"/> if the name is taken and <paramref name="replace"/> is false.
    /// </summary>
    internal static void Rename(SafeFileHandle h, SafeFileHandle folder, string newName, bool replace, string displayPath)
    {
        // FileRenameInformationEx (POSIX semantics) first; FileRenameInformation where that class isn't supported
        var status = TryRename(h, folder, newName, flags: (replace ? 1u : 0u) | 2u /* POSIX_SEMANTICS */, infoClass: 65);
        if (status is StatusInvalidParameter or StatusInvalidInfoClass or StatusNotSupported)
            status = TryRename(h, folder, newName, flags: replace ? 1u : 0u, infoClass: 10);
        if (status >= 0) return;
        var err = NativeMethods.RtlNtStatusToDosError(status);
        if (err is ErrorAlreadyExists or ErrorFileExists) throw new IOException($"{newName} already exists.", AlreadyExistsHResult);
        throw Win32Error(err, displayPath);
    }

    static int TryRename(SafeFileHandle h, SafeFileHandle folder, string newName, uint flags, int infoClass)
    {
        // FILE_RENAME_INFORMATION: { union { BOOLEAN ReplaceIfExists; DWORD Flags; }; HANDLE RootDirectory; DWORD FileNameLength; WCHAR FileName[]; }
        var rootOffset = IntPtr.Size;
        var lengthOffset = rootOffset + IntPtr.Size;
        var nameOffset = lengthOffset + 4;
        var nameBytes = newName.Length * 2;
        // sizeof(FILE_RENAME_INFORMATION) (padded to pointer alignment) plus the name
        var structSize = (nameOffset + 2 + IntPtr.Size - 1) / IntPtr.Size * IntPtr.Size;
        var size = structSize + nameBytes;
        var buffer = Marshal.AllocHGlobal(size);
        var addRef = false;
        try
        {
            for (var i = 0; i < size; i++) Marshal.WriteByte(buffer, i, 0);
            Marshal.WriteInt32(buffer, 0, (int)flags);
            folder.DangerousAddRef(ref addRef);
            Marshal.WriteIntPtr(buffer, rootOffset, folder.DangerousGetHandle());
            Marshal.WriteInt32(buffer, lengthOffset, nameBytes);
            Marshal.Copy(newName.ToCharArray(), 0, buffer + nameOffset, newName.Length);
            return NativeMethods.NtSetInformationFile(h, out _, buffer, (uint)size, infoClass);
        }
        finally
        {
            if (addRef) folder.DangerousRelease();
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Deletes the open file or link <paramref name="h"/> (opened with DELETE): the name goes now, the data when the last handle closes.</summary>
    internal static void DeleteOpen(SafeFileHandle h, string displayPath)
    {
        var buffer = Marshal.AllocHGlobal(4);
        try
        {
            Marshal.WriteInt32(buffer, 0, 0x1 | 0x2); // FILE_DISPOSITION_DELETE | FILE_DISPOSITION_POSIX_SEMANTICS
            var status = NativeMethods.NtSetInformationFile(h, out _, buffer, 4, 64 /* FileDispositionInformationEx */);
            if (status is StatusInvalidParameter or StatusInvalidInfoClass or StatusNotSupported)
            {
                Marshal.WriteInt32(buffer, 0, 1); // FILE_DISPOSITION_INFORMATION { BOOLEAN DeleteFile = TRUE }
                status = NativeMethods.NtSetInformationFile(h, out _, buffer, 1, 13 /* FileDispositionInformation */);
            }
            if (status < 0) throw Win32Error(NativeMethods.RtlNtStatusToDosError(status), displayPath);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>Where the open handle really is (links resolved), as a plain path (no \\?\ prefix).</summary>
    internal static string FinalPath(SafeFileHandle h, string displayPath)
    {
        var buffer = new char[1024];
        while (true)
        {
            var n = NativeMethods.GetFinalPathNameByHandleW(h, buffer, (uint)buffer.Length, 0);
            if (n == 0) throw Win32Error(Marshal.GetLastPInvokeError(), displayPath);
            if (n < buffer.Length) return StripPrefix(new string(buffer, 0, (int)n));
            buffer = new char[n + 1];
        }
    }

    /// <summary>The path with short (8.3) names expanded, without resolving links; the path itself if that fails.</summary>
    internal static string LongPath(string path)
    {
        var buffer = new char[1024];
        var n = NativeMethods.GetLongPathNameW(path, buffer, (uint)buffer.Length);
        if (n > buffer.Length)
        {
            buffer = new char[n];
            n = NativeMethods.GetLongPathNameW(path, buffer, (uint)buffer.Length);
        }
        return n == 0 || n > buffer.Length ? path : StripPrefix(new string(buffer, 0, (int)n));
    }

    static string StripPrefix(string p) =>
        p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + p[8..]
        : p.StartsWith(@"\\?\", StringComparison.Ordinal) ? p[4..]
        : p;

    /// <summary>
    /// The owner and DACL (and, with <paramref name="withLabel"/>, the mandatory integrity label) of an open
    /// handle (opened with READ_CONTROL), in binary form.
    /// </summary>
    internal static byte[] SecurityDescriptor(SafeFileHandle h, string displayPath, bool withLabel = false)
    {
        var what = 0x1u /* OWNER */ | 0x4u /* DACL */ | (withLabel ? 0x10u /* LABEL */ : 0u);
        var err = NativeMethods.GetSecurityInfo(h, 1 /* SE_FILE_OBJECT */, what, out _, out _, out _, out _, out var sd);
        if (err != 0) throw Win32Error((int)err, displayPath);
        try
        {
            var bytes = new byte[NativeMethods.GetSecurityDescriptorLength(sd)];
            Marshal.Copy(sd, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { NativeMethods.LocalFree(sd); }
    }

    internal static Exception Win32Error(int err, string path) => err switch
    {
        ErrorSharingViolation => new SafeFileException(SafeFileProblem.InUse, $"{System.IO.Path.GetFileName(path)} is in use by another program."),
        ErrorAccessDenied => new UnauthorizedAccessException($"Access to {path} was denied."),
        ErrorFileNotFound or ErrorPathNotFound => new FileNotFoundException($"{path} doesn't exist.", path),
        ErrorAlreadyExists or ErrorFileExists => new IOException($"{path} already exists.", AlreadyExistsHResult),
        _ => new IOException($"{Marshal.GetPInvokeErrorMessage(err)} ({path})", unchecked((int)0x80070000) | err),
    };

    [StructLayout(LayoutKind.Sequential)]
    struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoStatusBlock
    {
        public IntPtr Status;
        public IntPtr Information;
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

        [DllImport("ntdll.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int NtCreateFile(out SafeFileHandle fileHandle, uint desiredAccess, ref ObjectAttributes objectAttributes,
            out IoStatusBlock ioStatusBlock, IntPtr allocationSize, uint fileAttributes, uint shareAccess, uint createDisposition,
            uint createOptions, IntPtr eaBuffer, uint eaLength);

        [DllImport("ntdll.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int RtlNtStatusToDosError(int status);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

        [DllImport("ntdll.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int NtSetInformationFile(SafeFileHandle fileHandle, out IoStatusBlock ioStatusBlock, IntPtr fileInformation, uint length, int fileInformationClass);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint GetLongPathNameW(string lpszShortPath, [Out] char[] lpszLongPath, uint cchBuffer);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint GetSecurityInfo(SafeFileHandle handle, int objectType, uint securityInfo,
            out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr securityDescriptor);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint GetSecurityDescriptorLength(IntPtr securityDescriptor);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern IntPtr LocalFree(IntPtr hMem);
    }
}
