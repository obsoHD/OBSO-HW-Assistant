using System.Diagnostics;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Tests;

public sealed class ThemeStoreTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "obso-store-" + Guid.NewGuid().ToString("N"));

    public ThemeStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            // Remove junctions first so the delete never follows them.
            foreach (var d in Directory.GetDirectories(_root, "*", SearchOption.AllDirectories))
                if (new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint)) Directory.Delete(d);
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { /* temp cleanup is best effort */ }
    }

    /// <summary>Makes a directory junction (no admin rights needed). Returns false if it can't on this machine.</summary>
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

    [Fact]
    public void Writes_the_file_and_leaves_no_temp_files()
    {
        var folder = Path.Combine(_root, "themes");
        ThemeStore.Write(folder, _root, "a-theme.json", "one");
        ThemeStore.Write(folder, _root, "a-theme.json", "two"); // overwrite
        Assert.Equal("two", File.ReadAllText(Path.Combine(folder, "a-theme.json")));
        Assert.Equal(["a-theme.json"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("../x.json")]
    [InlineData("sub/x.json")]
    [InlineData("sub\\x.json")]
    public void Rejects_file_names_that_leave_the_folder(string name) =>
        Assert.Throws<ThemeException>(() => ThemeStore.Write(Path.Combine(_root, "themes"), _root, name, "x"));

    [Fact]
    public void Rejects_a_folder_outside_the_allowed_root() =>
        Assert.Throws<ThemeException>(() => ThemeStore.Write(Path.Combine(_root, "..", "elsewhere"), _root, "x.json", "x"));

    [Fact]
    public void Refuses_a_themes_folder_that_is_a_junction()
    {
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        var link = Path.Combine(_root, "themes");
        if (!TryJunction(link, outside)) return; // can't make a junction here: nothing to test
        Assert.Throws<ThemeException>(() => ThemeStore.Write(link, _root, "x.json", "x"));
        Assert.Empty(Directory.GetFiles(outside));
    }

    [Fact]
    public void Says_so_when_the_root_itself_is_a_junction()
    {
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        var link = Path.Combine(_root, "appdata");
        if (!TryJunction(link, outside)) return;
        var ex = Assert.Throws<ThemeException>(() => ThemeStore.Write(Path.Combine(link, "themes"), link, "x.json", "x"));
        Assert.Contains("AppData folder is a link", ex.Message);
    }

    [Fact]
    public void Empty_root_is_a_clear_error() =>
        Assert.Throws<ThemeException>(() => ThemeStore.Write(Path.Combine(_root, "themes"), "", "x.json", "x"));

    [Fact]
    public void Refuses_a_parent_folder_that_is_a_junction()
    {
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        var link = Path.Combine(_root, "app");
        if (!TryJunction(link, outside)) return;
        Assert.Throws<ThemeException>(() => ThemeStore.Write(Path.Combine(link, "themes"), _root, "x.json", "x"));
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Fact]
    public void Never_writes_through_an_existing_temp_name()
    {
        // CreateNew: a pre-existing file can't be opened and overwritten, so the write fails rather than following it.
        var folder = Path.Combine(_root, "themes");
        Directory.CreateDirectory(folder);
        var existing = Path.Combine(folder, "keep.tmp");
        File.WriteAllText(existing, "original");
        using (var fs = new FileStream(existing, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<IOException>(() => new FileStream(existing, FileMode.CreateNew, FileAccess.Write));
        Assert.Equal("original", File.ReadAllText(existing));
        ThemeStore.Write(folder, _root, "x.json", "x");
        Assert.Equal("original", File.ReadAllText(existing));
    }
}
