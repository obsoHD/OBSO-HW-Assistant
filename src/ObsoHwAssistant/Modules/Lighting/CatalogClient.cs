using System.IO;
using System.Net;
using System.Net.Http;
using Obso.HwAssistant.Sdk.Lighting;

namespace ObsoHwAssistant.Modules.Lighting;

/// <summary>
/// Talks to the community theme catalog. Everything it fetches is untrusted bytes until
/// <see cref="ThemeCatalog"/> has parsed the index or verified a theme against its SHA-256.
/// </summary>
public static class CatalogClient
{
    /// <summary>
    /// The catalog lives at one fixed https address. It is deliberately a constant, not a setting, and
    /// nothing we download (index entries, theme files, redirects) can change it: index entries may only
    /// name <c>themes/&lt;id&gt;.json</c> relative to this address, and redirects are refused. That way
    /// the worst a bad index can do is list a theme that fails its hash check; it can't send us to
    /// another server. Only changes merged into this repository's main branch are ever served.
    /// </summary>
    public const string BaseUrl = "https://raw.githubusercontent.com/obsoHD/OBSO-HW-Assistant/main/catalog/";

    public const int MaxIndexBytes = ThemeCatalog.MaxIndexBytes;
    public const int MaxThemeBytes = ThemeFile.MaxBytes;

    static readonly HttpClient Http = Create();

    static HttpClient Create()
    {
        var handler = new HttpClientHandler
        {
            UseCookies = false,            // no cookies sent or stored
            AllowAutoRedirect = false,     // a redirect could only lead somewhere we didn't choose
            UseDefaultCredentials = false,
            AutomaticDecompression = DecompressionMethods.None, // so the byte limit counts real bytes
        };
        var http = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(10) };
        var version = typeof(CatalogClient).Assembly.GetName().Version?.ToString(3) ?? "0";
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"OBSO-HW-Assistant/{version}"); // nothing about the user or the PC
        return http;
    }

    /// <summary>Downloads and validates the index.</summary>
    public static async Task<IReadOnlyList<CatalogEntry>> GetIndexAsync(CancellationToken ct = default) =>
        ThemeCatalog.Parse(await GetBytesAsync("index.json", MaxIndexBytes, ct));

    /// <summary>Downloads one theme file and checks it against its index entry. Returns the verified bytes and the parsed theme.</summary>
    public static async Task<(byte[] Data, LightingTheme Theme)> GetThemeAsync(CatalogEntry entry, CancellationToken ct = default)
    {
        // entry.File was validated to be exactly themes/<id>.json; check again where the URL is built.
        if (entry.File != ThemeCatalog.FilePathFor(entry.Id)) throw new CatalogException("This theme did not match the catalog and was not saved.");
        var data = await GetBytesAsync(entry.File, MaxThemeBytes, ct);
        return (data, ThemeCatalog.Verify(entry, data));
    }

    static async Task<byte[]> GetBytesAsync(string relative, int max, CancellationToken callerCt)
    {
        var uri = new Uri(new Uri(BaseUrl), relative);
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.AbsoluteUri.StartsWith(BaseUrl, StringComparison.Ordinal))
            throw new CatalogException("The catalog address was rejected.");
        // One overall deadline for connecting, headers and the whole body, so a server that trickles
        // bytes can't hold the window open; the caller's token (window closed) still cancels at once.
        // (Not unit-tested: the client uses one static HttpClient. The timeout branch below is the
        // one that distinguishes "our deadline fired" from "the caller cancelled".)
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = cts.Token;
        try
        {
            using var resp = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.StatusCode != HttpStatusCode.OK) throw new CatalogException($"The catalog server answered HTTP {(int)resp.StatusCode}.");
            if (resp.Content.Headers.ContentLength > max) throw new CatalogException("The catalog sent a file that is too large.");
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[max + 1];
            int total = 0, n;
            while (total < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(total), ct)) > 0) total += n;
            if (total > max) throw new CatalogException("The catalog sent a file that is too large.");
            return buffer[..total];
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            throw new CatalogException("Couldn't reach the theme catalog. Check your internet connection and try again.");
        }
        catch (OperationCanceledException) when (!callerCt.IsCancellationRequested)
        {
            throw new CatalogException("The theme catalog took too long to answer. Try again in a moment.");
        }
    }
}
