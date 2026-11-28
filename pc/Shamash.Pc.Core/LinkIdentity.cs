using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Shamash.Pc;

/// <summary>
/// What the phone pins and sends: the link server's self-signed certificate (link-cert.pfx) and the link token
/// (setting, or generated into link.json). See docs/link-protocol.md, "Transport and authentication (v2)".
/// </summary>
public sealed class LinkIdentity
{
    // The PFX only exists to carry the key between runs; the file ACL is the protection, the password is a formality.
    private const string PfxPassword = "shamash-link";
    public const string CertFileName = "link-cert.pfx";
    public const string TokenFileName = "link.json";

    private LinkIdentity(X509Certificate2 cert, string token)
    {
        Certificate = cert;
        Token = token;
        CertSha256 = Fingerprint(cert);
    }

    public X509Certificate2 Certificate { get; }

    /// <summary>Lowercase hex SHA-256 over the DER certificate.</summary>
    public string CertSha256 { get; }

    public string Token { get; }

    public static string Fingerprint(X509Certificate2 cert) => Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();

    /// <summary>Loads or creates the certificate and token in <paramref name="dir"/>. <paramref name="tokenOverride"/> (the setting) wins and is never written to disk.</summary>
    public static LinkIdentity LoadOrCreate(string dir, string? tokenOverride, ILogger? log = null)
    {
        Directory.CreateDirectory(dir);
        var cert = LoadOrCreateCertificate(Path.Combine(dir, CertFileName), log);
        var sha = Fingerprint(cert);
        var tokenPath = Path.Combine(dir, TokenFileName);
        string token;
        if (!string.IsNullOrWhiteSpace(tokenOverride)) token = tokenOverride.Trim();
        else
        {
            token = ReadToken(tokenPath) ?? NewToken();
            try
            {
                HomeKey.WriteRestricted(tokenPath, JsonSerializer.SerializeToUtf8Bytes(new { token, certSha256 = sha }));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log?.LogWarning("link: could not write {File}: {Error}", TokenFileName, e.GetType().Name);
            }
        }
        return new LinkIdentity(cert, token);
    }

    public static string NewToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    public static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Constant-time comparison of a presented token with the real one.</summary>
    public bool TokenMatches(string? presented) =>
        presented is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(Token));

    private static string? ReadToken(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            return doc.RootElement.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is { Length: >= 16 } s ? s : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static X509Certificate2 LoadOrCreateCertificate(string path, ILogger? log)
    {
        // Persisted user keys, never EphemeralKeySet: Kestrel on Windows ("No credentials are available in the security package") cannot use those.
        const X509KeyStorageFlags flags = X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet;
        if (File.Exists(path))
        {
            try { return X509CertificateLoader.LoadPkcs12FromFile(path, PfxPassword, flags); }
            catch (Exception e) when (e is CryptographicException or IOException)
            {
                log?.LogWarning("link: {File} unreadable ({Error}); creating a new certificate", CertFileName, e.GetType().Name);
            }
        }
        byte[] pfx;
        using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            var req = new CertificateRequest("CN=shamash-pc", key, HashAlgorithmName.SHA256);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
            using var self = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20));
            pfx = self.Export(X509ContentType.Pfx, PfxPassword);
        }
        HomeKey.WriteRestricted(path, pfx);
        // Re-import with persisted keys (the in-memory cert above has an ephemeral key).
        return X509CertificateLoader.LoadPkcs12(pfx, PfxPassword, flags);
    }
}

/// <summary>Which IPv4 addresses the phone should try, in order.</summary>
public static class LinkAddresses
{
    public readonly record struct Candidate(IPAddress Address, bool IsUp, bool IsLoopback);

    /// <summary>IPv4 only, interface up, no loopback, no 169.254/16, no duplicates; <paramref name="preferred"/> (the default-route address) first when present.</summary>
    public static IReadOnlyList<string> Order(IEnumerable<Candidate> candidates, IPAddress? preferred)
    {
        var list = candidates
            .Where(c => c.IsUp && !c.IsLoopback && c.Address.AddressFamily == AddressFamily.InterNetwork && !IsLinkLocal(c.Address) && !IPAddress.IsLoopback(c.Address))
            .Select(c => c.Address.ToString())
            .Distinct()
            .ToList();
        if (preferred is not null && list.IndexOf(preferred.ToString()) is var i and > 0)
        {
            list.RemoveAt(i);
            list.Insert(0, preferred.ToString());
        }
        return list;
    }

    private static bool IsLinkLocal(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b[0] == 169 && b[1] == 254;
    }

    /// <summary>The local address the OS would use to reach <paramref name="host"/> (a connected UDP socket sends nothing). Null on failure.</summary>
    public static IPAddress? DefaultRouteAddress(string? host)
    {
        foreach (var target in new[] { host, "8.8.8.8" })
        {
            if (string.IsNullOrEmpty(target)) continue;
            try
            {
                var remote = IPAddress.TryParse(target, out var ip) ? ip : Dns.GetHostAddresses(target).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (remote is null) continue;
                using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                s.Connect(remote, 9);
                if (s.LocalEndPoint is IPEndPoint { Address: var local } && !local.Equals(IPAddress.Any)) return local;
            }
            catch (Exception e) when (e is SocketException or ArgumentException or InvalidOperationException) { }
        }
        return null;
    }

    public static IReadOnlyList<string> Discover(string? homeHost)
    {
        try
        {
            var cands = new List<Candidate>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var up = nic.OperationalStatus == OperationalStatus.Up;
                var loop = nic.NetworkInterfaceType == NetworkInterfaceType.Loopback;
                foreach (var u in nic.GetIPProperties().UnicastAddresses) cands.Add(new Candidate(u.Address, up, loop));
            }
            return Order(cands, DefaultRouteAddress(homeHost));
        }
        catch (Exception e) when (e is NetworkInformationException or SocketException) { return []; }
    }
}

/// <summary>The text inside the pairing QR code (docs/home-protocol.md).</summary>
public static class PairingPayload
{
    public static string Build(string homeUrl, string clientId, string code) =>
        $"shamash://pair?home={Uri.EscapeDataString(homeUrl.TrimEnd('/'))}&pc={Uri.EscapeDataString(clientId)}&code={Uri.EscapeDataString(code)}";
}
