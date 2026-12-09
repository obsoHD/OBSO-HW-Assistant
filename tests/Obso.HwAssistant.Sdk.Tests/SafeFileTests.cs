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

    // ---- admin-only folder ----

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void Admin_only_folder_is_never_adopted_from_another_owner()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var me = WindowsIdentity.GetCurrent();
        var elevated = new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator);
        if (elevated)
        {
            // Elevated: a fresh folder gets the admin-only ACL
            var made = AdminOnlyFolder.Ensure(_root, "machine");
            Assert.True(AdminOnlyFolder.IsAdminOnly(new DirectoryInfo(made).GetAccessControl()));
            return;
        }
        // Not elevated: a folder this (non-admin) account made, like one planted in ProgramData, is refused
        Directory.CreateDirectory(Path.Combine(_root, "machine"));
        var ex = Assert.Throws<SafeFileException>(() => AdminOnlyFolder.Ensure(_root, "machine"));
        Assert.Equal(SafeFileProblem.NotAdminOnly, ex.Problem);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void Admin_only_folder_refuses_a_junction()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!TryJunction(Path.Combine(_root, "machine"), _outside)) return;
        Assert.Throws<SafeFileException>(() => AdminOnlyFolder.Ensure(_root, "machine"));
    }
}
