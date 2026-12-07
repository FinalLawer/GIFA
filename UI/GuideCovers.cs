using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Gifa.Core;

namespace Gifa.UI;

internal static class GuideCovers
{
    private const int Limit = 2 * 1024 * 1024;
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(4)
    });
    private static readonly Dictionary<string, ImageSource> Cache = new(StringComparer.Ordinal);

    public static async Task<ImageSource?> ReadAsync(string address, CancellationToken cancellationToken)
    {
        if (BiliAddress.CoverUrl(address) != address || address.Length == 0) return null;
        if (Cache.TryGetValue(address, out var cached)) return cached;
        using var message = new HttpRequestMessage(HttpMethod.Get, address);
        message.Headers.UserAgent.ParseAdd("Mozilla/5.0");
        using var response = await Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > Limit) return null;
        await using var incoming = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        int length;
        while ((length = await incoming.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            if (memory.Length + length > Limit) return null;
            memory.Write(buffer, 0, length);
        }
        if (memory.Length < 12) return null;
        var image = await Task.Run(() => Decode(memory), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (image is null) return null;
        if (Cache.Count >= 32) Cache.Remove(Cache.Keys.First());
        Cache[address] = image;
        return image;
    }

    private static BitmapImage? Decode(MemoryStream stream)
    {
        var stamp = stream.GetBuffer();
        if (!(stamp[0] == 0xff && stamp[1] == 0xd8 || stamp.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))) return null;
        stream.Position = 0;
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames.FirstOrDefault();
        if (frame is null || frame.PixelWidth < 1 || frame.PixelHeight < 1 || (long)frame.PixelWidth * frame.PixelHeight > 16_000_000) return null;
        stream.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = Math.Min(192, frame.PixelWidth);
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}
