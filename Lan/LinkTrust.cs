using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Gifa.Lan;

// Host stores its identity, client stores the full certificate pin. The random
// shared secret authenticates the client only inside that pinned TLS channel.
internal sealed record LinkTrust(string Host, string Pin, string Secret, byte[]? Identity, bool Pending = false)
{
    public const string FileName = "lan-v1.dat";
    public bool IsHost => Identity != null;

    public static LinkTrust? Load(string path)
    {
        byte[] blob;
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length is <= 0 or > 65536) throw new InvalidDataException();
            blob = new byte[(int)input.Length];
            input.ReadExactly(blob);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        byte[] plain = ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser);
        try
        {
            var trust = JsonSerializer.Deserialize<LinkTrust>(plain);
            if (trust is not { Host: not null, Pin.Length: 64, Secret.Length: 64 } ||
                !trust.Pin.All(char.IsAsciiHexDigit) || !trust.Secret.All(char.IsAsciiHexDigit) ||
                trust.IsHost != (trust.Host.Length == 0))
                throw new InvalidDataException();
            return trust;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(this);
        byte[] blob;
        try { blob = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, blob);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    public static byte[] CreateIdentity()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=GIFA-LAN", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        return certificate.Export(X509ContentType.Pfx);
    }

    public static X509Certificate2 Import(byte[] identity)
    {
        // Schannel requires a user key container. Do not install a trust root
        // or request PersistKeySet, so disposal releases the temporary key.
        return X509CertificateLoader.LoadPkcs12(identity, (string?)null, X509KeyStorageFlags.UserKeySet);
    }
}
