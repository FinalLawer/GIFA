using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Gifa.Update;

const string feedUrl = "https://api.github.com/repos/FinalLawer/GIFA/releases?per_page=30&page=1";
const string cdnUrl = "https://release-assets.githubusercontent.com/mock/manifest?mock=1";
const string tag = "csharp-v0.10.0";
const string zipName = "GIFA-0.10.0-win-x64.zip";
const string manifestName = "GIFA-update.json";
var current = new Version(0, 3, 0);
var target = new Version(0, 10, 0);
var cancellation = CancellationToken.None;
using var signer = RSA.Create(2048);
string publicKey = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
using var buffer = new MemoryStream();
using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
using (var writer = new StreamWriter(zip.CreateEntry("README.txt").Open())) writer.Write("Offline mock archive");
byte[] archive = buffer.ToArray();
string sha256 = Convert.ToHexStringLower(SHA256.HashData(archive));
byte[] manifest = Sign("GIFA-CSharp");

object electron = Release("v99.0.0", [Asset("v99.0.0", "GIFA-99.0.0-win-x64.zip", 1), Asset("v99.0.0", "GIFA-update.json", 1)]);
object draft = Release("csharp-v91.0.0", [], draft: true);
object prerelease = Release("csharp-v92.0.0", [], prerelease: true);
object wrongTag = Release("csharp-v093.0.0", []);
object validZip = Asset(tag, zipName, archive.Length, $"sha256:{sha256}");
object good = Release(tag, [validZip, Asset(tag, manifestName, manifest.Length)]);
string fullFeed = JsonSerializer.Serialize(new[] { electron, draft, prerelease, wrongTag, Release("csharp-v0.9.0", []), good });
string electronFeed = JsonSerializer.Serialize(new[] { electron, draft, prerelease, wrongTag });

using (var noTrust = new ReleaseUpdates(new MockFeed(url => url == feedUrl ? Json(fullFeed) : Unexpected(url)), ""))
{
    Require(await noTrust.CheckAsync(current, cancellation) == new ReleaseCheck(ReleaseState.NoTrust, target), "Missing pin forbids manifest/asset requests");
Require(await noTrust.CheckAsync(target, cancellation, currentIsBeta: true) == new ReleaseCheck(ReleaseState.NoTrust, target),
    "A beta can update to the formal release with the same version");
Require((await noTrust.CheckAsync(new Version(0, 10, 1), cancellation, currentIsBeta: true)).State == ReleaseState.Current,
    "A beta cannot update to an older release");
    await Rejects(() => noTrust.DownloadAsync(current, new(target, zipName, archive.Length, sha256, new Uri(AssetUrl(tag, zipName))), cancellation), "Missing pin forbids a fabricated offer");
}
using (var onlyElectron = new ReleaseUpdates(new MockFeed(url => url == feedUrl ? Json(electronFeed) : Unexpected(url)), publicKey))
    Require((await onlyElectron.CheckAsync(current, cancellation)).State == ReleaseState.None, "Electron, draft, prerelease and malformed tags are ignored");
using (var unchanged = new ReleaseUpdates(new MockFeed(url => url == feedUrl ? Json(fullFeed) : Unexpected(url)), publicKey))
    Require((await unchanged.CheckAsync(target, cancellation)).State == ReleaseState.Current, "Same or older releases do not fetch assets");
using (var noArchive = new ReleaseUpdates(new MockFeed(url => url == feedUrl
    ? Json(JsonSerializer.Serialize(new[] { Release(tag, [Asset(tag, "GIFA-CSharp-0.10.0-win-x64.zip", 1)]) })) : Unexpected(url)), publicKey))
    Require((await noArchive.CheckAsync(current, cancellation)).State == ReleaseState.NoArchive, "An obsolete archive name cannot match the formal release");
using (var badLocation = new ReleaseUpdates(new MockFeed(url => url == feedUrl
    ? Json(JsonSerializer.Serialize(new[] { Release(tag, [Asset(tag, zipName, archive.Length, url: "https://example.invalid/file.zip")]) }))
    : Unexpected(url)), publicKey))
    await Rejects(() => badLocation.CheckAsync(current, cancellation), "Asset URL must match the official repository");

