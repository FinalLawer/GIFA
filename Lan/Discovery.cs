using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Gifa.Lan;

// Discovery is only an address hint. Neither codes nor trust decisions go through UDP.
internal static class Discovery
{
    private const int Port = 43828;
    private const string Query = "GIFA3? ";
    private const string Reply = "GIFA3! ";
    private static readonly IPAddress Group = IPAddress.Parse("239.255.43.82");

    internal sealed record Adapter(IPAddress Address, IPAddress Mask, string Name)
    {
        public override string ToString() => $"{Address}    {Name}";
        internal bool Contains(IPAddress peer) => Private(peer) &&
            peer.MapToIPv4().GetAddressBytes().Zip(Address.GetAddressBytes(), (x, y) => x ^ y)
                .Zip(Mask.GetAddressBytes(), (bits, mask) => bits & mask).All(bits => bits == 0);
    }

    internal static bool Private(IPAddress ip) => ip.AddressFamily == AddressFamily.InterNetwork &&
        ip.GetAddressBytes() is [10, ..] or [192, 168, ..] or [172, >= 16 and <= 31, ..];

    internal static Adapter[] Local()
    {
        var list = new List<Adapter>();
        try
        {
            foreach (var network in NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
            {
                foreach (var a in network.GetIPProperties().UnicastAddresses)
                    if (Private(a.Address) && a.PrefixLength >= 8)
                        list.Add(new(a.Address, a.IPv4Mask, network.Name));
            }
        }
        catch (NetworkInformationException) { }
        return list.ToArray();
    }

    internal static async Task<string[]> FindAsync(CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(2100);
        var results = await Task.WhenAll(Local().Select(a => AskAsync(a, timeout.Token)));
        return results.SelectMany(x => x).Distinct().Order().ToArray();
    }

    private static async Task<List<string>> AskAsync(Adapter a, CancellationToken stop)
    {
        var addresses = new List<string>();
        try
        {
            using var sender = new UdpClient(new IPEndPoint(a.Address, 0));
            sender.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, a.Address.GetAddressBytes());
            sender.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
            var random = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
            await sender.SendAsync(Encoding.ASCII.GetBytes(Query + random), new IPEndPoint(Group, Port), stop);
            while (!stop.IsCancellationRequested && addresses.Count < 20)
            {
                var received = await sender.ReceiveAsync(stop);
                if (received.RemoteEndPoint.Port == Port && a.Contains(received.RemoteEndPoint.Address) &&
                    Encoding.ASCII.GetString(received.Buffer) == Reply + random)
                    addresses.Add(received.RemoteEndPoint.Address.ToString());
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException) { }
        return addresses;
    }

    internal static async Task RespondAsync(Adapter a, CancellationToken stop, Action failed)
    {
        try
        {
            using var responder = new UdpClient(new IPEndPoint(IPAddress.Any, Port));
            responder.JoinMulticastGroup(Group, a.Address);
            while (!stop.IsCancellationRequested)
            {
                var request = await responder.ReceiveAsync(stop);
                if (request.Buffer.Length != Query.Length + 24 || !a.Contains(request.RemoteEndPoint.Address)) continue;
                var text = Encoding.ASCII.GetString(request.Buffer);
                if (!text.StartsWith(Query, StringComparison.Ordinal) || !text[Query.Length..].All(Uri.IsHexDigit)) continue;
                await responder.SendAsync(Encoding.ASCII.GetBytes(Reply + text[Query.Length..]), request.RemoteEndPoint, stop);
                await Task.Delay(100, stop);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is SocketException or ArgumentException or InvalidOperationException) { if (!stop.IsCancellationRequested) failed(); }
    }
}
