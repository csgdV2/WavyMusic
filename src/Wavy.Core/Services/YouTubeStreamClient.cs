using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Wavy.Core.Models;

namespace Wavy.Core.Services;

public sealed class YouTubeStreamClient
{
    private const string Endpoint = "https://www.youtube.com/youtubei/v1/player?prettyPrint=false";

    public const int HeaderBytes = 16 * 1024;

    private static readonly ClientProfile[] Profiles =
    {
        new("ANDROID", "20.10.38", 3,
            "com.google.android.youtube/20.10.38 (Linux; U; Android 11; en_US) gzip",
            "\"deviceMake\":\"Google\",\"deviceModel\":\"Pixel 6\",\"osName\":\"Android\",\"osVersion\":\"11\",\"androidSdkVersion\":30"),
        new("IOS", "20.10.4", 5,
            "com.google.ios.youtube/20.10.4 (iPhone16,2; U; CPU iOS 18_3_2 like Mac OS X; en_US)",
            "\"deviceMake\":\"Apple\",\"deviceModel\":\"iPhone16,2\",\"osName\":\"iPhone\",\"osVersion\":\"18.3.2.22D82\""),
        new("ANDROID_VR", "1.60.19", 28,
            "com.google.android.apps.youtube.vr.oculus/1.60.19 (Linux; U; Android 12; en_US)",
            "\"deviceMake\":\"Oculus\",\"deviceModel\":\"Quest 3\",\"osName\":\"Android\",\"osVersion\":\"12\",\"androidSdkVersion\":32"),
    };

    private static readonly HttpClient Http = CreateClient();

    public async Task<string?> ResolveAudioUrlAsync(string videoId, CancellationToken ct = default, AudioQuality quality = AudioQuality.Best) =>
        (await ResolveAudioAsync(videoId, ct, quality).ConfigureAwait(false))?.Url;

    // Asks every client profile at the same time and keeps the first one whose URL really serves
    // audio, instead of waiting for each profile to fail in turn. The verification request also
    // returns the file header, which is reused for the DASH manifest, saving another round trip.
    public async Task<ResolvedAudio?> ResolveAudioAsync(string videoId, CancellationToken ct = default, AudioQuality quality = AudioQuality.Best)
    {
        if (string.IsNullOrWhiteSpace(videoId))
            return null;

        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = Profiles.Select(profile => TryProfileAsync(profile, videoId, quality, race.Token)).ToList();
        try
        {
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(finished);
                ct.ThrowIfCancellationRequested();
                if (finished.IsCompletedSuccessfully && finished.Result is { } result)
                    return result;
            }
        }
        finally
        {
            race.Cancel();
        }

