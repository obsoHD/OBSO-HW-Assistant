using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Obso.HwAssistant.Sdk.IO;

namespace Obso.HwAssistant.Sdk.Tests;

public sealed class SafeFileTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "obso-safe-" + Guid.NewGuid().ToString("N"));
    readonly string _outside;

    public SafeFileTests()
    {
        Directory.CreateDirectory(_root);
        _outside = _root + "-outside";
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        foreach (var dir in new[] { _root, _outside })
        {
            try
            {
                // Remove links first so the delete never follows them.
                foreach (var d in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories))
                    if (new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint)) Directory.Delete(d);
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* temp cleanup is best effort */ }
        }
    }

    // ---- helpers: each returns false where the OS won't make the link, and the test then has nothing to check ----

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

    static bool TryFileSymlink(string link, string target)
    {
        try { File.CreateSymbolicLink(link, target); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } // needs Developer Mode or admin
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateHardLinkW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CreateHardLinkW(string newName, string existing, IntPtr security);

    static bool TryHardLink(string link, string existing)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { return CreateHardLinkW(link, existing, IntPtr.Zero); }
        catch (Exception) { return false; }
    }

    static string[] Entries(string dir) => Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).Order().ToArray()!;

    // ---- writes ----

    [Fact]
    public void Writes_creates_folders_overwrites_and_leaves_no_temp_files()
    {
        var path = Path.Combine(_root, "app", "sub", "settings.json");
        SafeFile.WriteAllTextAtomic(_root, path, "one");
        SafeFile.WriteAllTextAtomic(_root, path, "two");
        Assert.Equal("two", File.ReadAllText(path));
        Assert.Equal(["settings.json"], Entries(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public void A_failing_write_leaves_the_old_file_intact_and_no_temp_file()
    {
        var path = Path.Combine(_root, "settings.json");
        SafeFile.WriteAllTextAtomic(_root, path, "original");
        var ex = Assert.Throws<InvalidOperationException>(() => SafeFile.WriteAtomic(_root, path, s =>
        {
            s.Write("half of the new conte"u8);
            throw new InvalidOperationException("boom");
        }));
        Assert.Equal("boom", ex.Message);
        Assert.Equal("original", File.ReadAllText(path));
        Assert.Equal(["settings.json"], Entries(_root));
    }

    [Fact]
    public void Refuses_paths_outside_the_root()
    {
        var ex = Assert.Throws<SafeFileException>(() => SafeFile.WriteAllTextAtomic(_root, Path.Combine(_root, "..", "x.json"), "x"));
        Assert.Equal(SafeFileProblem.OutsideRoot, ex.Problem);
        Assert.Equal(SafeFileProblem.OutsideRoot, Assert.Throws<SafeFileException>(() => SafeFile.WriteAllTextAtomic(_root, _root, "x")).Problem);
        Assert.Equal(SafeFileProblem.OutsideRoot, Assert.Throws<SafeFileException>(() => SafeFile.WriteAllTextAtomic("", Path.Combine(_root, "x"), "x")).Problem);
    }

    [Fact]
    public void Refuses_to_write_through_a_junction_below_the_root()
    {
        var link = Path.Combine(_root, "app");
        if (!TryJunction(link, _outside)) return;
        var ex = Assert.Throws<SafeFileException>(() => SafeFile.WriteAllTextAtomic(_root, Path.Combine(link, "settings.json"), "x"));
        Assert.Equal(SafeFileProblem.FolderIsLink, ex.Problem);
        Assert.Empty(Directory.GetFileSystemEntries(_outside));
    }

    [Fact]
    public void Refuses_to_create_folders_through_a_junction()
    {
        var link = Path.Combine(_root, "app");
        if (!TryJunction(link, _outside)) return;
        Assert.Throws<SafeFileException>(() => SafeFile.CreateDirectory(_root, Path.Combine(link, "themes")));
        Assert.Empty(Directory.GetFileSystemEntries(_outside));
    }

    [Fact]
    public void Refuses_a_root_that_is_a_junction_or_sits_below_one()
    {
        var link = Path.Combine(_root, "appdata");
        if (!TryJunction(link, _outside)) return;
        Assert.Equal(SafeFileProblem.RootIsLink,
            Assert.Throws<SafeFileException>(() => SafeFile.WriteAllTextAtomic(link, Path.Combine(link, "app", "x.json"), "x")).Problem);
        Directory.CreateDirectory(Path.Combine(_outside, "roaming"));
        var below = Path.Combine(link, "roaming");
        Assert.Equal(SafeFileProblem.RootIsLink,
            Assert.Throws<SafeFileException>(() => SafeFile.WriteAllTextAtomic(below, Path.Combine(below, "x.json"), "x")).Problem);
        Assert.Empty(Directory.GetFiles(_outside, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Refuses_to_replace_a_hard_linked_file()
    {
        var other = Path.Combine(_outside, "protected.txt");
        File.WriteAllText(other, "keep me");
        var path = Path.Combine(_root, "settings.json");
        if (!TryHardLink(path, other)) return;
        var ex = Assert.Throws<SafeFileException>(() => SafeFile.WriteAllTextAtomic(_root, path, "attacker-chosen"));
        Assert.Equal(SafeFileProblem.HardLinked, ex.Problem);
        Assert.Equal("keep me", File.ReadAllText(other));
        Assert.Equal(SafeFileProblem.HardLinked, Assert.Throws<SafeFileException>(() => SafeFile.ReadAllTextLimited(_root, path, 1024)).Problem);
    }

    [Fact]
    public void Refuses_to_replace_or_read_a_symlinked_file()
    {
        var other = Path.Combine(_outside, "protected.txt");
        File.WriteAllText(other, "keep me");
        var path = Path.Combine(_root, "settings.json");
        if (!TryFileSymlink(path, other)) return;
        Assert.Equal(SafeFileProblem.FileIsLink, Assert.Throws<SafeFileException>(() => SafeFile.WriteAllTextAtomic(_root, path, "x")).Problem);
        Assert.Equal(SafeFileProblem.FileIsLink, Assert.Throws<SafeFileException>(() => SafeFile.ReadAllTextLimited(_root, path, 1024)).Problem);
        Assert.True(SafeFile.Delete(_root, path)); // removes the link itself
        Assert.Equal("keep me", File.ReadAllText(other));
    }

    // ---- reads ----

    [Fact]
    public void Reads_text_and_returns_null_when_missing()
    {
        var path = Path.Combine(_root, "app", "a.json");
        Assert.Null(SafeFile.ReadAllTextLimited(_root, path, 1024));
        SafeFile.WriteAllTextAtomic(_root, path, "héllo");
        Assert.Equal("héllo", SafeFile.ReadAllTextLimited(_root, path, 1024));
    }

    [Fact]
    public void Refuses_files_over_the_size_limit()
    {
        var path = Path.Combine(_root, "big.json");
        File.WriteAllBytes(path, new byte[2048]);
        Assert.Equal(2048, SafeFile.ReadAllBytesLimited(_root, path, 2048)!.Length);
        Assert.Equal(SafeFileProblem.TooLarge, Assert.Throws<SafeFileException>(() => SafeFile.ReadAllBytesLimited(_root, path, 2047)).Problem);
    }

    [Fact]
    public void Refuses_to_read_through_a_junction()
    {
        File.WriteAllText(Path.Combine(_outside, "settings.json"), "secret");
        var link = Path.Combine(_root, "app");
        if (!TryJunction(link, _outside)) return;
        Assert.Equal(SafeFileProblem.FolderIsLink,
            Assert.Throws<SafeFileException>(() => SafeFile.ReadAllTextLimited(_root, Path.Combine(link, "settings.json"), 1024)).Problem);
    }

    // ---- set aside / delete ----

    [Fact]
    public void Move_aside_never_replaces_an_existing_file()
    {
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, "first");
        var a = SafeFile.MoveAside(_root, path, "corrupt")!;
        File.WriteAllText(path, "second");
        var b = SafeFile.MoveAside(_root, path, "corrupt")!;
        Assert.NotEqual(a, b);
        Assert.Equal("first", File.ReadAllText(a));
        Assert.Equal("second", File.ReadAllText(b));
        Assert.False(File.Exists(path));
        Assert.Null(SafeFile.MoveAside(_root, path, "corrupt"));
    }

    [Fact]
    public void Refuses_to_delete_through_a_junction()
    {
        var victim = Path.Combine(_outside, "x.json");
        File.WriteAllText(victim, "keep me");
        var link = Path.Combine(_root, "themes");
        if (!TryJunction(link, _outside)) return;
        Assert.Throws<SafeFileException>(() => SafeFile.Delete(_root, Path.Combine(link, "x.json")));
        Assert.True(File.Exists(victim));
    }

    // ---- untrusted JSON ----

    sealed class Sample
    {
        public string Name { get; set; } = "";
        public List<int> Values { get; set; } = [];
    }

    static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true, MaxDepth = 8 };

    [Fact]
    public void Json_loads_a_valid_file()
    {
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, """{ "name": "x", "values": [1, 2] }""");
        var s = SafeJsonFile.Load<Sample>(_root, path, 1024, Options);
        Assert.Equal("x", s!.Name);
        Assert.Equal([1, 2], s.Values);
        Assert.Equal(["settings.json"], Entries(_root));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("""{ "values": "not a list" }""")]
    [InlineData("""{ "name": [[[[[[[[[[[[1]]]]]]]]]]]] }""")] // deeper than MaxDepth
    public void Json_renames_an_unusable_file_aside_and_keeps_its_content(string content)
    {
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, content);
        string? movedTo = null;
        Assert.Null(SafeJsonFile.Load<Sample>(_root, path, 1024, Options, (p, _) => movedTo = p));
        Assert.False(File.Exists(path));
        Assert.NotNull(movedTo);
        Assert.StartsWith("settings.json.corrupt-", Path.GetFileName(movedTo));
        Assert.Equal(content, File.ReadAllText(movedTo));
    }

    [Fact]
    public void Json_sets_aside_an_oversized_file()
    {
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, "{ \"name\": \"" + new string('a', 4096) + "\" }");
        Assert.Null(SafeJsonFile.Load<Sample>(_root, path, 1024, Options));
        Assert.False(File.Exists(path));
        Assert.Single(Directory.GetFiles(_root, "settings.json.corrupt-*"));
    }

    [Fact]
    public void Json_returns_null_without_a_file()
    {
        Assert.Null(SafeJsonFile.Load<Sample>(_root, Path.Combine(_root, "missing", "settings.json"), 1024, Options));
        Assert.Empty(Entries(_root));
    }

    [Fact]
    public void Json_leaves_a_file_it_cant_open_alone()
    {
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, """{ "name": "x" }""");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => SafeJsonFile.Load<Sample>(_root, path, 1024, Options));
        // Not set aside or replaced: the caller knows the load failed and must not save defaults over it
        Assert.Equal(["settings.json"], Entries(_root));
        Assert.Equal("x", SafeJsonFile.Load<Sample>(_root, path, 1024, Options)!.Name);
    }

    // ---- untrusted files outside a root ----

    [Fact]
    public void Untrusted_text_is_read_up_to_the_limit_only()
    {
        var path = Path.Combine(_outside, "manifest.acf");
        File.WriteAllText(path, new string('a', 100));
        Assert.Equal(100, SafeFile.ReadUntrustedText(path, 100).Length);
        Assert.Equal(SafeFileProblem.TooLarge, Assert.Throws<SafeFileException>(() => SafeFile.ReadUntrustedText(path, 99)).Problem);
    }

    [Fact]
    public void Untrusted_text_is_not_read_through_a_link()
    {
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "secret");
        var link = Path.Combine(_root, "manifest.acf");
        if (!TryFileSymlink(link, Path.Combine(_outside, "secret.txt"))) return;
        Assert.Equal(SafeFileProblem.FileIsLink, Assert.Throws<SafeFileException>(() => SafeFile.ReadUntrustedText(link, 1024)).Problem);
    }

    // ---- a held folder turned into a junction in place (the attack handle-relative access exists for) ----

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, uint code, byte[] input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    /// <summary>Turns an existing, empty folder into a junction in place, the way an attacker would (FSCTL_SET_REPARSE_POINT on an open handle).</summary>
    static bool TrySetMountPoint(string dir, string target)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var sub = System.Text.Encoding.Unicode.GetBytes(@"\??\" + target);
        var print = System.Text.Encoding.Unicode.GetBytes(target);
        var dataLength = 8 + sub.Length + 2 + print.Length + 2;
        var buffer = new byte[8 + dataLength];
        BitConverter.GetBytes(0xA0000003u).CopyTo(buffer, 0);              // IO_REPARSE_TAG_MOUNT_POINT
        BitConverter.GetBytes((ushort)dataLength).CopyTo(buffer, 4);
        BitConverter.GetBytes((ushort)0).CopyTo(buffer, 8);                  // SubstituteNameOffset
        BitConverter.GetBytes((ushort)sub.Length).CopyTo(buffer, 10);        // SubstituteNameLength
        BitConverter.GetBytes((ushort)(sub.Length + 2)).CopyTo(buffer, 12);  // PrintNameOffset
        BitConverter.GetBytes((ushort)print.Length).CopyTo(buffer, 14);      // PrintNameLength
        sub.CopyTo(buffer, 16);
        print.CopyTo(buffer, 16 + sub.Length + 2);
        return ReparseControl(dir, 0x000900A4 /* FSCTL_SET_REPARSE_POINT */, buffer);
    }

    static bool TryRemoveMountPoint(string dir)
    {
        var buffer = new byte[8];
        BitConverter.GetBytes(0xA0000003u).CopyTo(buffer, 0);
        return ReparseControl(dir, 0x000900AC /* FSCTL_DELETE_REPARSE_POINT */, buffer);
    }

    static bool ReparseControl(string dir, uint code, byte[] buffer)
    {
        const uint GenericWrite = 0x40000000, ShareAll = 7, OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
        using var h = CreateFileW(dir, GenericWrite, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        return !h.IsInvalid && DeviceIoControl(h, code, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    [Fact]
    public void A_held_folder_turned_into_a_junction_mid_write_redirects_nothing()
    {
        if (!OperatingSystem.IsWindows()) return;
        var app = Path.Combine(_root, "app");
        SafeFile.CreateDirectory(_root, app);
        var attacked = false;
        Exception? error = null;
        SafeFile.FoldersHeldHook = folder =>
        {
            // The folder is held (and empty) at this point: make it a mount point to the outside folder
            if (string.Equals(folder, app, StringComparison.OrdinalIgnoreCase)) attacked = TrySetMountPoint(app, _outside);
        };
        try { SafeFile.WriteAllTextAtomic(_root, Path.Combine(app, "settings.json"), "x"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { error = e; }
        finally
        {
            SafeFile.FoldersHeldHook = null;
            if (attacked) TryRemoveMountPoint(app);
        }
        if (!attacked) return; // the OS wouldn't let us stage the attack: nothing to check

        Assert.Empty(Directory.GetFileSystemEntries(_outside)); // nothing went through the junction
        // Written into the real folder (or refused); no temp file left behind
        if (error is null) Assert.Equal("x", File.ReadAllText(Path.Combine(app, "settings.json")));
        Assert.DoesNotContain(Directory.GetFileSystemEntries(app), e => e.EndsWith(".tmp", StringComparison.Ordinal));
    }

    [Fact]
    public void Staged_junction_attack_does_redirect_path_based_writes()
    {
        // Control for the test above: the staged attack really redirects anything that goes by path.
        if (!OperatingSystem.IsWindows()) return;
        var app = Path.Combine(_root, "app");
        Directory.CreateDirectory(app);
        if (!TrySetMountPoint(app, _outside)) return;
        try
        {
            File.WriteAllText(Path.Combine(app, "probe.txt"), "x");
            Assert.True(File.Exists(Path.Combine(_outside, "probe.txt")));
        }
        finally { TryRemoveMountPoint(app); }
    }

    // ---- admin-only folder ----

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void Admin_only_folder_sets_aside_one_it_cant_trust()
    {
        if (!OperatingSystem.IsWindows()) return;
        var planted = Path.Combine(_root, "machine");
        Directory.CreateDirectory(planted);
        File.WriteAllText(Path.Combine(planted, "fan-control.active"), "planted");
        using var me = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator))
        {
            // Elevated: the inherited ACL lets the user change it, so it's set aside and made again admin-only
            var made = AdminOnlyFolder.Ensure(_root, "machine");
            Assert.True(AdminOnlyFolder.IsAdminOnly(new DirectoryInfo(made).GetAccessControl()));
            Assert.Empty(Directory.GetFileSystemEntries(made));
        }
        else
        {
            // Not elevated: set aside, but no admin-only folder can be made in its place
            Assert.Equal(SafeFileProblem.NotAdminOnly, Assert.Throws<SafeFileException>(() => AdminOnlyFolder.Ensure(_root, "machine")).Problem);
        }
        var aside = Assert.Single(Directory.GetDirectories(_root, "machine.untrusted-*"));
        Assert.Equal("planted", File.ReadAllText(Path.Combine(aside, "fan-control.active"))); // kept, not deleted
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void Admin_only_folder_sets_aside_a_junction_without_following_it()
    {
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_outside, "keep.txt"), "keep me");
        if (!TryJunction(Path.Combine(_root, "machine"), _outside)) return;
        try { AdminOnlyFolder.Ensure(_root, "machine"); }
        catch (SafeFileException e) { Assert.Equal(SafeFileProblem.NotAdminOnly, e.Problem); } // not elevated
        var aside = Assert.Single(Directory.GetDirectories(_root, "machine.untrusted-*"));
        Assert.True(new DirectoryInfo(aside).Attributes.HasFlag(FileAttributes.ReparsePoint)); // the link itself was moved
        Assert.Equal(["keep.txt"], Entries(_outside));
    }
}
