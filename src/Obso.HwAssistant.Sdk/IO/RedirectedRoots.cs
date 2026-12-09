using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Obso.HwAssistant.Sdk.IO;

/// <summary>
/// Per-user roots whose location the user controls (<see cref="SafeFile.AllowRedirectedRoot"/>): %APPDATA%
/// comes from HKCU, and may legitimately sit behind a junction, a moved profile folder or a <c>subst</c>
/// drive. For such a root, <see cref="FolderGuard"/> opens the root following links and asks the held
/// handle where it really is; <see cref="RootTrust"/> then decides whether the elevated app may write there.
/// The decision is pinned for the rest of the process: once accepted, the root must keep resolving to
/// that same real folder (checked on the handle every time), so swapping a link later is still refused;
/// once refused, it stays refused until the app is started again.
/// </summary>
internal static class RedirectedRoots
{
    static readonly ConcurrentDictionary<string, Entry> Roots = new(StringComparer.OrdinalIgnoreCase);

    internal sealed class Entry(IRootTrustProbe? probe)
    {
        internal readonly Lock Gate = new();
        internal IRootTrustProbe? Probe { get; } = probe;
        /// <summary>The real location accepted for this process (null until decided, or when refused).</summary>
        internal string? Pinned { get; set; }
        /// <summary>Why the root was refused (null unless refused).</summary>
        internal string? RefusedMessage { get; set; }
        internal string? RefusedPath { get; set; }
    }

    /// <summary>Marks <paramref name="root"/> (a full path) as allowed to be redirected. Idempotent; the first probe given wins.</summary>
    internal static void Allow(string root, IRootTrustProbe? probe = null) => Roots.TryAdd(Key(root), new Entry(probe));

    internal static Entry? Find(string root) => Roots.TryGetValue(Key(root), out var e) ? e : null;

    static string Key(string root) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    /// <summary>
    /// Checks the held root (<paramref name="h"/>, opened with READ_CONTROL) whose path is <paramref name="root"/>
    /// and which really is <paramref name="actual"/>; <paramref name="expected"/> is the path with short names
    /// expanded. Throws <see cref="SafeFileException"/> if it can't be used.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static void Verify(Entry entry, string root, string expected, string actual, SafeFileHandle h)
    {
        lock (entry.Gate)
        {
            if (entry.RefusedMessage is { } refused)
                throw new SafeFileException(SafeFileProblem.RootUntrusted, refused) { ActualPath = entry.RefusedPath };
            if (entry.Pinned is { } pinned)
            {
                if (Same(actual, pinned)) return;
                throw new SafeFileException(SafeFileProblem.RootIsLink,
                    $"{root} now really is {actual}, not {pinned} as when OBSO HW Assistant started, so nothing was saved there.")
                { ActualPath = actual };
            }

            var why = RootTrust.WhyUntrusted(entry.Probe ?? WindowsRootTrustProbe.Instance, root, actual, h);
            if (why is null)
            {
                entry.Pinned = actual;
                return;
            }
            entry.RefusedPath = actual;
            entry.RefusedMessage =
                $"{root} {(Same(actual, expected) ? "is" : $"is redirected to {actual}, which is")} a location that can't be trusted ({why}), so nothing was saved there.";
            throw new SafeFileException(SafeFileProblem.RootUntrusted, entry.RefusedMessage) { ActualPath = actual };
        }
    }

