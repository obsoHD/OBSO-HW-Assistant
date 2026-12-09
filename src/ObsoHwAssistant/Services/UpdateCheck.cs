using System.Net;
using System.Net.Http;
using System.Text.Json;
using Obso.HwAssistant.Sdk;

namespace ObsoHwAssistant.Services;

public sealed class UpdateSettings
{
    /// <summary>Opt-in: ask GitHub once a day for the latest release's version number. Off by default.</summary>
    public bool CheckForUpdates { get; set; }
    public DateTime? LastCheckUtc { get; set; }
    /// <summary>Latest release version seen ("1.2.3"), so a known update is shown again after a restart.</summary>
    public string LatestVersion { get; set; } = "";
    /// <summary>The version a tray balloon was last shown for: each new version is announced once.</summary>
    public string NotifiedVersion { get; set; } = "";
}

/// <summary>
/// Opt-in update check. Only ever sends one GET to a fixed GitHub API address, with a plain
/// User-Agent and nothing else, reads at most 64 KiB, and only reads the version number from the
/// answer. It never downloads or runs anything: the user is pointed at the release page.
/// </summary>
public static class UpdateCheck
{
    public const string ApiUrl = "https://api.github.com/repos/obsoHD/OBSO-HW-Assistant/releases/latest";
    /// <summary>Opened in the browser when an update is found. A constant: nothing from the response is opened.</summary>
    public const string ReleasePageUrl = "https://github.com/obsoHD/OBSO-HW-Assistant/releases/latest";
    public const int MaxBytes = 64 * 1024;
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // No redirects at all (the API answers directly), no cookies, no proxy credentials, 10 s in all.
    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        Credentials = null,
        ConnectTimeout = Timeout,
    })
    {
        Timeout = Timeout,
        MaxResponseContentBufferSize = MaxBytes,
    };

    /// <summary>This build's version as major.minor.patch.</summary>
    public static Version Current { get; } = ReleaseVersion.Normalize(typeof(UpdateCheck).Assembly.GetName().Version ?? new Version(0, 0, 0));

    /// <summary>The latest release's version, or null if the answer had none. Throws on network and HTTP errors.</summary>
    public static async Task<Version?> FetchLatestAsync(CancellationToken cancel = default)
    {
        // One deadline for the whole exchange: HttpClient.Timeout stops at the headers when the body is
        // streamed (ResponseHeadersRead), so the body read needs its own.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        cts.CancelAfter(Timeout);
        var ct = cts.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, ApiUrl);
        request.Headers.UserAgent.ParseAdd($"OBSO-HW-Assistant/{Current.ToString(3)}");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null; // no release published yet
        if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException($"GitHub answered HTTP {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentLength > MaxBytes) throw new HttpRequestException("The answer was too large.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxBytes + 1];
        int total = 0, n;
        while (total < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(total), ct)) > 0) total += n;
        if (total > MaxBytes) throw new HttpRequestException("The answer was too large.");

        using var doc = JsonDocument.Parse(buffer.AsMemory(0, total));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) return null;
        if (root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True) return null;
        return root.TryGetProperty("tag_name", out var tag) && tag.ValueKind == JsonValueKind.String ? ParseTag(tag.GetString()) : null;
    }

    public static Version? ParseTag(string? tag) => ReleaseVersion.ParseTag(tag);
    public static bool IsNewer(Version latest, Version current) => ReleaseVersion.IsNewer(latest, current);
}
