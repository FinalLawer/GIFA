using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Gifa.Lan;

namespace Gifa.Tests;

internal static class LinkChecks
{
    public static async Task RunAsync(string temp)
    {
        const string loopback = "127.0.0.1";
        var ui = Dispatcher.CurrentDispatcher;
        var hostDir = Path.Combine(temp, "lan-host");
        var clientDir = Path.Combine(temp, "lan-client");
        using var host = new Link(hostDir);
        using var client = new Link(clientDir);
        int connected = 0, disconnected = 0;
        bool wasConnected = false, threadOk = true;
        var received = new List<string>();
        string? reply = null;
        client.Changed += () =>
        {
            threadOk &= ui.CheckAccess();
            if (client.Connected != wasConnected)
            {
                if (client.Connected) connected++; else disconnected++;
                wasConnected = client.Connected;
            }
        };
        host.Received += message => { threadOk &= ui.CheckAccess(); received.Add(message); };
        client.Received += message => { threadOk &= ui.CheckAccess(); reply = message; };

        static void Check(bool ok, string what)
        {
            if (!ok) throw new InvalidOperationException("LAN " + what);
            Console.WriteLine("PASS LAN " + what);
        }
        async Task Until(Func<bool> condition, string what, int ms = 12000)
        {
            var timer = Stopwatch.StartNew();
            while (!condition() && timer.ElapsedMilliseconds < ms) await Task.Delay(25);
            if (!condition()) throw new TimeoutException($"LAN {what} / {host.Status} / {client.Status}");
        }

        await Until(() => client.Ready && host.Ready, "initial load");
        Check(!host.Paired && !client.Paired && !client.Send("{}"), "isolated initial state");
        host.StartHost("0.0.0.0");
        await Until(() => host.Status.Contains("IPv4"), "wildcard rejected");
        Check(host.Code == "", "no wildcard listener");
        host.StartHost(loopback);
        await Until(() => host.Code.Length != 0, "loopback listening");
        string code = host.Code;
        Check(code.Length == 29, "pairing format");
        client.StartClient(loopback, (code[0] == '0' ? "1" : "0") + code[1..]);
        await Until(() => client.Status.Contains("身份不符"), "incorrect server pin");
        Check(!client.Paired && !host.Paired, "untrusted server rejected");
        string wrong = code[..^1] + (code[^1] == '0' ? '1' : '0');
        for (int i = 0; i < 5; i++)
        {
            client.StartClient(loopback, wrong);
            await Until(() => client.Status.Contains("配对码错误"), "incorrect secret");
        }
        await Until(() => host.Code == "" && host.Status.Contains("错误过多"), "pairing lockout");
        Check(!client.Paired && !host.Paired, "five failures invalidate invitation");
        host.StartHost(loopback);
        await Until(() => host.Code.Length != 0, "fresh invitation");
        Check(host.Code != code, "invitation rotated");
        client.StartClient(loopback, host.Code.Replace("-", "").ToLowerInvariant());
        await Until(() => client.Connected && host.Connected, "connected");
        Check(client.Paired && host.Paired && host.Code == "" && client.SavedHost == loopback, "pair saved");
        Check(!client.Send(new string('界', 6000)) && !host.Send(""), "reject oversized and empty frames");
        Check(client.Send("{\"cmd\":\"暂停\"}") && host.Send("{\"ok\":true}"), "queue both directions");
        await Until(() => received.Count == 1 && reply != null, "round trip");
        Check(received[0] == "{\"cmd\":\"暂停\"}" && reply == "{\"ok\":true}", "bidirectional UTF-8");
        await Task.Delay(8500);
        Check(connected == 1 && disconnected == 0 && client.Connected && received.Count == 1,
            "heartbeat keeps idle session alive without data events");

        // An unauthenticated socket must not survive Stop or receive queued UI data.
        client.Stop();
        await Until(() => !host.Connected && client.Ready, "remote disconnect");
        Check(!host.Send("{}") && !client.Send("{}") && disconnected == 1, "no offline buffering");
        using (var stalled = new TcpClient())
        {
            await stalled.ConnectAsync(IPAddress.Loopback, Link.Port);
            client.StartClient(loopback, "");
            await Task.Delay(400);
            Check(!host.Connected, "stalled TLS socket is not a session");
            await Until(() => client.Connected && host.Connected, "handshake timeout and retry", 20000);
        }
        host.Stop();
        await Until(() => !client.Connected && host.Ready, "client detects host disconnect");
        host.StartHost(loopback);
        await Until(() => client.Connected && host.Connected, "automatic pinned reconnect");
        Check(received.Count == 1 && connected == 3 && disconnected == 2 && threadOk, "dispatcher lifecycle");
        host.Stop();
        client.Stop();
        await Until(() => host.Ready && client.Ready, "stop workers");
        host.Dispose();
        client.Dispose();

        using var restored = new Link(hostDir);
        using var peer = new Link(clientDir);
        await Until(() => restored.Ready && peer.Ready, "reopen");
        Check(restored.Paired && peer.SavedHost == loopback && peer.Paired, "DPAPI restores trust");
        restored.StartHost(loopback);
        peer.StartClient(loopback, "");
        await Until(() => restored.Connected && peer.Connected, "reopen session");
        peer.Forget();
        restored.Forget();
        await Until(() => restored.Ready && peer.Ready, "forget");
        Check(!restored.Paired && !peer.Paired && !peer.Connected && !restored.Connected &&
            !File.Exists(Path.Combine(hostDir, LinkTrust.FileName)) && !File.Exists(Path.Combine(clientDir, LinkTrust.FileName)),
            "forget deletes both local credentials");

        // Drop TLS after the client has persisted the exact accepted credential,
        // without ever writing COMMIT. Reopen from disk, not from caller state.
        async Task<LinkTrust> InterruptPairing()
        {
            restored.StartHost(loopback);
            await Until(() => restored.Code.Length != 0, "new invitation");
            string raw = restored.Code.Replace("-", "");
            string pin = "";
            using var timeout = new CancellationTokenSource(7000);
            using var socket = new TcpClient();
            await socket.ConnectAsync(IPAddress.Loopback, Link.Port, timeout.Token);
            using var stream = new SslStream(socket.GetStream());
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "GIFA-LAN",
                AllowTlsResume = false,
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    pin = cert?.GetCertHashString(HashAlgorithmName.SHA256) ?? "";
                    return pin.Length == 64 && pin[..16] == raw[..16];
                }
            }, timeout.Token);
            var trust = new LinkTrust(loopback, pin, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                null, Pending: true);
            await LinkWire.Write(stream, "GF1P" + raw[16..] + trust.Secret, timeout.Token);
            Check(await LinkWire.Read(stream, timeout.Token) == "ACCEPT", "authenticated before interruption");
            trust.Save(Path.Combine(clientDir, LinkTrust.FileName));
            return trust;
        }

        var interrupted = await InterruptPairing();
        await Until(() => restored.Code.Length == 0, "reserved pending secret");
        var wrongTrust = interrupted with { Secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) };
        wrongTrust.Save(Path.Combine(clientDir, LinkTrust.FileName));
        peer.StartClient(loopback, "");
        await Until(() => peer.Status.Contains("拒绝连接"), "reject wrong recovery token");
        Check(!restored.Paired && !restored.Connected, "pending pairing cannot be replaced");
        interrupted.Save(Path.Combine(clientDir, LinkTrust.FileName));
        peer.StartClient(loopback, "");
        await Until(() => restored.Connected && peer.Connected, "recover lost commit");
        Check(LinkTrust.Load(Path.Combine(clientDir, LinkTrust.FileName)) is { Pending: false } &&
            LinkTrust.Load(Path.Combine(hostDir, LinkTrust.FileName))?.Secret == interrupted.Secret,
            "pinned retry finalizes same accepted client");
        restored.Forget();
        peer.Forget();
        await Until(() => restored.Ready && peer.Ready, "forget recovered pair");
        await InterruptPairing();
        await Until(() => restored.Code.Length == 0, "reserve second invitation");
        restored.StartHost(loopback); // invalidate the previous invitation and server identity
        await Until(() => restored.Code.Length != 0, "replace invalidated invitation");
        peer.StartClient(loopback, "");
        await Until(() => peer.Status.Contains("身份不符") && peer.Status.Contains("两端解除配对"), "recovery hint");
        Check(!restored.Paired && !peer.Connected, "invalidated pending trust cannot pair another server");
        restored.Forget();
        peer.Forget();
        await Until(() => restored.Ready && peer.Ready, "forget interrupted pair");

        var queue = new LinkWire();
        Check(Enumerable.Range(0, 16).All(i => queue.Send("{}")) && !queue.Send("{}"), "bounded send queue");
        foreach (var malformed in new byte[][] { [0, 0, 64, 1], [255, 255, 255, 255] })
        {
            try
            {
                await LinkWire.Read(new MemoryStream(malformed), CancellationToken.None);
                throw new InvalidOperationException("accepted invalid length");
            }
            catch (InvalidDataException) { }
        }
        Check(true, "bad lengths rejected before reading body");
    }
}
