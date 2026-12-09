using System.IO;
using System.Net.Http;
using Obso.HwAssistant.Sdk.IO;
using Obso.HwAssistant.Sdk.Lighting;
using ObsoHwAssistant.Services;

namespace ObsoHwAssistant.Modules.Lighting;

public sealed record ThemeEntry(LightingTheme Theme, bool BuiltIn);

/// <summary>
/// Built-in themes (embedded in the exe) plus the user's own in %APPDATA%\ObsoHwAssistant\themes.
/// Anything from outside goes through <see cref="ThemeFile.Parse(byte[])"/>, and is saved under a file
/// name derived from its validated id, so a theme can't write outside the themes folder.
/// </summary>
public sealed class ThemeLibrary
{
    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 3 })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    public static string Folder => Path.Combine(AppSettings.Folder, "themes");

    public List<ThemeEntry> Themes { get; } = [];
    /// <summary>User theme files that failed validation, with the reason.</summary>
    public List<string> Problems { get; } = [];

    public void Load()
    {
        Themes.Clear();
        Problems.Clear();
        var asm = typeof(ThemeLibrary).Assembly;
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.Contains(".themes.", StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal)).Order())
        {
            using var s = asm.GetManifestResourceStream(name)!;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            Themes.Add(new ThemeEntry(ThemeFile.Parse(ms.ToArray()), BuiltIn: true));
        }
        if (!Directory.Exists(Folder)) return;
        foreach (var file in Directory.EnumerateFiles(Folder, "*.json").Order())
        {
            try
            {
                // Untrusted: no links or hard links (the app is elevated), size-limited, then strictly parsed
                var bytes = SafeFile.ReadAllBytesLimited(AppSettings.Root, file, ThemeFile.MaxBytes);
                if (bytes is null) continue; // gone since the folder was listed
                var t = ThemeFile.Parse(bytes);
                if (Themes.Any(x => x.Theme.Id == t.Id)) throw new ThemeException($"Id '{t.Id}' is already used by another theme.");
                Themes.Add(new ThemeEntry(t, BuiltIn: false));
            }
            catch (Exception e) { Problems.Add($"{Path.GetFileName(file)}: {e.Message}"); }
        }
    }

    public ThemeEntry? Find(string? id) => Themes.FirstOrDefault(t => t.Theme.Id == id);

    /// <summary>Validates and installs a theme; returns it. Throws <see cref="ThemeException"/> with a user-facing reason.</summary>
    public LightingTheme Install(byte[] data)
    {
        var t = ThemeFile.Parse(data);
        if (Find(t.Id) is { BuiltIn: true })
            throw new ThemeException($"'{t.Id}' is a built-in theme id. Give the theme its own id.");
        // id is [a-z0-9-] only: no path traversal. ThemeStore also refuses links in the folder path
        // (the app runs elevated) and never opens an existing file. Re-serialised: unknown fields and comments are dropped.
        ThemeStore.Write(Folder, AppSettings.Root, t.Id + ".json", ThemeFile.Serialize(t));
        Load();
        return t;
    }

    public LightingTheme ImportFile(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > ThemeFile.MaxBytes) throw new ThemeException($"File is too large (limit {ThemeFile.MaxBytes / 1024} KB).");
        return Install(File.ReadAllBytes(path));
    }

    /// <summary>Downloads a theme over https, never reading more than the size limit.</summary>
    public async Task<LightingTheme> DownloadAsync(string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new ThemeException("Use an https:// link to a theme .json file.");
        using var resp = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new ThemeException("The link redirected away from https.");
        if (!resp.IsSuccessStatusCode) throw new ThemeException($"Download failed: HTTP {(int)resp.StatusCode}.");
        if (resp.Content.Headers.ContentLength > ThemeFile.MaxBytes) throw new ThemeException("That file is too large to be a theme.");

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[ThemeFile.MaxBytes + 1];
        int total = 0, n;
        while (total < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(total), ct)) > 0) total += n;
        if (total > ThemeFile.MaxBytes) throw new ThemeException("That file is too large to be a theme.");
        return Install(buffer[..total]);
    }

    public void Delete(string id)
    {
        if (Find(id) is not { BuiltIn: false } e) return;
        // No links in the folder path, so an elevated delete can't be redirected; a link file is removed itself
        SafeFile.Delete(AppSettings.Root, Path.Combine(Folder, e.Theme.Id + ".json"));
        Load();
    }
}
