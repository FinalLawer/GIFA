using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Gifa.Core;

public sealed record BiliPart(int Number, string Title, long Cid, int Seconds);

public sealed record BiliMetadata(string Id, string Title, string Owner, string Cover, IReadOnlyList<BiliPart> Parts)
{
    public long OwnerId { get; init; }
    public string? AvAlias { get; init; }
}

public sealed class BiliClient : IDisposable
{
    private const int MaxRedirectHops = 5;
    private const int MaxMetadataBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    private static readonly Uri BiliReferer = new("https://www.bilibili.com/");
    private readonly HttpClient _http;

    public BiliClient() : this(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        Credentials = null,
        PreAuthenticate = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        MaxResponseDrainSize = 0,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    }) { }

    internal BiliClient(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = MaxMetadataBytes
        };
    }

    public async Task<BiliVideo?> ResolveAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!BiliAddress.IsUsableInput(text))
            return null;

        using var timeout = CreateTimeout(cancellationToken);
        var remaining = MaxRedirectHops;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in BiliAddress.Links(text))
        {
            var target = link;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (BiliAddress.VideoFromLink(target) is { } video)
                    return video;
                if (remaining == 0 || !BiliAddress.IsShortHost(target.Host) || !visited.Add(target.AbsoluteUri))
                    break;

                remaining--;
                var next = await FollowRedirectAsync(target, timeout.Token, cancellationToken).ConfigureAwait(false);
                if (next is null)
                    break;
                target = next;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return BiliAddress.StandaloneVideo(text);
    }

    private async Task<Uri?> FollowRedirectAsync(Uri target, CancellationToken timeout, CancellationToken callerToken)
    {
        if (timeout.IsCancellationRequested)
            return null;
        try
        {
            using var request = CreateRequest(target, "text/html");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout)
                .ConfigureAwait(false);
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) ||
                !response.Headers.NonValidated.TryGetValues("Location", out var locations) || locations.Count != 1)
                return null;
            return BiliAddress.RedirectTarget(target, locations.ToString());
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested) { return null; }
        catch (HttpRequestException) { return null; }
        catch (IOException) { return null; }
    }

    public async Task<BiliMetadata?> ReadAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = BiliAddress.NormalizeId(id);
        if (normalized is null)
            return null;

        using var timeout = CreateTimeout(cancellationToken);
        var query = IsAv(normalized) ? $"aid={normalized[2..]}" : $"bvid={normalized}";
        try
        {
            using var request = CreateRequest(new Uri($"https://api.bilibili.com/x/web-interface/view?{query}"),
                "application/json");
            request.Headers.Referrer = BiliReferer;
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, new JsonDocumentOptions { MaxDepth = 32 }, timeout.Token)
                .ConfigureAwait(false);
            return ParseMetadata(json.RootElement, normalized);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (HttpRequestException) { return null; }
        catch (IOException) { return null; }
        catch (JsonException) { return null; }
    }

    internal static BiliMetadata? ParseMetadata(JsonElement root, string requestedId)
    {
        var code = Property(root, "code");
        var data = Property(root, "data");
        if (code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out var status) || status != 0 ||
            data.ValueKind != JsonValueKind.Object)
            return null;

        var reportedId = BiliAddress.NormalizeId(String(data, "bvid"));
        var bvid = reportedId?.StartsWith("BV", StringComparison.Ordinal) == true ? reportedId : null;
        var aid = Property(data, "aid");
        var av = aid.ValueKind switch
        {
            JsonValueKind.Number when aid.TryGetUInt64(out var number) && number > 0 =>
                $"av{number.ToString(CultureInfo.InvariantCulture)}",
            JsonValueKind.String => BiliAddress.NormalizeId($"av{aid.GetString()}"),
            _ => null
        };
        if (IsAv(requestedId) ? av is not null && av != requestedId : bvid is not null && bvid != requestedId)
            return null;
        if (IsAv(requestedId))
            av ??= requestedId;

        var pages = new List<BiliPart>();
        var source = Property(data, "pages");
        if (source.ValueKind == JsonValueKind.Array)
        {
            var seen = new HashSet<int>();
            foreach (var page in source.EnumerateArray())
            {
                var number = Integer(page, "page");
                var cid = Long(page, "cid");
                if (number is < 1 or > GuideQueue.MaxParts || cid <= 0 || !seen.Add(number))
                    continue;
                pages.Add(new(number, CoreValues.Text(String(page, "part"), 256), cid,
                    Math.Max(0, Integer(page, "duration"))));
            }
        }
        if (pages.Count == 0 && Integer(data, "videos") == 1 && Long(data, "cid") is > 0 and var firstCid)
            pages.Add(new(1, string.Empty, firstCid, Math.Max(0, Integer(data, "duration"))));
        pages.Sort((first, second) => first.Number.CompareTo(second.Number));

        return new(bvid ?? requestedId, CoreValues.Text(String(data, "title"), 256),
            CoreValues.Text(String(Property(data, "owner"), "name"), 128), BiliAddress.CoverUrl(String(data, "pic")),
            pages.AsReadOnly()) { AvAlias = av, OwnerId = Long(Property(data, "owner"), "mid") };
    }

    public void Dispose() => _http.Dispose();

    private static bool IsAv(string id) => id.StartsWith("av", StringComparison.Ordinal);

    private static CancellationTokenSource CreateTimeout(CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        return timeout;
    }

    private static HttpRequestMessage CreateRequest(Uri uri, string mediaType)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
        request.Headers.UserAgent.ParseAdd("GIFA/1.0");
        return request;
    }

    private static JsonElement Property(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var property) ? property : default;

    private static string? String(JsonElement root, string name) =>
        Property(root, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static int Integer(JsonElement root, string name) =>
        Property(root, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : 0;

    private static long Long(JsonElement root, string name) =>
        Property(root, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : 0;
}
