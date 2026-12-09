using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Obso.HwAssistant.Sdk.IO;

/// <summary>
/// A folder for machine-wide state that the elevated app writes, such as the fan-control marker:
/// <c>%ProgramData%\ObsoHwAssistant</c> with an explicit, non-inherited ACL (Administrators and SYSTEM
/// full control, Users read). Any user can create folders in ProgramData, so an existing folder is used
/// only if it is owned by Administrators, SYSTEM or TrustedInstaller and is not a link; if only its ACL is
/// wrong, the ACL is replaced. A folder someone else created is refused, never adopted.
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

    /// <summary>
    /// Creates <c>parent\name</c> admin-only, or checks (and if needed re-secures) an existing one, and
    /// returns its full path. <paramref name="parent"/> must be a trusted, admin-controlled folder such as
    /// ProgramData. Throws <see cref="SafeFileException"/> if the folder can't be trusted.
    /// </summary>
    public static string Ensure(string parent, string name)
    {
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..")
            throw new ArgumentException("Invalid folder name.", nameof(name));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        var path = Path.Combine(root, name);

        using (FolderGuard.Open(root, root, create: false)
               ?? throw new SafeFileException(SafeFileProblem.OutsideRoot, $"{root} doesn't exist."))
        {
            if (!Directory.Exists(path) && !File.Exists(path))
            {
                try { new DirectoryInfo(path).Create(Secure()); }
                catch (IOException) when (Directory.Exists(path)) { /* someone was quicker: checked below */ }
            }
        }

        // Held (no links, can't be renamed or replaced) while its owner and ACL are checked
        using var guard = FolderGuard.Open(root, path, create: false)
            ?? throw new DirectoryNotFoundException($"{path} disappeared while it was being created.");
        var info = new DirectoryInfo(path);
        var security = info.GetAccessControl();
        var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (!IsTrusted(owner))
            throw new SafeFileException(SafeFileProblem.NotAdminOnly,
                $"{path} was created by another account ({owner?.Value ?? "unknown owner"}), so OBSO HW Assistant won't use it. An administrator can delete that folder; the app then creates it again.");
        if (!IsAdminOnly(security))
        {
            info.SetAccessControl(Secure());
            if (!IsAdminOnly(info.GetAccessControl()))
                throw new SafeFileException(SafeFileProblem.NotAdminOnly, $"{path} can be changed by non-administrators and couldn't be fixed.");
        }
        return path;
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
