using System.IO;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Windows.Threading;

namespace Gifa.Lan;

internal sealed class Link : IDisposable
{
    public const int Port = 43827;
    public bool Listening { get; private set; }
    public bool Connected => _wire != null;
    public string Code { get; private set; } = "";
    public string Status { get; private set; } = "";
    public string SavedHost { get; private set; } = "";
    public bool Paired { get; private set; }
    public bool Ready { get; private set; }
    public event Action? Changed;
    public event Action<string>? Received;

    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private readonly string _path;
    private Task _worker = Task.CompletedTask;
    private CancellationTokenSource? _stop;
    private LinkWire? _wire;
    private bool _disposed, _listening;
    private LinkTrust? _trust; // serial worker only

    public Link(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, LinkTrust.FileName);
        Begin(null, "", false);
    }

    public void StartHost(string ipv4) => Begin(true, ipv4, false);
    public void StartClient(string ipv4, string code) => Begin(false, ipv4, false, code);
    public void Stop() => Begin(null, "", false);
    public void Forget() => Begin(null, "", true);
    public bool Send(string json) => _wire?.Send(json) == true;

    public void Dispose()
    {
        _ui.VerifyAccess();
        if (_disposed) return;
        _disposed = true;
        _stop?.Cancel();
        _wire = null;
        Code = "";
        Status = "已停止";
        Changed?.Invoke();
    }

    // Register the next generation before notifying the UI. Workers never overlap
    // disk writes, listeners or event delivery, even after rapid role changes.
    private void Begin(bool? host, string ip, bool forget, string code = "")
    {
        _ui.VerifyAccess();
        if (_disposed) return;
        var prior = _worker;
        var old = _stop;
        old?.Cancel();
        var stop = _stop = new CancellationTokenSource();
        _wire = null;
        Code = "";
        Ready = Listening = false;
        Status = forget ? "正在解除配对…" : host == null ? "正在读取配对…" : "正在启动…";
        _worker = Task.Run(async () =>
        {
            await prior;
            _listening = false;
            old?.Dispose();
            var token = stop.Token;
            try
            {
                if (forget) File.Delete(_path);
                token.ThrowIfCancellationRequested();
                _trust = LinkTrust.Load(_path);
                await Show(host == null ? (forget ? "已解除本机配对" : "未连接") : "正在启动…", token);
                if (host == null) return;
                if (_trust != null && host != _trust.IsHost)
                    throw new LinkError("更换双机角色前，请先在两端解除配对。");
                if (!IPAddress.TryParse(ip.Trim(), out var address) || address.ToString() != ip.Trim() || !Private(address))
                    throw new LinkError("请填写局域网 IPv4 地址。");
                if (host.Value) await Host(address, token);
                else await Client(address, code, token);
            }
            catch (Exception e) when (!token.IsCancellationRequested && !_ui.HasShutdownStarted)
            {
                _listening = false;
                string status = e switch
                {
                    LinkError error => error.Message,
                    SocketException => "无法启动监听，请检查本机地址和端口占用。",
                    _ => forget ? "解除配对失败，请检查数据目录。" : "配对数据或证书不可用，请检查数据目录或解除配对。"
                };
                await Show(status, token);
            }
        }).ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);
        Changed?.Invoke();
    }

    private sealed class LinkError(string message) : Exception(message) { }

    private Task Show(string status, CancellationToken token, string code = "", LinkWire? wire = null) =>
        _ui.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested) return;
            Listening = _listening;
            Ready = true;
            Paired = _trust != null;
            SavedHost = _trust?.Host ?? "";
            _wire = wire;
            Code = code;
            Status = status;
            Changed?.Invoke();
        }, DispatcherPriority.Normal, token).Task;

    private static bool Private(IPAddress address) => address.Equals(IPAddress.Loopback) || Discovery.Private(address);

    private static IPAddress? LocalFor(IPAddress peer, bool listening)
    {
        if (peer.Equals(IPAddress.Loopback)) return peer;
        return Discovery.Local().FirstOrDefault(a =>
            listening ? a.Address.Equals(peer) : !a.Address.Equals(peer) && a.Contains(peer))?.Address;
    }

    private static bool PeerAllowed(IPAddress local, IPAddress peer)
    {
        if (local.Equals(IPAddress.Loopback)) return peer.Equals(local);
        return !peer.Equals(local) && Discovery.Local().Any(a => a.Address.Equals(local) && a.Contains(peer));
    }

    private static bool TransportError(Exception e) => e is IOException or SocketException or AuthenticationException
        or OperationCanceledException or InvalidDataException or DecoderFallbackException or ObjectDisposedException;

    private async Task Host(IPAddress local, CancellationToken token)
    {
        if (LocalFor(local, true) == null) throw new LinkError("所选地址不属于本机，请重新选择。");
        byte[] identity = _trust?.Identity ?? LinkTrust.CreateIdentity();
        using var certificate = LinkTrust.Import(identity);
        string pin = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        if (_trust != null && _trust.Pin != pin) throw new InvalidDataException();
        var tls = new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate,
            AllowTlsResume = false,
            AllowRenegotiation = false,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        };
        using var listener = new TcpListener(local, Port) { ExclusiveAddressUse = true };
        token.ThrowIfCancellationRequested();
        listener.Start(1);
        _listening = true;
        string password = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
        string raw = pin[..16] + password;
        string invitation = string.Join("-", Enumerable.Range(0, 6).Select(i => raw.Substring(i * 4, 4)));
        using var expiry = CancellationTokenSource.CreateLinkedTokenSource(token);
        expiry.CancelAfter(TimeSpan.FromMinutes(5));
        // Reserve this invitation for the authenticated client until COMMIT or
        // expiry. A lost COMMIT can then be retried as a pinned reconnect.
        string? pendingSecret = null;
        int failures = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            bool pairing = _trust == null;
            var accept = pairing ? expiry.Token : token;
            if (pairing && failures >= 5) throw new LinkError("配对错误过多，请在两端解除配对并重新启动播放端。");
            if (accept.IsCancellationRequested) throw new LinkError("配对码已过期，请在两端解除配对并重新启动播放端。");
            await Show(!pairing ? "等待已配对的游戏端连接" : pendingSecret != null ?
                "等待原游戏端确认配对，若已中断可在两端解除配对后重试。" : "等待配对，配对码 5 分钟内有效",
                token, pairing && pendingSecret == null ? invitation : "");
            try
            {
                using var socket = await listener.AcceptTcpClientAsync(accept);
                var peer = ((IPEndPoint)socket.Client.RemoteEndPoint!).Address;
                if (!PeerAllowed(local, peer)) continue;
                socket.NoDelay = true;
                using var stream = new SslStream(socket.GetStream());
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(accept);
                timeout.CancelAfter(7000);
                var auth = timeout.Token;
                await stream.AuthenticateAsServerAsync(tls, auth);
                string proof = await LinkWire.Read(stream, auth, 100);
                if (pairing && pendingSecret == null)
                {
                    if (proof.Length != 76 || !proof.StartsWith("GF1P", StringComparison.Ordinal) ||
                        !Equal(password, proof.Substring(4, 8)) || !proof[12..].All(char.IsAsciiHexDigit))
                    {
                        failures++;
                        await LinkWire.Write(stream, "DENY", auth);
                        continue;
                    }
                    pendingSecret = proof[12..];
                    await LinkWire.Write(stream, "ACCEPT", auth);
                    if (await LinkWire.Read(stream, auth, 8) != "COMMIT") continue;
                }
                else if (!Equal("GF1R" + (_trust?.Secret ?? pendingSecret!), proof))
                {
                    if (pairing) failures++;
                    await LinkWire.Write(stream, "DENY", auth);
                    continue;
                }
                if (pairing)
                {
                    Save(new LinkTrust("", pin, pendingSecret!, identity), auth);
                    pendingSecret = null;
                }
                await LinkWire.Write(stream, "OK", auth);
                await Session(stream, token);
            }
            catch (Exception e) when (TransportError(e)) { }
            await Show(_trust == null ? "尚未配对，等待游戏端连接" : "连接已断开", token,
                _trust == null && pendingSecret == null ? invitation : "");
            await Task.Delay(250, token);
        }
    }

    private static bool Equal(string expected, string value) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(value));

    internal static bool ValidCode(string code)
    {
        var raw = code.Replace("-", "").Replace(" ", "").Trim();
        return raw.Length == 24 && raw[..16].All(char.IsAsciiHexDigit) && raw[16..].All(char.IsAsciiDigit);
    }

    private async Task Client(IPAddress address, string code, CancellationToken token)
    {
        string raw = code.Replace("-", "").Replace(" ", "").Trim().ToUpperInvariant();
        if (_trust == null && !ValidCode(raw))
            throw new LinkError("首次连接请填写播放端的完整配对码。");
        if (_trust != null && raw.Length != 0)
            throw new LinkError("已有配对，请留空配对码，或先解除配对。");
        string host = address.ToString();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            string status = "连接已断开，正在重连…";
            bool mismatch = false;
            try
            {
                var local = LocalFor(address, false);
                if (local == null) throw new SocketException((int)SocketError.NetworkUnreachable);
                using var socket = new TcpClient(new IPEndPoint(local, 0)) { NoDelay = true };
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(7000);
                var auth = timeout.Token;
                await socket.ConnectAsync(address, Port, auth);
                using var stream = new SslStream(socket.GetStream());
                string pin = "";
                await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "GIFA-LAN",
                    AllowTlsResume = false,
                    AllowRenegotiation = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateChainPolicy = new X509ChainPolicy
                    {
                        DisableCertificateDownloads = true,
                        RevocationMode = X509RevocationMode.NoCheck
                    },
                    RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    {
                        pin = cert?.GetCertHashString(HashAlgorithmName.SHA256) ?? "";
                        mismatch = pin.Length != 64 || (_trust == null ? pin[..16] != raw[..16] : pin != _trust.Pin);
                        return !mismatch;
                    }
                }, auth);
                if (pin.Length != 64 || mismatch) throw new AuthenticationException();
                if (_trust == null)
                {
                    string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                    await LinkWire.Write(stream, "GF1P" + raw[16..] + secret, auth);
                    if (await LinkWire.Read(stream, auth, 16) != "ACCEPT")
                        throw new LinkError("配对码错误或播放端已配对。");
                    Save(new LinkTrust(host, pin, secret, null, Pending: true), auth);
                    await LinkWire.Write(stream, "COMMIT", auth);
                }
                else await LinkWire.Write(stream, "GF1R" + _trust.Secret, auth);
                if (await LinkWire.Read(stream, auth, 16) != "OK")
                    throw new LinkError("播放端拒绝连接，请在两端解除配对后重新配对。");
                if (_trust!.Pending || _trust.Host != host) Save(_trust with { Host = host, Pending = false }, auth);
                await Session(stream, token);
            }
            catch (Exception e) when (TransportError(e))
            {
                if (_trust == null) throw new LinkError(mismatch ? "播放端身份不符，请核对地址和配对码。" :
                    "未能连接，请检查同一网段、播放端地址及防火墙。");
                if (_trust.Pending)
                    status = mismatch ? "播放端身份不符，请核对地址。若配对码已过期，请在两端解除配对后重试。" :
                        "正在重试首次配对。若配对码已过期，请在两端解除配对后重试。";
                else if (mismatch) status = "播放端身份不符，已拒绝连接，等待原设备…";
            }
            await Show(status, token);
            await Task.Delay(2000, token);
        }
    }

    private void Save(LinkTrust trust, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { trust.Save(_path); }
        catch (Exception) { throw new LinkError("无法保存配对，请检查数据目录并在两端解除配对。"); }
        _trust = trust;
    }

    private async Task Session(SslStream stream, CancellationToken token)
    {
        var wire = new LinkWire();
        await Show("双机已连接", token, wire: wire);
        await wire.Run(stream, (message, deadline) => _ui.InvokeAsync(() =>
        {
            if (!deadline.IsCancellationRequested && _wire == wire) Received?.Invoke(message);
        }, DispatcherPriority.Background, deadline).Task, token);
    }
}
