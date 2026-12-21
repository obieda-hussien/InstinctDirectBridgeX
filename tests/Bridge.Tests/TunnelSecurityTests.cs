using System.Net;
using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Security;
using Bridge.Mcp.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The two things the tunnel made load-bearing: a consent approval has to come from a page somebody was
/// actually shown, and the rate limiter has to count a forwarded source per source instead of lumping
/// every visitor into one bucket.
/// </summary>
public sealed class TunnelSecurityTests : IDisposable
{
    private readonly string _directory;
    private readonly OAuthService _oauth;

    public TunnelSecurityTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "bridge-sec-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_directory);
        var db = new BridgeDatabase(BridgePaths.DatabasePath(_directory));
        db.Migrate();
        _oauth = new OAuthService(db, new SecurityOptions());
    }

    private OAuthClient Client() => _oauth.RegisterClient("test client", new[] { "http://127.0.0.1:9999/cb" });

    [Fact]
    public void A_consent_nonce_approves_exactly_one_request()
    {
        var client = Client();
        var nonce = _oauth.CreateConsentRequest(client.ClientId, "http://127.0.0.1:9999/cb", "challenge", "S256", "bridge", "xyz");

        Assert.True(_oauth.TryRedeemConsent(nonce, client.ClientId, "http://127.0.0.1:9999/cb", "challenge", "S256", "bridge", "xyz"));
        Assert.False(_oauth.TryRedeemConsent(nonce, client.ClientId, "http://127.0.0.1:9999/cb", "challenge", "S256", "bridge", "xyz"),
            "a second redemption must fail: the nonce is single use");
    }

    [Fact]
    public void A_consent_nonce_is_bound_to_the_request_it_was_issued_for()
    {
        var client = Client();
        var nonce = _oauth.CreateConsentRequest(client.ClientId, "http://127.0.0.1:9999/cb", "challenge", "S256", "bridge", "xyz");

        Assert.False(_oauth.TryRedeemConsent(nonce, client.ClientId, "http://127.0.0.1:9999/other", "challenge", "S256", "bridge", "xyz"));
        Assert.False(_oauth.TryRedeemConsent(nonce, client.ClientId, "http://127.0.0.1:9999/cb", "different-challenge", "S256", "bridge", "xyz"));
    }

    [Fact]
    public void A_missing_or_invented_nonce_approves_nothing()
    {
        var client = Client();
        Assert.False(_oauth.TryRedeemConsent(null, client.ClientId, "http://127.0.0.1:9999/cb", "challenge", "S256", "bridge", "xyz"));
        Assert.False(_oauth.TryRedeemConsent("", client.ClientId, "http://127.0.0.1:9999/cb", "challenge", "S256", "bridge", "xyz"));
        Assert.False(_oauth.TryRedeemConsent(new string('0', 48), client.ClientId, "http://127.0.0.1:9999/cb", "challenge", "S256", "bridge", "xyz"));
    }

    [Fact]
    public void A_consent_page_does_not_stay_valid_for_long()
        => Assert.True(OAuthService.ConsentLifetime <= TimeSpan.FromMinutes(10));

    [Fact]
    public void Two_forwarded_sources_are_counted_separately()
    {
        var first = RateLimitMiddleware.SourceFor(IPAddress.Loopback, h => h == "X-Forwarded-For" ? "203.0.113.7, 10.0.0.1" : "", true);
        var second = RateLimitMiddleware.SourceFor(IPAddress.Loopback, h => h == "X-Forwarded-For" ? "198.51.100.9" : "", true);

        Assert.Equal("tunnel:203.0.113.7", first);
        Assert.Equal("tunnel:198.51.100.9", second);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Forwarded_headers_are_ignored_when_the_tunnel_is_down()
        => Assert.Equal("127.0.0.1", RateLimitMiddleware.SourceFor(IPAddress.Loopback,
            h => h == "X-Forwarded-For" ? "203.0.113.7" : "", false));

    [Fact]
    public void Forwarded_headers_are_ignored_from_a_non_loopback_peer()
        => Assert.Equal("192.168.1.50", RateLimitMiddleware.SourceFor(IPAddress.Parse("192.168.1.50"),
            h => h == "X-Forwarded-For" ? "203.0.113.7" : "", true));

    [Fact]
    public void The_cloudflare_header_still_works()
        => Assert.Equal("tunnel:203.0.113.30", RateLimitMiddleware.SourceFor(IPAddress.Loopback,
            h => h == "CF-Connecting-IP" ? "203.0.113.30" : "", true));

    public void Dispose()
    {
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); } catch { }
    }
}
