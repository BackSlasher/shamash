using System.Net;
using System.Text.Json;
using Xunit;

namespace Shamash.Pc.Tests;

public class LinkIdentityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "shamash-ident-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void CreatesCertAndToken_ThenReloadsTheSame()
    {
        var a = LinkIdentity.LoadOrCreate(_dir, null);
        Assert.True(File.Exists(Path.Combine(_dir, "link-cert.pfx")));
        Assert.Matches("^[0-9a-f]{64}$", a.CertSha256);
        Assert.Equal("CN=shamash-pc", a.Certificate.Subject);
        Assert.True(a.Certificate.NotAfter > DateTime.UtcNow.AddYears(19));
        Assert.True(a.Certificate.HasPrivateKey);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", a.Token); // 32 bytes, base64url, no padding

        using (var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(_dir, "link.json"))))
        {
            Assert.Equal(a.Token, doc.RootElement.GetProperty("token").GetString());
            Assert.Equal(a.CertSha256, doc.RootElement.GetProperty("certSha256").GetString());
        }
        var b = LinkIdentity.LoadOrCreate(_dir, null);
        Assert.Equal(a.CertSha256, b.CertSha256);
        Assert.Equal(a.Token, b.Token);
    }

    [Fact]
    public void SettingOverridesToken_AndIsNotPersisted()
    {
        var a = LinkIdentity.LoadOrCreate(_dir, "from-setting-token");
        Assert.Equal("from-setting-token", a.Token);
        Assert.False(File.Exists(Path.Combine(_dir, "link.json")));
        var b = LinkIdentity.LoadOrCreate(_dir, null);
        Assert.NotEqual("from-setting-token", b.Token);
        var c = LinkIdentity.LoadOrCreate(_dir, "from-setting-token");
        Assert.Equal("from-setting-token", c.Token);
        Assert.Equal(b.CertSha256, c.CertSha256);
    }

    [Fact]
    public void CorruptPfx_IsReplaced()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "link-cert.pfx"), "garbage");
        var a = LinkIdentity.LoadOrCreate(_dir, null);
        Assert.Equal(a.CertSha256, LinkIdentity.LoadOrCreate(_dir, null).CertSha256);
    }

    [Fact]
    public void TokenMatches_IsExact()
    {
        var a = LinkIdentity.LoadOrCreate(_dir, "abcdefghijklmnopqrstuvwxyz");
        Assert.True(a.TokenMatches("abcdefghijklmnopqrstuvwxyz"));
        Assert.False(a.TokenMatches("abcdefghijklmnopqrstuvwxy"));
        Assert.False(a.TokenMatches("abcdefghijklmnopqrstuvwxyZ"));
        Assert.False(a.TokenMatches(""));
        Assert.False(a.TokenMatches(null));
    }

    private static LinkAddresses.Candidate C(string ip, bool up = true, bool loop = false) => new(IPAddress.Parse(ip), up, loop);

    [Fact]
    public void Addresses_FilteredAndDefaultRouteFirst()
    {
        var list = LinkAddresses.Order(
        [
            C("10.8.0.3"), C("192.168.1.50"), C("169.254.7.7"), C("127.0.0.1", loop: true), C("172.16.0.9", up: false),
            C("fe80::1"), C("2001:db8::1"), C("192.168.1.50"), C("127.0.0.2"),
        ], IPAddress.Parse("192.168.1.50"));
        Assert.Equal(["192.168.1.50", "10.8.0.3"], list);
    }

    [Fact]
    public void Addresses_NoPreferredKeepsOrder_UnknownPreferredIgnored()
    {
        var input = new[] { C("10.0.0.2"), C("10.0.0.1") };
        Assert.Equal(["10.0.0.2", "10.0.0.1"], LinkAddresses.Order(input, null));
        Assert.Equal(["10.0.0.2", "10.0.0.1"], LinkAddresses.Order(input, IPAddress.Parse("1.2.3.4")));
        Assert.Empty(LinkAddresses.Order([], null));
    }

    [Fact]
    public void PairingPayload_EncodesHomeUrl()
    {
        var p = PairingPayload.Build("https://home.example.org:8443/shamash/", "c_abc123", "K7M2QX9A");
        Assert.Equal("shamash://pair?home=https%3A%2F%2Fhome.example.org%3A8443%2Fshamash&pc=c_abc123&code=K7M2QX9A", p);
        var q = System.Web.HttpUtility.ParseQueryString(new Uri(p).Query);
        Assert.Equal("https://home.example.org:8443/shamash", q["home"]);
        Assert.Equal("c_abc123", q["pc"]);
        Assert.Equal("K7M2QX9A", q["code"]);
    }

    [Fact]
    public void Heartbeat_CarriesLinkObject_AndOmitsItWithoutProvider()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var st = ServiceStatus.Instance;
        try
        {
            st.LinkProvider = () => new HeartbeatLink(["192.168.1.50", "10.8.0.3"], 8777, "ab12", "tok");
            var hb = JsonSerializer.SerializeToElement(HomeLinkService.BuildBody(), web);
            var link = hb.GetProperty("link");
            Assert.Equal(new[] { "192.168.1.50", "10.8.0.3" }, link.GetProperty("addresses").EnumerateArray().Select(e => e.GetString()!).ToArray());
            Assert.Equal(8777, link.GetProperty("port").GetInt32());
            Assert.Equal("ab12", link.GetProperty("certSha256").GetString());
            Assert.Equal("tok", link.GetProperty("token").GetString());

            st.LinkProvider = null;
            Assert.False(JsonSerializer.SerializeToElement(HomeLinkService.BuildBody(), web).TryGetProperty("link", out _));
        }
        finally { st.LinkProvider = null; }
    }
}
