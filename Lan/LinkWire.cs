using System.Buffers.Binary;
using System.IO;
using System.Net.Security;
using System.Text;
using System.Threading.Channels;

namespace Gifa.Lan;

// One queue and exactly one reader/writer per authenticated TLS connection.
// An empty frame is a heartbeat. Data frames contain strict UTF-8.
internal sealed class LinkWire
{
    private const int Limit = 16384;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Channel<(string Text, long Time)> _queue =
        Channel.CreateBounded<(string, long)>(new BoundedChannelOptions(16) { SingleReader = true });

    public bool Send(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > Limit) return false;
        try
        {
            return Utf8.GetByteCount(text) <= Limit && _queue.Writer.TryWrite((text, Environment.TickCount64));
        }
        catch (EncoderFallbackException) { return false; }
    }

    public static async Task Write(Stream stream, string text, CancellationToken token)
    {
        int size = Utf8.GetByteCount(text);
        if (size > Limit) throw new InvalidDataException();
        byte[] frame = new byte[size + 4];
        BinaryPrimitives.WriteInt32BigEndian(frame, size);
        Utf8.GetBytes(text, frame.AsSpan(4));
        await stream.WriteAsync(frame, token);
    }

    public static async Task<string> Read(Stream stream, CancellationToken token, int limit = Limit)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        int size = BinaryPrimitives.ReadInt32BigEndian(header);
        if (size < 0 || size > limit) throw new InvalidDataException();
        if (size == 0) return "";
        byte[] body = new byte[size];
        await stream.ReadExactlyAsync(body, token);
        return Utf8.GetString(body);
    }

    public async Task Run(SslStream stream, Func<string, CancellationToken, Task> deliver, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var sending = SendLoop(stream, stop.Token);
        var reading = ReadLoop(stream, deliver, stop.Token);
        await Task.WhenAny(sending, reading);
        _queue.Writer.TryComplete();
        stop.Cancel();
        await Task.WhenAll(sending, reading);
    }

    private async Task SendLoop(Stream stream, CancellationToken token)
    {
        while (true)
        {
            string message = "";
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            idle.CancelAfter(2000);
            try
            {
                var item = await _queue.Reader.ReadAsync(idle.Token);
                if (Environment.TickCount64 - item.Time > 2000) throw new IOException();
                message = item.Text;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(3000);
            await Write(stream, message, deadline.Token);
        }
    }

    private static async Task ReadLoop(Stream stream, Func<string, CancellationToken, Task> deliver, CancellationToken token)
    {
        while (true)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(8000);
            string message = await Read(stream, deadline.Token);
            if (message.Length != 0)
            {
                // Never accumulate unbounded Dispatcher work while the window is busy.
                deadline.CancelAfter(2000);
                await deliver(message, deadline.Token);
            }
        }
    }
}
