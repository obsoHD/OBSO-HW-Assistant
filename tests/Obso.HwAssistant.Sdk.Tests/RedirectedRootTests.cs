using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Obso.HwAssistant.Sdk.IO;

namespace Obso.HwAssistant.Sdk.Tests;

/// <summary>
/// A root allowed to be redirected (%APPDATA% behind a junction, a moved C:\Users, a subst drive): accepted
/// only if it really is a folder the user owns and can write to, outside system folders, and pinned for the
/// process. The owner/ACL and the protected-folder list come from an injectable probe, so the refusals can be
/// tested without admin rights.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RedirectedRootTests : IDisposable
{
    readonly string _base = Path.Combine(Path.GetTempPath(), "obso-redirect-" + Guid.NewGuid().ToString("N"));
    readonly string _link, _real, _other;

    public RedirectedRootTests()
    {
        _link = Path.Combine(_base, "appdata");
        _real = Path.Combine(_base, "real");
        _other = Path.Combine(_base, "other");
        Directory.CreateDirectory(_real);
        Directory.CreateDirectory(_other);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_link)) Directory.Delete(_link); // the link itself, never its target
            Directory.Delete(_base, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* temp cleanup is best effort */ }
    }

    static bool TryJunction(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "/c", "mklink", "/J", link, target } };
            using var p = Process.Start(psi)!;
            p.WaitForExit(10000);
            return Directory.Exists(link) && new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception) { return false; }
    }

    static SecurityIdentifier Me
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.User!;
        }
    }

    /// <summary>Whether the test process created <paramref name="dir"/> as its own (not so when the tests run elevated).</summary>
    static bool OwnedByMe(string dir) =>
        new DirectoryInfo(dir).GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && owner == Me;

    /// <summary>
    /// The real probe with the folder's security, the protected folders, the profile folder and the drive
    /// check replaceable. The profile is "none" unless given, so the owner/ACL rule is what gets tested.
    /// </summary>
    sealed class FakeProbe(Func<DirectorySecurity>? security = null, string[]? protectedFolders = null,
        string? profile = null, bool fixedDrive = true, string? sddl = null) : IRootTrustProbe
    {
        public SecurityIdentifier CurrentUser => WindowsRootTrustProbe.Instance.CurrentUser;
        public IReadOnlyList<string> ProtectedFolders => protectedFolders ?? WindowsRootTrustProbe.Instance.ProtectedFolders;
        public string? ProfileFolder => profile;
        public bool IsLocalFixedDrive(string path) => fixedDrive;
        public RawSecurityDescriptor ReadSecurity(SafeFileHandle folder, string displayPath) =>
            sddl is not null ? new RawSecurityDescriptor(sddl)
            : security is not null ? new RawSecurityDescriptor(security().GetSecurityDescriptorBinaryForm(), 0)
            : WindowsRootTrustProbe.Instance.ReadSecurity(folder, displayPath);
    }

    static DirectorySecurity Security(SecurityIdentifier owner, SecurityIdentifier? writer)
    {
        var s = new DirectorySecurity();
        s.SetOwner(owner);
        s.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, AccessControlType.Allow));
        if (writer is not null) s.AddAccessRule(new FileSystemAccessRule(writer, FileSystemRights.FullControl, AccessControlType.Allow));
        return s;
    }

    static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    static string Settings(string root) => Path.Combine(root, "ObsoHwAssistant", "settings.json");

    [Fact]
    public void A_junctioned_root_is_still_refused_unless_it_was_allowed()
    {
        if (!TryJunction(_link, _real)) return;
        Assert.Equal(SafeFileProblem.RootIsLink,
            Assert.Throws<SafeFileException>(() => SafeFile.WriteAllTextAtomic(_link, Settings(_link), "x")).Problem);
        Assert.Empty(Directory.GetFileSystemEntries(_real));
    }

    [Fact]
    public void A_junctioned_root_to_a_user_owned_folder_is_accepted_and_writes_land_there()
    {
        if (!OperatingSystem.IsWindows() || !OwnedByMe(_real) || !TryJunction(_link, _real)) return;
        SafeFile.AllowRedirectedRoot(_link);

        SafeFile.WriteAllTextAtomic(_link, Settings(_link), "saved");

        Assert.Equal("saved", File.ReadAllText(Settings(_real)));
        Assert.Equal("saved", SafeFile.ReadAllTextLimited(_link, Settings(_link), 1024));
        Assert.NotNull(SafeFile.MoveAside(_link, Settings(_link), "unread"));
        Assert.Single(Directory.GetFiles(Path.Combine(_real, "ObsoHwAssistant")));
    }

    [Fact]
    public void A_junctioned_root_to_an_administrators_folder_is_refused_and_stays_refused()
    {
        if (!TryJunction(_link, _real)) return;
        RedirectedRoots.Allow(_link, new FakeProbe(() => Security(Administrators, Administrators)));

        var ex = Assert.Throws<SafeFileException>(() => SafeFile.WriteAllTextAtomic(_link, Settings(_link), "x"));
        Assert.Equal(SafeFileProblem.RootUntrusted, ex.Problem);
        Assert.Equal(_real, ex.ActualPath, ignoreCase: true);
        Assert.Contains(_real, ex.Message, StringComparison.OrdinalIgnoreCase);
        // Pinned: refused again without asking again, reads too
        Assert.Equal(SafeFileProblem.RootUntrusted,
            Assert.Throws<SafeFileException>(() => SafeFile.ReadAllTextLimited(_link, Settings(_link), 1024)).Problem);
        Assert.Empty(Directory.GetFileSystemEntries(_real));
    }

    [Fact]
    public void A_junctioned_root_to_someone_elses_folder_or_one_the_user_cant_write_is_refused()
    {
        if (!TryJunction(_link, _real)) return;
        var someoneElse = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        RedirectedRoots.Allow(_link, new FakeProbe(() => Security(someoneElse, someoneElse)));
        Assert.Equal(SafeFileProblem.RootUntrusted,
            Assert.Throws<SafeFileException>(() => SafeFile.WriteAllTextAtomic(_link, Settings(_link), "x")).Problem);

        var second = Path.Combine(_base, "appdata2");
        if (!TryJunction(second, _real)) return;
        try
        {
            RedirectedRoots.Allow(second, new FakeProbe(() => Security(Me, writer: null))); // owned, but no write grant
            Assert.Equal(SafeFileProblem.RootUntrusted,
                Assert.Throws<SafeFileException>(() => SafeFile.WriteAllTextAtomic(second, Settings(second), "x")).Problem);
        }
        finally { Directory.Delete(second); }
        Assert.Empty(Directory.GetFileSystemEntries(_real));
    }

    [Fact]
    public void A_junctioned_root_into_a_system_folder_is_refused_even_if_the_user_owns_it()
    {
        if (!TryJunction(_link, _real)) return;
        RedirectedRoots.Allow(_link, new FakeProbe(() => Security(Me, Me), protectedFolders: [_base]));
        var ex = Assert.Throws<SafeFileException>(() => SafeFile.WriteAllTextAtomic(_link, Settings(_link), "x"));
        Assert.Equal(SafeFileProblem.RootUntrusted, ex.Problem);
        Assert.Empty(Directory.GetFileSystemEntries(_real));
    }

    [Fact]
    public void A_swap_after_acceptance_is_refused()
    {
        if (!TryJunction(_link, _real)) return;
        RedirectedRoots.Allow(_link, new FakeProbe(() => Security(Me, Me))); // both targets look user-owned
        SafeFile.WriteAllTextAtomic(_link, Settings(_link), "first");
        Assert.Equal("first", File.ReadAllText(Settings(_real)));

        // Another program running as the user points the link somewhere else
        Directory.Delete(_link);
        if (!TryJunction(_link, _other)) return;

        var ex = Assert.Throws<SafeFileException>(() => SafeFile.WriteAllTextAtomic(_link, Settings(_link), "second"));
        Assert.Equal(SafeFileProblem.RootIsLink, ex.Problem);
        Assert.Equal(_other, ex.ActualPath, ignoreCase: true);
        Assert.Empty(Directory.GetFileSystemEntries(_other));
        Assert.Equal("first", File.ReadAllText(Settings(_real)));
    }

    [Fact]
    public void An_allowed_root_in_the_profile_works_and_is_pinned_to_where_it_is()
    {
        var root = Path.Combine(_base, "plain");
        Directory.CreateDirectory(root);
        RedirectedRoots.Allow(root, new FakeProbe(() => throw new InvalidOperationException("not asked inside the profile"), profile: _base));
        SafeFile.WriteAllTextAtomic(root, Settings(root), "x");
        Assert.Equal("x", File.ReadAllText(Settings(root)));

        // Replaced by a junction later: refused
        Directory.Delete(root, recursive: true);
        if (!TryJunction(root, _other)) return;
        try
        {
            Assert.Equal(SafeFileProblem.RootIsLink,
                Assert.Throws<SafeFileException>(() => SafeFile.WriteAllTextAtomic(root, Settings(root), "y")).Problem);
            Assert.Empty(Directory.GetFileSystemEntries(_other));
        }
        finally { Directory.Delete(root); }
    }

    [Fact]
    public void An_unredirected_root_outside_the_profile_owned_by_administrators_is_refused()
    {
        var root = Path.Combine(_base, "plain");
        Directory.CreateDirectory(root);
        RedirectedRoots.Allow(root, new FakeProbe(() => Security(Administrators, Administrators), profile: _real));
        Assert.Equal(SafeFileProblem.RootUntrusted,
            Assert.Throws<SafeFileException>(() => SafeFile.WriteAllTextAtomic(root, Settings(root), "x")).Problem);
        Assert.Empty(Directory.GetFileSystemEntries(root));
    }

    // ---- the rule itself, without a real folder (the probe supplies everything RootTrust reads) ----

    static readonly SafeFileHandle NoHandle = new(IntPtr.Zero, ownsHandle: false);
    const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    static string? Why(FakeProbe probe, string root, string? actual = null) => RootTrust.WhyUntrusted(probe, root, actual ?? root, NoHandle);

    static string Mine(string dacl, string label = "") => $"O:{Me.Value}D:P{dacl}" + (label.Length > 0 ? $"S:{label}" : "");

    [Fact]
    public void Network_and_device_paths_and_non_fixed_drives_are_refused()
    {
        var anything = new FakeProbe(sddl: Mine($"(A;;FA;;;{Me.Value})"), profile: @"C:\Users\me");
        Assert.NotNull(Why(anything, @"\\127.0.0.1\C$\Windows\System32"));
        Assert.NotNull(Why(anything, @"C:\Users\me\AppData\Roaming", @"\\server\share\Roaming")); // a mapped drive resolves to UNC
        Assert.NotNull(Why(anything, @"\\?\C:\Users\me\AppData\Roaming", @"C:\Users\me\AppData\Roaming"));
        Assert.NotNull(Why(anything, @"\\.\C:\Users\me\AppData\Roaming", @"C:\Users\me\AppData\Roaming"));
        Assert.NotNull(Why(new FakeProbe(sddl: Mine($"(A;;FA;;;{Me.Value})"), profile: @"E:\Users\me", fixedDrive: false), @"E:\Users\me\AppData\Roaming"));
    }

    [Fact]
    public void Inside_the_users_own_profile_is_accepted_whoever_owns_the_folder()
    {
        const string adminOwned = "O:BAD:P(A;;FA;;;BA)(A;;FA;;;SY)";
        Assert.Null(Why(new FakeProbe(sddl: adminOwned, profile: @"C:\Users\me"), @"C:\Users\me\AppData\Roaming"));
        Assert.Null(Why(new FakeProbe(sddl: adminOwned, profile: @"C:\Users\me"), @"C:\Users\me"));
        // A moved C:\Users: the profile's real location is what counts
        Assert.Null(Why(new FakeProbe(sddl: adminOwned, profile: @"D:\Users\me"), @"C:\Users\me\AppData\Roaming", @"D:\Users\me\AppData\Roaming"));
        // ... but not a sibling that merely starts with the same name
        Assert.NotNull(Why(new FakeProbe(sddl: adminOwned, profile: @"C:\Users\me"), @"C:\Users\me2\AppData\Roaming"));
    }

    [Fact]
    public void An_unredirected_root_outside_the_profile_still_needs_the_owner_and_write_check()
    {
        // %APPDATA% set in HKCU to C:\ or to another user's Roaming, no link involved
        Assert.NotNull(Why(new FakeProbe(sddl: $"O:{TrustedInstallerSid}D:P(A;;FA;;;{TrustedInstallerSid})(A;;0x1301bf;;;AU)", profile: @"C:\Users\me"), @"C:\"));
        Assert.NotNull(Why(new FakeProbe(sddl: "O:S-1-5-21-1-2-3-1001D:P(A;;FA;;;S-1-5-21-1-2-3-1001)", profile: @"C:\Users\me"), @"C:\Users\other\AppData\Roaming"));
        // A folder of the user's own elsewhere is fine
        Assert.Null(Why(new FakeProbe(sddl: Mine($"(A;;FA;;;{Me.Value})"), profile: @"C:\Users\me"), @"D:\Data\Roaming"));
    }

    [Fact]
    public void System_folders_are_refused_before_the_profile_check()
    {
        var probe = new FakeProbe(sddl: Mine($"(A;;FA;;;{Me.Value})"), protectedFolders: [@"C:\Windows"], profile: @"C:\Windows\me");
        Assert.NotNull(Why(probe, @"C:\Windows\me\Roaming"));
    }

    [Fact]
    public void Deny_entries_owner_rights_and_high_labels_take_write_away()
    {
        static string? With(string sddl) => Why(new FakeProbe(sddl: sddl), @"D:\Data\Roaming");
        var me = Me.Value;
        Assert.Null(With(Mine($"(A;;FA;;;{me})")));
        Assert.Null(With(Mine("(A;;0x1301bf;;;AU)")));                                       // via Authenticated Users
        Assert.NotNull(With(Mine($"(A;;FR;;;{me})")));                                       // read only
        Assert.NotNull(With(Mine($"(A;;FA;;;{me})(D;;0x6;;;{me})")));                        // explicit deny for the user
        Assert.NotNull(With(Mine($"(A;;FA;;;{me})(D;;FW;;;WD)")));                           // deny for Everyone
        Assert.Null(With(Mine($"(A;;FA;;;{me})(D;OICIIO;FW;;;{me})")));                      // a deny only for children doesn't count
        Assert.Null(With(Mine($"(A;;FA;;;{me})(D;;FW;;;BA)")));                              // a deny for a group the user isn't in
        Assert.NotNull(With(Mine($"(A;;FA;;;{me})(A;;FR;;;OW)")));                           // OWNER RIGHTS limited to read
        Assert.Null(With(Mine("(A;;FA;;;OW)")));                                             // OWNER RIGHTS with write
        Assert.NotNull(With(Mine($"(A;;FA;;;{me})", "(ML;;NW;;;HI)")));                      // high integrity label
        Assert.NotNull(With(Mine($"(A;;FA;;;{me})", "(ML;;NW;;;SI)")));                      // system integrity label
        Assert.Null(With(Mine($"(A;;FA;;;{me})", "(ML;;NW;;;ME)")));                         // medium is what the user runs at
        Assert.Null(With(Mine($"(A;;FA;;;{me})", "(ML;;NW;;;LW)")));
    }

    [Fact]
    public void The_real_probe_finds_the_users_profile_on_a_fixed_drive()
    {
        var profile = WindowsRootTrustProbe.Instance.ProfileFolder;
        Assert.False(string.IsNullOrEmpty(profile));
        Assert.True(Directory.Exists(profile));
        Assert.True(WindowsRootTrustProbe.Instance.IsLocalFixedDrive(profile!));
        Assert.True(SafeFile.IsInside(Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)), profile!, allowEqual: false));
    }
}
