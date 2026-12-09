using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Obso.HwAssistant.Sdk.IO;

/// <summary>
/// Roots that may legitimately sit behind a junction, a moved profile folder or a <c>subst</c> / mapped
/// drive (<see cref="SafeFile.AllowRedirectedRoot"/>). For such a root, <see cref="FolderGuard"/> opens the
/// root following links and asks the held handle where it really is. The first time in the process:
/// <list type="bullet">
/// <item>a real location under a protected system folder (Windows, Program Files, ProgramData) is refused;</item>
/// <item>a real location equal to the root's path is accepted;</item>
/// <item>a different real location is accepted only if that folder is owned by the current user (not
/// Administrators, SYSTEM or TrustedInstaller) and its ACL lets the user write to it. A same-user,
/// unelevated program could then already write there itself, so steering the elevated app there gains it
/// nothing; a folder only administrators can change is refused.</item>
/// </list>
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
        /// <summary>Why the root was refused, and its real location then (null unless refused).</summary>
        internal SafeFileException? Refused { get; set; }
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
            if (entry.Refused is { } refused)
                throw new SafeFileException(refused.Problem, refused.Message) { ActualPath = refused.ActualPath };
            if (entry.Pinned is { } pinned)
            {
                if (Same(actual, pinned)) return;
                throw new SafeFileException(SafeFileProblem.RootIsLink,
                    $"{root} now really is {actual}, not {pinned} as when OBSO HW Assistant started, so nothing was saved there.")
                { ActualPath = actual };
            }

            var why = RootTrust.WhyUntrusted(entry.Probe ?? WindowsRootTrustProbe.Instance, expected, actual, h);
            if (why is null)
            {
                entry.Pinned = actual;
                return;
            }
            entry.Refused = new SafeFileException(SafeFileProblem.RootUntrusted,
                $"{root} {(Same(actual, expected) ? "is" : $"is redirected to {actual}, which is")} a location that can't be trusted ({why}), so nothing was saved there.")
            { ActualPath = actual };
            throw new SafeFileException(entry.Refused.Problem, entry.Refused.Message) { ActualPath = actual };
        }
    }

    internal static bool Same(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);
}

/// <summary>The trust rule of <see cref="RedirectedRoots"/>: where a redirected root may really be.</summary>
[SupportedOSPlatform("windows")]
internal static class RootTrust
{
    /// <summary>Null if <paramref name="actual"/> may be used as the root; else why not.</summary>
    internal static string? WhyUntrusted(IRootTrustProbe probe, string expected, string actual, SafeFileHandle h)
    {
        foreach (var system in probe.ProtectedFolders)
        {
            if (string.IsNullOrWhiteSpace(system)) continue;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(system));
            if (SafeFile.IsInside(actual, full, allowEqual: true) || SafeFile.IsInside(actual, WindowsFiles.LongPath(full), allowEqual: true))
                return $"it is inside {full}";
        }
        if (RedirectedRoots.Same(actual, expected)) return null; // not redirected

        var user = probe.CurrentUser;
        var security = probe.ReadSecurity(h, actual);
        var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner is null) return "it has no owner";
        if (IsPrivileged(owner)) return $"it is owned by {Name(owner)}";
        if (owner != user) return $"it is owned by {Name(owner)}, not by you";
        if (!GrantsWrite(security, user)) return "your account can't write to it";
        return null;
    }

    static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    /// <summary>Groups an ordinary, unelevated user is always in: a write grant to these is a grant to the user.</summary>
    static readonly SecurityIdentifier[] UserGroups =
    [
        new(WellKnownSidType.WorldSid, null),
        new(WellKnownSidType.AuthenticatedUserSid, null),
        new(WellKnownSidType.BuiltinUsersSid, null),
        new(WellKnownSidType.InteractiveSid, null),
    ];

    const FileSystemRights WriteRights = FileSystemRights.WriteData | FileSystemRights.AppendData
        | (FileSystemRights)0x40000000 /* GENERIC_WRITE */ | (FileSystemRights)0x10000000 /* GENERIC_ALL */;

    static bool IsPrivileged(SecurityIdentifier sid) => sid == Administrators || sid == LocalSystem || sid == TrustedInstaller;

    /// <summary>Whether an allow entry gives the user (or a group every user is in) the right to create files and folders.</summary>
    static bool GrantsWrite(DirectorySecurity security, SecurityIdentifier user)
    {
        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & WriteRights) == 0) continue;
            if (rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)) continue; // only for children, not this folder
            if (rule.IdentityReference is SecurityIdentifier sid && (sid == user || UserGroups.Contains(sid))) return true;
        }
        return false;
    }

    static string Name(SecurityIdentifier sid)
    {
        try { return sid.Translate(typeof(NTAccount)).Value; }
        catch (SystemException) { return sid.Value; } // not mapped, or no domain controller
    }
}

/// <summary>What <see cref="RedirectedRoots"/> needs to know about the machine; replaceable in tests.</summary>
[SupportedOSPlatform("windows")]
internal interface IRootTrustProbe
{
    /// <summary>The account the process runs as (the same SID elevated or not).</summary>
    SecurityIdentifier CurrentUser { get; }

    /// <summary>Folders a redirected root must never be in.</summary>
    IReadOnlyList<string> ProtectedFolders { get; }

    /// <summary>Owner and DACL of the held folder (opened with READ_CONTROL).</summary>
    DirectorySecurity ReadSecurity(SafeFileHandle folder, string displayPath);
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

    public DirectorySecurity ReadSecurity(SafeFileHandle folder, string displayPath)
    {
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorBinaryForm(WindowsFiles.SecurityDescriptor(folder, displayPath));
        return security;
    }
}
