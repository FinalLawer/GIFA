using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Xml;

namespace Gifa.Overlays;

internal readonly record struct DanmakuItem(double Time, string Text, uint Rgb);

internal sealed class DanmakuSource : IDisposable
{
    private const int MaxBytes = 4 * 1024 * 1024;
    private const int MaxItems = 20_000;
    private const double MaxTime = 365 * 24 * 60 * 60;
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.CultureInvariant);
    private readonly HttpClient client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        Credentials = null,
        PreAuthenticate = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        MaxResponseHeadersLength = 16,
        MaxResponseDrainSize = 0,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal async Task<DanmakuItem[]> LoadAsync(long cid, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cid);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.bilibili.com/x/v1/dm/list.so?oid={cid.ToString(CultureInfo.InvariantCulture)}");
        request.Headers.Accept.ParseAdd("application/xml, text/xml, */*");
        request.Headers.UserAgent.ParseAdd("GIFA-CSharp/1.0");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxBytes)
            throw new InvalidDataException("Danmaku response is too large.");

        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + read > MaxBytes)
                throw new InvalidDataException("Danmaku response is too large.");
            buffer.Write(chunk, 0, read);
        }
        buffer.Position = 0;
        return await Task.Run(() => Parse(buffer, token), token).ConfigureAwait(false);
    }

    internal static DanmakuItem[] Parse(Stream stream, CancellationToken token = default)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxBytes,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        });
        if (reader.MoveToContent() != XmlNodeType.Element || reader.Name != "i" || reader.NamespaceURI.Length != 0)
            throw new XmlException("Unexpected danmaku response.");

        var items = new List<DanmakuItem>();
        for (var advance = true; advance ? reader.Read() : !reader.EOF;)
        {
            advance = true;
            token.ThrowIfCancellationRequested();
            if (reader.Depth > 16)
                throw new XmlException("Danmaku response is too deeply nested.");
            if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1 || reader.Name != "d" ||
                reader.NamespaceURI.Length != 0 || reader.IsEmptyElement ||
                !TryReadFields(reader.GetAttribute("p"), out var time, out var rgb)) continue;

            var raw = reader.ReadElementContentAsString();
            advance = false;
            var text = Whitespace.Replace(raw[..Math.Min(raw.Length, 600)], " ").Trim();
            if (text.Length > 100)
                text = text[..(char.IsHighSurrogate(text[99]) ? 99 : 100)].TrimEnd();
            if (text.Length == 0) continue;
            items.Add(new DanmakuItem(time, text, rgb));
            if (items.Count == MaxItems) break;
        }
        return items.OrderBy(item => item.Time).ToArray();
    }

    private static bool TryReadFields(string? attributes, out double time, out uint rgb)
    {
        time = 0;
        rgb = 0xffffff;
        if (attributes is not { Length: > 0 and <= 256 }) return false;
        var source = attributes.AsSpan();
        Span<Range> fields = stackalloc Range[5];
        if (source.Split(fields, ',') < 4 || source[fields[1]] is not [>= '1' and <= '6'] ||
            !double.TryParse(source[fields[0]], NumberStyles.Float, CultureInfo.InvariantCulture, out time) ||
            !double.IsFinite(time) || time < 0 || time > MaxTime) return false;
        if (uint.TryParse(source[fields[3]], NumberStyles.None, CultureInfo.InvariantCulture, out var color) && color <= 0xffffff)
            rgb = color;
        return true;
    }

    public void Dispose() => client.Dispose();
}
