using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Gifa.Update;

internal enum ReleaseState { None, Current, NoArchive, NoTrust, NoManifest, Rejected, Verified }

internal sealed record VerifiedUpdate(Version Version, string Name, int Size, string Sha256, Uri Url);
internal sealed record ReleaseCheck(ReleaseState State, Version? Latest = null, VerifiedUpdate? Offer = null);
internal sealed class UpdateFailure(string message) : Exception(message);

internal sealed class ReleaseUpdates : IDisposable
{
    private const string Repo = "FinalLawer/GIFA";
    private const string WebRoot = "https://github.com/" + Repo + "/releases";
    private const string ApiRoot = "https://api.github.com/repos/" + Repo + "/releases";
    private const string Product = "GIFA-CSharp";
    private const string TagPrefix = "csharp-v";
    private const string AssetPrefix = "GIFA";
    private const string ManifestName = AssetPrefix + "-update.json";
    private const string PinnedPublicKey = "";
    private const int PageSize = 30, PageLimit = 5;
    private const int PageBytes = 2 * 1024 * 1024, ManifestBytes = 64 * 1024, ArchiveBytes = 64 * 1024 * 1024;
    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 24, AllowDuplicateProperties = false };

    private sealed record Asset(string Name, int Size, string? Digest, Uri Url);
    private readonly HttpClient http;
    private readonly string publicKey;

    internal ReleaseUpdates(HttpMessageHandler handler, string publicKey)
    {
        http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        this.publicKey = publicKey;
    }

    internal static ReleaseUpdates Create() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    }, PinnedPublicKey);

    internal bool HasTrustConfiguration => publicKey.Length != 0;
    internal static Uri ReleasePage(Version? version = null) => version is null
        ? new Uri(WebRoot + "?q=" + TagPrefix) : new Uri($"{WebRoot}/tag/{TagPrefix}{version}");

    internal static Version? ParseVersion(string? text) => text is { Length: >= 5 and <= 17 } &&
        Version.TryParse(text, out var version) && version.Build >= 0 && version.Revision < 0 &&
        version.Major <= ushort.MaxValue && version.Minor <= ushort.MaxValue && version.Build <= ushort.MaxValue &&
        version.ToString(3) == text ? version : null;

    internal async Task<ReleaseCheck> CheckAsync(Version current, CancellationToken cancellationToken, bool currentIsBeta = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var latest = await FindLatestAsync(timeout.Token).ConfigureAwait(false);
        if (latest is not { } release) return new(ReleaseState.None);
        if (release.Version < current || (release.Version == current && !currentIsBeta))
            return new(ReleaseState.Current, release.Version);

        string zipName = $"{AssetPrefix}-{release.Version}-win-x64.zip";
        var zip = FindAsset(release.Entry, release.Version, zipName, ArchiveBytes);
        if (zip is null) return new(ReleaseState.NoArchive, release.Version);
        using var trust = OpenTrust(publicKey);
        if (trust is null) return new(ReleaseState.NoTrust, release.Version);
        var manifest = FindAsset(release.Entry, release.Version, ManifestName, ManifestBytes);
        if (manifest is null) return new(ReleaseState.NoManifest, release.Version);

        using var response = await OpenAsync(manifest.Url, asset: true, timeout.Token).ConfigureAwait(false);
        byte[] envelope = await ReadMetadataAsync(response, manifest.Size, timeout.Token).ConfigureAwait(false);
        string? sha256 = envelope.Length == manifest.Size ? VerifyManifest(envelope, trust, release.Version, zip) : null;
        return sha256 is null ? new(ReleaseState.Rejected, release.Version)
            : new(ReleaseState.Verified, release.Version, new(release.Version, zip.Name, zip.Size, sha256, zip.Url));
    }

    internal async Task<byte[]> DownloadAsync(Version current, VerifiedUpdate offer, CancellationToken cancellationToken, bool currentIsBeta = false)
    {
        if (!HasTrustConfiguration) throw new UpdateFailure("此构建没有受信的更新公钥。");
        var check = await CheckAsync(current, cancellationToken, currentIsBeta).ConfigureAwait(false);
        if (check.Offer is not { } latest || latest != offer)
            throw new UpdateFailure("发行版本或签名已变更，请重新检查更新。");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        using var response = await OpenAsync(latest.Url, asset: true, timeout.Token).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is long length && length != latest.Size)
            throw new UpdateFailure("下载文件与签名清单的大小不符。");

        byte[] bytes = new byte[latest.Size];
        using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        try { await body.ReadExactlyAsync(bytes, timeout.Token).ConfigureAwait(false); }
        catch (EndOfStreamException) { throw new UpdateFailure("下载文件不完整。"); }
        if (await body.ReadAsync(new byte[1], timeout.Token).ConfigureAwait(false) != 0 ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(latest.Sha256)))
            throw new UpdateFailure("下载文件的大小或 SHA-256 校验失败。");
        cancellationToken.ThrowIfCancellationRequested();
        return bytes;
    }

    private async Task<(Version Version, JsonElement Entry)?> FindLatestAsync(CancellationToken cancellationToken)
    {
        (Version Version, JsonElement Entry)? latest = null;
        HashSet<Version> seen = [];
        for (int page = 1; page <= PageLimit; page++)
        {
            var uri = new Uri(FormattableString.Invariant($"{ApiRoot}?per_page={PageSize}&page={page}"));
            using var response = await OpenAsync(uri, asset: false, cancellationToken).ConfigureAwait(false);
            using var json = JsonDocument.Parse(await ReadMetadataAsync(response, PageBytes, cancellationToken).ConfigureAwait(false), JsonOptions);
            var entries = json.RootElement;
            if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() > PageSize)
                throw new UpdateFailure("GitHub 发行列表格式无效。");
            foreach (var entry in entries.EnumerateArray())
            {
                string? tag = ReadString(entry, "tag_name");
                if (tag is null || !tag.StartsWith(TagPrefix, StringComparison.Ordinal) ||
                    ParseVersion(tag[TagPrefix.Length..]) is not { } version ||
                    !HasFalse(entry, "prerelease") || !HasFalse(entry, "draft")) continue;
                if (!seen.Add(version)) throw new UpdateFailure("GitHub 返回了重复的发行标签，请重试。");
                if (latest is null || version > latest.Value.Version) latest = (version, entry.Clone());
            }
            if (entries.GetArrayLength() < PageSize) return latest;
        }
        throw new UpdateFailure("发行列表超过检查范围，请前往官方发布页。");
    }

    private static Asset? FindAsset(JsonElement entry, Version version, string name, int limit)
    {
        if (!entry.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new UpdateFailure("GitHub 发行资产列表格式无效。");
        string url = $"{WebRoot}/download/{TagPrefix}{version}/{name}";
        Asset? asset = null;
        foreach (var item in assets.EnumerateArray())
        {
            if (ReadString(item, "name") != name) continue;
            string? digest = ReadString(item, "digest");
            if (asset is not null || ReadString(item, "state") != "uploaded" || ReadString(item, "browser_download_url") != url ||
                !ReadInt(item, "size", out int size) || size < 1 || size > limit ||
                (item.TryGetProperty("digest", out var digestField) && digestField.ValueKind != JsonValueKind.Null &&
                    !(digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.Ordinal) && IsHash(digest[7..]))))
                throw new UpdateFailure("GitHub 返回的发行资产信息无效。");
            asset = new(name, size, digest, new Uri(url));
        }
        return asset;
    }

    private async Task<HttpResponseMessage> OpenAsync(Uri url, bool asset, CancellationToken cancellationToken)
    {
        for (int redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(Product);
            request.Headers.Accept.ParseAdd(asset ? "application/octet-stream" : "application/vnd.github+json");
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            if (!asset) request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                int code = (int)response.StatusCode;
                if (asset && code is 301 or 302 or 303 or 307 or 308)
                {
                    if (redirects >= 4 || response.Headers.Location is not { } target || !IsAssetRedirect(target))
                        throw new UpdateFailure("更新下载的重定向不受信任。");
                    url = target;
                    continue;
                }
                throw new UpdateFailure(code is 403 or 429 ? "GitHub 暂时限流，请稍后重试。" : $"GitHub 请求失败（HTTP {code}）。");
            }
        }
    }

    private static bool IsAssetRedirect(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        uri.IdnHost is "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com";

    private static async Task<byte[]> ReadMetadataAsync(HttpResponseMessage response, int limit, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > limit) throw new UpdateFailure("GitHub 返回的更新信息超过大小限制。");
        using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        byte[] buffer = new byte[8192];
        while (true)
        {
            int remaining = limit - (int)output.Length;
            int read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(remaining + 1, buffer.Length)), cancellationToken).ConfigureAwait(false);
            if (read == 0) return output.ToArray();
            if (read > remaining) throw new UpdateFailure("GitHub 返回的更新信息超过大小限制。");
            output.Write(buffer, 0, read);
        }
    }

    private static RSA? OpenTrust(string pin)
    {
        if (pin.Length == 0) return null;
        var rsa = RSA.Create();
        try
        {
            byte[] spki = CanonicalBase64(pin);
            rsa.ImportSubjectPublicKeyInfo(spki, out int consumed);
            if (consumed == spki.Length && rsa.KeySize is >= 2048 and <= 4096 && rsa.ExportParameters(false).Exponent is [1, 0, 1])
                return rsa;
        }
        catch (Exception error) when (error is CryptographicException or FormatException) { }
        rsa.Dispose();
        return null;
    }

    private static string? VerifyManifest(byte[] wire, RSA trust, Version version, Asset zip)
    {
        try
        {
            using var envelope = JsonDocument.Parse(wire, JsonOptions);
            var outer = envelope.RootElement;
            if (!HasFields(outer, "payload", "signature")) return null;
            byte[] payload = CanonicalBase64(ReadString(outer, "payload"));
            byte[] signature = CanonicalBase64(ReadString(outer, "signature"));
            if (signature.Length != trust.KeySize / 8 || !trust.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                return null;
            using var doc = JsonDocument.Parse(payload, JsonOptions);
            var signed = doc.RootElement;
            string? sha256 = ReadString(signed, "sha256");
            return HasFields(signed, "schema", "product", "version", "name", "size", "sha256") &&
                ReadInt(signed, "schema", out int schema) && schema == 1 && ReadString(signed, "product") == Product &&
                ReadString(signed, "version") == version.ToString(3) && ReadString(signed, "name") == zip.Name &&
                ReadInt(signed, "size", out int size) && size == zip.Size && IsHash(sha256) &&
                (zip.Digest is null || zip.Digest == $"sha256:{sha256}") ? sha256 : null;
        }
        catch (Exception error) when (error is JsonException or FormatException or CryptographicException) { return null; }
    }

    private static byte[] CanonicalBase64(string? text)
    {
        byte[] bytes = Convert.FromBase64String(text ?? "");
        return bytes.Length != 0 && Convert.ToBase64String(bytes) == text ? bytes : throw new FormatException();
    }

    private static bool IsHash(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigitLower);
    private static bool HasFields(JsonElement obj, params string[] fields) => obj.ValueKind == JsonValueKind.Object &&
        obj.EnumerateObject().Count() == fields.Length && fields.All(field => obj.TryGetProperty(field, out _));
    private static bool HasFalse(JsonElement obj, string field) => obj.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.False;
    private static string? ReadString(JsonElement obj, string field) => obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool ReadInt(JsonElement obj, string field, out int result)
    {
        result = 0;
        return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(field, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out result);
    }

    public void Dispose() => http.Dispose();
}
