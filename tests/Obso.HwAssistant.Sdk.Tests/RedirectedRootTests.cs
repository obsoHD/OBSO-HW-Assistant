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

    /// <summary>The real probe, with the folder's security and the protected folders replaceable.</summary>
    sealed class FakeProbe(Func<DirectorySecurity>? security = null, string[]? protectedFolders = null) : IRootTrustProbe
    {
        public SecurityIdentifier CurrentUser => WindowsRootTrustProbe.Instance.CurrentUser;
        public IReadOnlyList<string> ProtectedFolders => protectedFolders ?? WindowsRootTrustProbe.Instance.ProtectedFolders;
        public DirectorySecurity ReadSecurity(SafeFileHandle folder, string displayPath) =>
            security?.Invoke() ?? WindowsRootTrustProbe.Instance.ReadSecurity(folder, displayPath);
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
    public void An_allowed_root_that_is_not_redirected_works_and_is_pinned_to_where_it_is()
    {
        var root = Path.Combine(_base, "plain");
        Directory.CreateDirectory(root);
        RedirectedRoots.Allow(root, new FakeProbe(() => throw new InvalidOperationException("not asked when not redirected")));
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
}
