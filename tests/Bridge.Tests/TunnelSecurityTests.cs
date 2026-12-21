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

    public TunnelSecurityTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "bridge-sec-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_directory);
    }

    [Fact]
    public void Two_forwarded_sources_are_counted_separately()
    {
        // The last entry of the chain is the address the nearest hop appended, so that is the source.
        var first = RateLimitMiddleware.SourceFor(IPAddress.Loopback, h => h == "X-Forwarded-For" ? "203.0.113.7, 198.51.100.20" : "", true);
        var second = RateLimitMiddleware.SourceFor(IPAddress.Loopback, h => h == "X-Forwarded-For" ? "192.0.2.5" : "", true);

        Assert.Equal("tunnel:198.51.100.20", first);
        Assert.Equal("tunnel:192.0.2.5", second);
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
    public void A_forged_leading_forwarded_entry_cannot_choose_the_bucket()
    {
        // A client can send its own X-Forwarded-For; the edge appends the address it saw. Only the last
        // entry is trustworthy, so a forged first entry must not move the bucket.
        var spoofed = RateLimitMiddleware.SourceFor(IPAddress.Loopback,
            h => h == "X-Forwarded-For" ? "1.2.3.4, 198.51.100.9" : "", true);
        var plain = RateLimitMiddleware.SourceFor(IPAddress.Loopback,
            h => h == "X-Forwarded-For" ? "198.51.100.9" : "", true);

        Assert.Equal("tunnel:198.51.100.9", spoofed);
        Assert.Equal(plain, spoofed);
    }

    [Fact]
    public void The_real_ip_header_wins_over_the_forwarded_chain()
        => Assert.Equal("tunnel:203.0.113.44", RateLimitMiddleware.SourceFor(IPAddress.Loopback,
            h => h switch { "X-Real-IP" => "203.0.113.44", "X-Forwarded-For" => "1.2.3.4, 5.6.7.8", _ => "" }, true));

    [Fact]
    public void The_cloudflare_header_still_works()
        => Assert.Equal("tunnel:203.0.113.30", RateLimitMiddleware.SourceFor(IPAddress.Loopback,
            h => h == "CF-Connecting-IP" ? "203.0.113.30" : "", true));

    public void Dispose()
    {
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); } catch { }
    }
}