    internal static bool Same(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Where a per-user root may really be. The root's path comes from HKCU, which any program running as the
/// user can change, so redirected or not:
/// <list type="bullet">
/// <item>a UNC or device path (<c>\\server\share</c>, <c>\\?\</c>, <c>\\.\</c>), or anything not on a local
/// fixed drive, is refused;</item>
/// <item>anything inside Windows, Program Files or ProgramData is refused;</item>
/// <item>inside the user's own profile folder (from HKLM ProfileList, links resolved) is accepted;</item>
/// <item>anywhere else, the folder must be owned by the user (not Administrators, SYSTEM or
/// TrustedInstaller), carry no integrity label above Medium, and its ACL must let the user create files
/// (no deny entry for the user or its everyday groups, no OWNER RIGHTS entry taking write away).</item>
/// </list>
/// A program running as the user could then already write there without elevation, so steering the
/// elevated app there gains it nothing.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class RootTrust
{
    /// <summary>Null if <paramref name="actual"/> (the real location of <paramref name="root"/>) may be used as the root; else why not.</summary>
    internal static string? WhyUntrusted(IRootTrustProbe probe, string root, string actual, SafeFileHandle h)
    {
        if (IsUncOrDevice(root) || IsUncOrDevice(actual)) return "it is a network or device path";
        if (!probe.IsLocalFixedDrive(actual)) return "it is not on a local fixed drive";

        foreach (var system in probe.ProtectedFolders)
        {
            if (string.IsNullOrWhiteSpace(system)) continue;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(system));
            if (SafeFile.IsInside(actual, full, allowEqual: true) || SafeFile.IsInside(actual, WindowsFiles.LongPath(full), allowEqual: true))
                return $"it is inside {full}";
        }

        if (probe.ProfileFolder is { Length: > 0 } profile
            && SafeFile.IsInside(actual, Path.TrimEndingDirectorySeparator(profile), allowEqual: true))
            return null; // the user's own profile

        var user = probe.CurrentUser;
        var sd = probe.ReadSecurity(h, actual);
        if (sd.Owner is not { } owner) return "it has no owner";
        if (IsPrivileged(owner)) return $"it is owned by {Name(owner)}";
        if (owner != user) return $"it is owned by {Name(owner)}, not by you";
        if (LabelAboveMedium(sd)) return "it has a high integrity label";
        return WhyNoWrite(sd, user);
    }

    static bool IsUncOrDevice(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);

    static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
    static readonly SecurityIdentifier OwnerRights = new("S-1-3-4");

    /// <summary>Groups an ordinary, unelevated user is always in.</summary>
    static readonly SecurityIdentifier[] UserGroups =
    [
        new(WellKnownSidType.WorldSid, null),
        new(WellKnownSidType.AuthenticatedUserSid, null),
        new(WellKnownSidType.BuiltinUsersSid, null),
        new(WellKnownSidType.InteractiveSid, null),
    ];

    const int WriteMask = 0x2 /* FILE_ADD_FILE / WriteData */ | 0x4 /* FILE_ADD_SUBDIRECTORY / AppendData */
        | 0x40000000 /* GENERIC_WRITE */ | 0x10000000 /* GENERIC_ALL */;
    const AceType MandatoryLabelAce = (AceType)0x11;
    const int MediumIntegrity = 0x2000;

    static bool IsPrivileged(SecurityIdentifier sid) => sid == Administrators || sid == LocalSystem || sid == TrustedInstaller;

    /// <summary>
    /// Null if the DACL lets the user (the owner) create files here; else why not. Explicit deny entries for
    /// the user, its everyday groups or OWNER RIGHTS win over any allow; an OWNER RIGHTS entry without write
    /// takes the owner's implicit rights away. No DACL at all means full access.
    /// </summary>
    static string? WhyNoWrite(RawSecurityDescriptor sd, SecurityIdentifier user)
    {
        if (sd.DiscretionaryAcl is not { } dacl) return null;
        bool Applies(SecurityIdentifier sid) => sid == user || sid == OwnerRights || UserGroups.Contains(sid);
        var granted = false;
        foreach (var ace in dacl)
        {
            if (ace is not CommonAce common || common.AceFlags.HasFlag(AceFlags.InheritOnly) || !Applies(common.SecurityIdentifier)) continue;
            var writes = (common.AccessMask & WriteMask) != 0;
            if (common.AceQualifier == AceQualifier.AccessDenied && writes) return "your account is denied write access to it";
            if (common.AceQualifier != AceQualifier.AccessAllowed) continue;
            if (common.SecurityIdentifier == OwnerRights && !writes) return "an OWNER RIGHTS entry takes write access away from its owner";
            if (writes) granted = true;
        }
        return granted ? null : "your account can't write to it";
    }

    /// <summary>Whether the folder's mandatory integrity label is above Medium (an unelevated program couldn't write it).</summary>
    static bool LabelAboveMedium(RawSecurityDescriptor sd)
    {
        if (sd.SystemAcl is not { } sacl) return false;
        foreach (var ace in sacl)
        {
            if (ace.AceType != MandatoryLabelAce || ace is not CustomAce custom) continue;
            var data = custom.GetOpaque();
            if (data is null || data.Length < 4 + 8) continue;
            var sid = new SecurityIdentifier(data, 4); // ACCESS_MASK, then the label SID (S-1-16-<level>)
            var parts = sid.Value.Split('-');
            if (parts.Length == 4 && parts[2] == "16" && int.TryParse(parts[3], out var level) && level > MediumIntegrity) return true;
        }
        return false;
    }

    static string Name(SecurityIdentifier sid)
    {
        try { return sid.Translate(typeof(NTAccount)).Value; }
        catch (SystemException) { return sid.Value; } // not mapped, or no domain controller
    }
}

/// <summary>What <see cref="RootTrust"/> needs to know about the machine; replaceable in tests.</summary>
[SupportedOSPlatform("windows")]
internal interface IRootTrustProbe
{
    /// <summary>The account the process runs as (the same SID elevated or not).</summary>
    SecurityIdentifier CurrentUser { get; }