        return null;
    }

    private static async Task<ResolvedAudio?> TryProfileAsync(ClientProfile profile, string videoId, AudioQuality quality, CancellationToken ct)
    {
        try
        {
            var picked = await RequestAudioUrlAsync(profile, videoId, ct, quality).ConfigureAwait(false);
            if (picked is null)
                return null;

            var probe = await ProbeAudioAsync(picked.Value.Url, ct).ConfigureAwait(false);
            return probe is null
                ? null
                : new ResolvedAudio(picked.Value.Url, probe.Value.Header, probe.Value.TotalBytes, picked.Value.LoudnessDb);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<(string Url, double? LoudnessDb)?> RequestAudioUrlAsync(ClientProfile profile, string videoId, CancellationToken ct, AudioQuality quality)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(BuildRequestJson(profile, videoId), Encoding.UTF8),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        request.Headers.TryAddWithoutValidation("User-Agent", profile.UserAgent);
        if (profile.Id > 0)
            request.Headers.TryAddWithoutValidation("X-YouTube-Client-Name", profile.Id.ToString());
        request.Headers.TryAddWithoutValidation("X-YouTube-Client-Version", profile.Version);

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        return PickAudioUrl(doc.RootElement, quality) is { } url ? (url, ReadLoudness(doc.RootElement)) : null;
    }

    private static double? ReadLoudness(JsonElement root) =>
        root.TryGetProperty("playerConfig", out var config)
        && config.TryGetProperty("audioConfig", out var audio)
        && audio.TryGetProperty("loudnessDb", out var loudness)
        && loudness.ValueKind == JsonValueKind.Number
        && loudness.TryGetDouble(out var value)
        && double.IsFinite(value)
            ? value
            : null;

    private static string BuildRequestJson(ClientProfile profile, string videoId)
    {

        var id = JsonEncodedText.Encode(videoId).ToString();
        return $"{{\"videoId\":\"{id}\",\"context\":{{\"client\":{{" +
               $"\"clientName\":\"{profile.Name}\",\"clientVersion\":\"{profile.Version}\"," +
               $"{profile.ExtraContextJson},\"hl\":\"en\",\"gl\":\"US\"}}}}," +
               "\"contentCheckOk\":true,\"racyCheckOk\":true}";
    }

    private static string? PickAudioUrl(JsonElement root, AudioQuality quality)
    {
        if (root.TryGetProperty("playabilityStatus", out var playability)
            && GetString(playability, "status") is { } status
            && !string.Equals(status, "OK", StringComparison.Ordinal))
        {
            return null;
        }

        if (!root.TryGetProperty("streamingData", out var streaming))
            return null;

        return PickByBitrate(streaming, "adaptiveFormats", "audio/mp4", quality)
            ?? PickByBitrate(streaming, "formats", "video/mp4", quality);
    }

    private static string? PickByBitrate(JsonElement streaming, string arrayName, string mimePrefix, AudioQuality quality)
    {
        if (!streaming.TryGetProperty(arrayName, out var formats) || formats.ValueKind != JsonValueKind.Array)
            return null;

        string? best = null;
        var bestScore = double.NegativeInfinity;
        foreach (var format in formats.EnumerateArray())
        {
            if (GetString(format, "mimeType") is not { } mime
                || !mime.StartsWith(mimePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (mimePrefix == "video/mp4" && !mime.Contains("mp4a", StringComparison.Ordinal))
                continue;

            if (GetString(format, "url") is not { Length: > 0 } url)
                continue;

            var bitrate = format.TryGetProperty("bitrate", out var br) && br.ValueKind == JsonValueKind.Number
                ? br.GetInt64()
                : 0;
            var score = quality switch { AudioQuality.DataSaver => -bitrate, AudioQuality.Balanced => -Math.Abs(bitrate - 128_000), _ => bitrate };
            if (score > bestScore)
            {
                bestScore = score;
                best = url;
            }
        }

        return best;
    }

    /// <summary>Checks that a stream URL serves the whole file; returns its first bytes and length.</summary>
    public static async Task<(byte[] Header, long? TotalBytes)?> ProbeAsync(string url, CancellationToken ct)
    {
        try { return await ProbeAudioAsync(url, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    private static async Task<(byte[] Header, long? TotalBytes)?> ProbeAudioAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(0, HeaderBytes - 1);

        using var response = await Http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode
            || response.Content.Headers.ContentType?.MediaType is not { } media
            || !(media.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
                 || media.StartsWith("video/", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        // Only a partial response is read whole; a server that ignores Range would send the file.
        if (response.StatusCode != HttpStatusCode.PartialContent)
            return null;

        var header = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (header.Length < 12
            || header[4] != (byte)'f' || header[5] != (byte)'t'
            || header[6] != (byte)'y' || header[7] != (byte)'p')
        {
            return null;
        }

        var total = response.Content.Headers.ContentRange?.Length;
        if (total is > HeaderBytes && !await ServesTailAsync(url, total.Value, ct).ConfigureAwait(false))
            return null;
        return (header, total);
    }

    // Some clients get URLs that only serve the first megabyte without a PO token. Checking the
    // last bytes catches those straight away instead of stalling a minute into the song.
    private static async Task<bool> ServesTailAsync(string url, long total, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(Math.Max(0, total - 1024), total - 1);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        return response.StatusCode == HttpStatusCode.PartialContent;
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static HttpClient CreateClient()
    {
        var handler = Ipv4Http.CreateHandler();

        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        client.DefaultRequestHeaders.Add("Origin", "https://www.youtube.com");
        return client;
    }

    public sealed record ResolvedAudio(string Url, byte[] Header, long? TotalBytes, double? LoudnessDb);

    private sealed record ClientProfile(string Name, string Version, int Id, string UserAgent, string ExtraContextJson);
}