bool withdrawn = false;
bool corruptArchive = false;
var mock = new MockFeed(url => url switch
{
    feedUrl => Json(withdrawn ? electronFeed : fullFeed),
    cdnUrl => Bytes(manifest),
    _ when url == AssetUrl(tag, manifestName) => Redirect(cdnUrl),
    _ when url == AssetUrl(tag, zipName) => Bytes(corruptArchive ? archive.Select(value => (byte)(value ^ 1)).ToArray() : archive),
    _ => Unexpected(url)
});
using (var service = new ReleaseUpdates(mock, publicKey))
{
    var verified = await service.CheckAsync(current, cancellation);
    Require(verified.State == ReleaseState.Verified && verified.Offer is not null, "Separate public key verifies C# manifest and metadata");
    Require(mock.Requests.SequenceEqual(new[] { feedUrl, AssetUrl(tag, manifestName), cdnUrl }), "Check never downloads ZIP");
    var bytes = await service.DownloadAsync(current, verified.Offer!, cancellation);
    Require(bytes.SequenceEqual(archive), "Download verifies exact archive bytes");
    Require(mock.Requests.Skip(3).SequenceEqual(new[] { feedUrl, AssetUrl(tag, manifestName), cdnUrl, AssetUrl(tag, zipName) }), "Download checks latest and validates signature again");
    corruptArchive = true;
    await Rejects(() => service.DownloadAsync(current, verified.Offer!, cancellation), "Equal-length altered archive fails the signed SHA-256");
    withdrawn = true;
    int requests = mock.Requests.Count;
    await Rejects(() => service.DownloadAsync(current, verified.Offer!, cancellation), "Withdrawn release cannot be downloaded");
    Require(mock.Requests.Count == requests + 1, "Withdrawn release must not fetch manifest or ZIP");
}

byte[] forged = Sign("Old-Electron");
string forgedFeed = JsonSerializer.Serialize(new[] { Release(tag, [validZip, Asset(tag, manifestName, forged.Length)]) });
using (var wrongProduct = new ReleaseUpdates(new MockFeed(url => url == feedUrl ? Json(forgedFeed) :
    url == AssetUrl(tag, manifestName) ? Bytes(forged) : Unexpected(url)), publicKey))
    Require((await wrongProduct.CheckAsync(current, cancellation)).State == ReleaseState.Rejected, "Valid signature cannot bypass the product identity");

using (var unsafeRedirect = new ReleaseUpdates(new MockFeed(url => url == feedUrl ? Json(fullFeed) :
    url == AssetUrl(tag, manifestName) ? Redirect("https://release-assets.githubusercontent.com.example.invalid/mock") : Unexpected(url)), publicKey))
    await Rejects(() => unsafeRedirect.CheckAsync(current, cancellation), "Redirects to lookalike hosts are rejected");

Require(ReleaseUpdates.ReleasePage(target).AbsoluteUri == $"https://github.com/FinalLawer/GIFA/releases/tag/{tag}", "Manual link is the canonical C# tag");
Console.WriteLine("C# update offline tests passed.");

byte[] Sign(string product)
{
    byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, product, version = "0.10.0", name = zipName, size = archive.Length, sha256 });
    return JsonSerializer.SerializeToUtf8Bytes(new { payload, signature = signer.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1) });
}
static object Release(string tag, object[] assets, bool draft = false, bool prerelease = false) => new { tag_name = tag, draft, prerelease, assets };
static string AssetUrl(string tag, string name) => $"https://github.com/FinalLawer/GIFA/releases/download/{tag}/{name}";
static object Asset(string tag, string name, int size, string? digest = null, string? url = null) =>
    new { name, size, digest, state = "uploaded", browser_download_url = url ?? AssetUrl(tag, name) };
static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content) };
static HttpResponseMessage Bytes(byte[] content) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
static HttpResponseMessage Redirect(string url)
{
    var response = new HttpResponseMessage(HttpStatusCode.Redirect);
    response.Headers.Location = new Uri(url);
    return response;
}
static HttpResponseMessage Unexpected(string url) => throw new InvalidOperationException($"Unexpected request: {url}");
static void Require(bool condition, string why)
{
    if (!condition) throw new InvalidOperationException(why);
}
static async Task Rejects(Func<Task> action, string why)
{
    try { await action(); }
    catch (UpdateFailure) { return; }
    throw new InvalidOperationException(why);
}

internal sealed class MockFeed(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
{
    internal List<string> Requests { get; } = [];
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string url = request.RequestUri!.AbsoluteUri;
        Requests.Add(url);
        return Task.FromResult(respond(url));
    }
}