    /// <summary>Folders a per-user root must never be in.</summary>
    IReadOnlyList<string> ProtectedFolders { get; }

    /// <summary>The current user's profile folder (HKLM ProfileList), links resolved; null if unknown.</summary>
    string? ProfileFolder { get; }

    /// <summary>Whether <paramref name="path"/> is on a local fixed drive.</summary>
    bool IsLocalFixedDrive(string path);

    /// <summary>Owner, DACL and integrity label of the held folder (opened with READ_CONTROL).</summary>
    RawSecurityDescriptor ReadSecurity(SafeFileHandle folder, string displayPath);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsRootTrustProbe : IRootTrustProbe
{
    internal static readonly WindowsRootTrustProbe Instance = new();

    public SecurityIdentifier CurrentUser
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User ?? throw new InvalidOperationException("The current account has no SID.");
        }
    }

    public IReadOnlyList<string> ProtectedFolders =>
    [
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
    ];

    /// <summary>
    /// From HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\&lt;SID&gt;\ProfileImagePath (only
    /// administrators can change it), environment variables expanded, then where that folder really is.
    /// </summary>
    public string? ProfileFolder
    {
        get
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{CurrentUser.Value}");
                if (key?.GetValue("ProfileImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string raw) return null;
                var path = Environment.ExpandEnvironmentVariables(raw);
                if (!Path.IsPathFullyQualified(path)) return null;
                using var h = WindowsFiles.OpenFollowingFolder(path, WindowsFiles.FileReadAttributes | WindowsFiles.Synchronize, out var missing);
                return missing ? null : Path.TrimEndingDirectorySeparator(WindowsFiles.FinalPath(h, path));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
        }
    }

    public bool IsLocalFixedDrive(string path)
    {
        if (Path.GetPathRoot(path) is not { Length: > 0 } drive) return false;
        try { return new DriveInfo(drive).DriveType == DriveType.Fixed; }
        catch (ArgumentException) { return false; }
    }

    public RawSecurityDescriptor ReadSecurity(SafeFileHandle folder, string displayPath) =>
        new(WindowsFiles.SecurityDescriptor(folder, displayPath, withLabel: true), 0);
}
