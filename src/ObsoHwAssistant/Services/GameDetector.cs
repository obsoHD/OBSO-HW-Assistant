using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ObsoHwAssistant.Services;

/// <param name="Name">Display name (Steam/Epic name, or the exe name).</param>
/// <param name="SteamAppId">Steam app id, when known.</param>
/// <param name="Exe">Process name without ".exe" and without a path, e.g. "eldenring".</param>
public sealed record GameInfo(string Name, int? SteamAppId, string? Exe = null)
{
    /// <summary>Steam's store header art, usable directly as a Discord image URL.</summary>
    public string? ArtworkUrl => SteamAppId is { } id ? $"https://cdn.cloudflare.steamstatic.com/steam/apps/{id}/header.jpg" : null;
}

/// <summary>
/// A "game" is any running program installed under a Steam or Epic library folder, or whose exe
/// name is in the user's extra list. Each process is classified once and cached by id, so a scan is ~10 ms.
/// </summary>
public sealed class GameDetector
{
    /// <summary>Install folder (with trailing \) → game. Steam names/app ids come from appmanifest_*.acf.</summary>
    public IReadOnlyDictionary<string, GameInfo> Installs { get; private set; } = new Dictionary<string, GameInfo>();
    public IReadOnlyList<string> Roots { get; private set; } = [];
    readonly Dictionary<int, GameInfo?> _pidCache = new();

    // Things that live in game folders but aren't games
    static readonly string[] IgnorePathParts = [@"\wallpaper_engine\", @"\Steamworks Shared\", @"\SteamVR\", @"\Steam Controller Configs\"];
    static readonly HashSet<string> IgnoreExe = new(StringComparer.OrdinalIgnoreCase)
        { "UnityCrashHandler64", "UnityCrashHandler32", "CrashReportClient", "EpicWebHelper", "steamwebhelper" };

    /// <summary>
    /// Steam's and Epic's manifests can be changed by programs running as the user: read-only, size-capped,
    /// and only used to name game folders.
    /// </summary>
    static string ReadSmall(string path)
    {
        const long MaxBytes = 1024 * 1024;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > MaxBytes) throw new IOException($"{Path.GetFileName(path)} is too large.");
        using var r = new StreamReader(fs);
        return r.ReadToEnd();
    }

    public void RefreshRoots()
    {
        var installs = new Dictionary<string, GameInfo>(StringComparer.OrdinalIgnoreCase);
        var roots = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")?.GetValue("SteamPath") is string steam)
            {
                steam = steam.Replace('/', '\\');
                var libs = new List<string> { steam };
                var vdf = Path.Combine(steam, @"steamapps\libraryfolders.vdf");
                if (File.Exists(vdf))
                    foreach (Match m in Regex.Matches(ReadSmall(vdf), "\"path\"\\s+\"([^\"]+)\""))
                        libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
                foreach (var lib in libs.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var steamapps = Path.Combine(lib, "steamapps");
                    var common = Path.Combine(steamapps, "common");
                    if (!Directory.Exists(common)) continue;
                    roots.Add(Path.GetFullPath(common).TrimEnd('\\') + '\\');
                    foreach (var acf in Directory.EnumerateFiles(steamapps, "appmanifest_*.acf"))
                    {
                        try
                        {
                            var text = ReadSmall(acf);
                            string? Field(string key) => Regex.Match(text, $"\"{key}\"\\s+\"([^\"]*)\"") is { Success: true } m ? m.Groups[1].Value : null;
                            if (Field("installdir") is { Length: > 0 } dir && Field("name") is { Length: > 0 } name)
                                installs[Path.Combine(Path.GetFullPath(common), dir).TrimEnd('\\') + '\\'] =
                                    new GameInfo(name, int.TryParse(Field("appid"), out var id) ? id : null);
                        }
                        catch { }
                    }
                }
            }
        }
        catch { }
        try
        {
            var manifests = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Epic\EpicGamesLauncher\Data\Manifests");
            if (Directory.Exists(manifests))
                foreach (var item in Directory.EnumerateFiles(manifests, "*.item"))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(ReadSmall(item));
                        var r = doc.RootElement;
                        if (r.TryGetProperty("InstallLocation", out var loc) && loc.GetString() is { } dir && Directory.Exists(dir))
                        {
                            var key = dir.TrimEnd('\\') + '\\';
                            roots.Add(key);
                            var name = r.TryGetProperty("DisplayName", out var dn) && dn.GetString() is { Length: > 0 } n ? n : Path.GetFileName(dir.TrimEnd('\\'));
                            installs[key] = new GameInfo(name, null);
                        }
                    }
                    catch { }
                }
        }
        catch { }
        Installs = installs;
        Roots = roots.ToList();
        _pidCache.Clear();
    }

    /// <summary>The first running game, or null. Each process is classified once and cached by PID.</summary>
    public GameInfo? FindRunningGame(IEnumerable<string> extraExe, IEnumerable<string> ignoreExe)
    {
        var extra = new HashSet<string>(extraExe.Select(Normalize), StringComparer.OrdinalIgnoreCase);
        var ignore = new HashSet<string>(ignoreExe.Select(Normalize), StringComparer.OrdinalIgnoreCase);
        var alive = new HashSet<int>();
        GameInfo? found = null;

        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                alive.Add(p.Id);
                if (found != null) continue;
                var name = p.ProcessName;
                if (extra.Contains(name)) { found = new GameInfo(name, null, name); continue; }
                if (ignore.Contains(name) || IgnoreExe.Contains(name)) continue;
                if (!_pidCache.TryGetValue(p.Id, out var game))
                    _pidCache[p.Id] = game = Classify(ImagePath(p.Id)) is { } g ? g with { Exe = name } : null;
                found = game;
            }
        }
        foreach (var dead in _pidCache.Keys.Where(k => !alive.Contains(k)).ToList()) _pidCache.Remove(dead);
        return found;
    }

    GameInfo? Classify(string? path)
    {
        if (path == null || IgnorePathParts.Any(part => path.Contains(part, StringComparison.OrdinalIgnoreCase))) return null;
        // Longest matching install folder wins (a game folder is more specific than a library root)
        GameInfo? best = null; int bestLen = 0;
        foreach (var (dir, info) in Installs)
            if (dir.Length > bestLen && path.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) { best = info; bestLen = dir.Length; }
        if (best != null) return best;
        // Installed without a manifest we could read: name it after its folder under the library root
        foreach (var root in Roots)
            if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return new GameInfo(path[root.Length..].Split('\\')[0], null);
        return null;
    }
    static string Normalize(string exe) => exe.Trim().EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe.Trim()[..^4] : exe.Trim();

    static string? ImagePath(int pid)
    {
        var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
}
