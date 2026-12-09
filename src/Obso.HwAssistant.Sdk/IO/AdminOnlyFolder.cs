using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Obso.HwAssistant.Sdk.IO;

/// <summary>
/// A folder for machine-wide state that the elevated app writes, such as the fan-control marker:
/// <c>%ProgramData%\ObsoHwAssistant</c>, created with an explicit, non-inherited ACL (Administrators and
/// SYSTEM full control, Users read). Any user can create folders in ProgramData, so an existing folder is
/// used only if it is a real folder owned by Administrators, SYSTEM or TrustedInstaller whose ACL lets
/// only those change it. Anything else there is renamed aside (<c>name.untrusted-&lt;time&gt;</c>, never
/// followed or deleted) and a fresh folder is created. All of it relative to the held parent's handle.
/// </summary>
[SupportedOSPlatform("windows")]
public static class AdminOnlyFolder
{
    static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    static readonly SecurityIdentifier CreatorOwner = new(WellKnownSidType.CreatorOwnerSid, null);
    static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    const FileSystemRights WriteRights = FileSystemRights.WriteData | FileSystemRights.AppendData
        | FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership
        | (FileSystemRights)0x40000000 /* GENERIC_WRITE */ | (FileSystemRights)0x10000000 /* GENERIC_ALL */;

    /// <summary>Tag in the name of a folder set aside by <see cref="Ensure"/>.</summary>
    public const string SetAsideTag = "untrusted";

    /// <summary>
    /// Creates <c>parent\name</c> admin-only, or checks an existing one (setting it aside and starting fresh
    /// if it can't be trusted), and returns its full path. <paramref name="parent"/> must be a trusted,
    /// admin-controlled folder such as ProgramData. Throws <see cref="SafeFileException"/> if no trusted
    /// folder can be made (for example when not running as administrator).
    /// </summary>
    public static string Ensure(string parent, string name)
    {
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..")
            throw new ArgumentException("Invalid folder name.", nameof(name));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        var path = Path.Combine(root, name);
        const uint access = WindowsFiles.FileListDirectory | WindowsFiles.FileReadAttributes | WindowsFiles.ReadControl;

        using var guard = FolderGuard.Open(root, root, create: false)
            ?? throw new SafeFileException(SafeFileProblem.OutsideRoot, $"{root} doesn't exist.");

        string? problem;
        using (var existing = TryOpen(guard.Handle, name, path, access, out problem))
        {
            if (existing is not null && (problem = WhyUnusable(existing, path)) is null) return path;
        }
        if (problem is not null)
        {
            var aside = SetAside(guard.Handle, name, path);
            Trace.TraceWarning("{0} couldn't be trusted ({1}); renamed to {2} and created again.", path, problem, aside);
        }

        var sd = Secure().GetSecurityDescriptorBinaryForm();
        using var created = WindowsFiles.OpenChild(guard.Handle, name, path, access, WindowsFiles.ShareHeld,
            WindowsFiles.FileCreate, WindowsFiles.DirectoryFile, sd)!;
        if (WhyUnusable(created, path) is { } why)
            throw new SafeFileException(SafeFileProblem.NotAdminOnly, $"Couldn't create {path} for administrators only ({why}). Is the app running as administrator?");
        return path;
    }

    /// <summary>Opens the existing entry without following it; null if missing. An entry that can't be opened for checking is reported as untrusted.</summary>
    static SafeFileHandle? TryOpen(SafeFileHandle parent, string name, string path, uint access, out string? problem)
    {
        problem = null;
        try { return WindowsFiles.OpenChild(parent, name, path, access, WindowsFiles.ShareHeld, WindowsFiles.FileOpen, 0); }
        catch (Exception e) when (e is UnauthorizedAccessException or SafeFileException { Problem: SafeFileProblem.FolderIsLink })
        {
            problem = e.Message;
            return null;
        }
    }

    /// <summary>Null if the open folder is a real folder that only trusted accounts own and can change; else why not.</summary>
    static string? WhyUnusable(SafeFileHandle h, string path)
    {
        var info = WindowsFiles.Info(h, path);
        if (info.IsReparsePoint) return "it is a link";
        if (!info.IsDirectory) return "it is not a folder";
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorBinaryForm(WindowsFiles.SecurityDescriptor(h, path));
        var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (!IsTrusted(owner)) return $"owned by {owner?.Value ?? "nobody"}";
        if (!IsAdminOnly(security)) return "non-administrators can change it";
        return null;
    }

    static string SetAside(SafeFileHandle parent, string name, string path)
    {
        using var h = WindowsFiles.OpenChild(parent, name, path, WindowsFiles.Delete | WindowsFiles.FileReadAttributes,
            WindowsFiles.ShareAll, WindowsFiles.FileOpen, 0)
            ?? throw new DirectoryNotFoundException($"{path} disappeared while it was being checked.");
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        for (var i = 0; i < 100; i++)
        {
            var aside = $"{name}.{SetAsideTag}-{stamp}{(i == 0 ? "" : "-" + i)}";
            try
            {
                WindowsFiles.Rename(h, parent, aside, replace: false, path);
                return Path.Combine(Path.GetDirectoryName(path)!, aside);
            }
            catch (IOException e) when (e.HResult == WindowsFiles.AlreadyExistsHResult) { /* taken: try the next */ }
        }
        throw new SafeFileException(SafeFileProblem.NotAdminOnly, $"{path} can't be trusted and couldn't be renamed aside.");
    }

    /// <summary>Whether every allow entry that grants any write right (including to new children) is for a trusted account.</summary>
    public static bool IsAdminOnly(DirectorySecurity security)
    {
        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & WriteRights) == 0) continue;
            var sid = rule.IdentityReference as SecurityIdentifier;
            if (!IsTrusted(sid) && sid != CreatorOwner) return false; // CREATOR OWNER: only trusted accounts can create children
        }
        return true;
    }

    static bool IsTrusted(SecurityIdentifier? sid) => sid is not null && (sid == Administrators || sid == LocalSystem || sid == TrustedInstaller);

    static DirectorySecurity Secure()
    {
        var s = new DirectorySecurity();
        s.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        s.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
        s.AddAccessRule(new FileSystemAccessRule(LocalSystem, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
        s.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, all, PropagationFlags.None, AccessControlType.Allow));
        return s;
    }
}
