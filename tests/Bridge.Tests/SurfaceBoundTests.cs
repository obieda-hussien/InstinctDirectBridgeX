using Bridge.Core.Configuration;
using Bridge.Mcp.Public;
using Bridge.Mcp.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// Every route on the internet-facing origin is bounded: it lands in a rate-limit bucket, and the ones
/// that read a body have a cap. The list of routes is pinned elsewhere; this pins the other half of the
/// promise, because a route can be perfectly authorized and still be a way to make the bridge do
/// expensive work for free. The two gaps this test would have caught were both live in 1.1.0: /tools/call
/// had no bucket and no cap while the security document said it was limited with /mcp, and the JSON
/// reader behind /pair and /oauth/register read whatever arrived.
/// </summary>
public sealed class SurfaceBoundTests
{
    /// <summary>
    /// Routes that answer with a fixed, tiny body and keep no state. Nothing to spend, so no bucket. If
    /// this list grows, the reason has to be written next to the route in SECURITY-ENDPOINTS.md.
    /// </summary>
    private static readonly string[] UnboundedOnPurpose =
    {
        "/health",
        "/install.md",
        "/.well-known/oauth-protected-resource",
        "/.well-known/oauth-authorization-server"
    };

    [Fact]
    public void Every_public_route_lands_in_a_bucket_or_is_unbounded_on_purpose()
    {
        var options = BridgeOptions.CreateDefault();
        options.Mobile.Enabled = true;

        foreach (var route in TunnelOriginAllowList.Routes(options))
        {
            var bucket = RateLimitMiddleware.BucketFor(route);
            if (UnboundedOnPurpose.Contains(route))
            {
                Assert.Null(bucket);
                continue;
            }

            Assert.True(bucket is not null, "route with no rate-limit bucket: " + route);
        }
    }

    [Fact]
    public void The_openai_door_is_limited_like_the_doors_it_mirrors()
    {
        // Same tools, same bucket. A door added without one is a door with no limit, and the limit is the only
        // thing that makes a flood cost the caller something.
        Assert.Equal("mcp", RateLimitMiddleware.BucketFor(Bridge.Mcp.Public.OpenAiToolsEndpoint.ToolsPath));
        Assert.Equal("mcp", RateLimitMiddleware.BucketFor(Bridge.Mcp.Public.OpenAiToolsEndpoint.CallPath));
    }

    [Fact]
    public void Every_route_that_reads_a_body_has_a_cap_and_the_caps_are_sane()
    {
        // Three doors that read what a caller sends: the phone's POSTs, the plain tool call, and the
        // OAuth JSON reader. A cap of zero would refuse everything; a cap near a megabyte on a page that
        // carries a note and a signature would be a cap in name only.
        var caps = new (string Route, long Bytes)[]
        {
            ("the phone page's POSTs", MobilePage.MaxBodyBytes),
            ("/tools/call", ToolCallEndpoint.MaxBodyBytes),
            ("/pair and /oauth/register", OAuthEndpoints.MaxJsonBytes)
        };

        foreach (var (route, bytes) in caps)
        {
            Assert.True(bytes > 0, route + " has no cap");
            Assert.True(bytes <= 1024 * 1024, route + " allows more than a megabyte");
        }

        // The phone's cap is the smallest on purpose: a note, a key and a signature are all tiny.
        Assert.True(MobilePage.MaxBodyBytes < ToolCallEndpoint.MaxBodyBytes);
    }

    [Theory]
    [InlineData("/m")]
    [InlineData("/m/state.json")]
    [InlineData("/m/statekey")]
    [InlineData("/m/approve/abc")]
    [InlineData("/m/pair")]
    [InlineData("/m/pair/ABCDEFGH")]
    [InlineData("/m/note")]
    public void Every_phone_path_is_counted_somewhere(string path)
        => Assert.Equal("mobile", RateLimitMiddleware.BucketFor(path));

    [Theory]
    [InlineData("/m/pair.js")]
    [InlineData("/m/sw.js")]
    [InlineData("/m/manifest.webmanifest")]
    [InlineData("/m/icon-192.png")]
    [InlineData("/m/icon-maskable-512.png")]
    public void The_pages_own_bytes_are_not_counted_against_the_phones_budget(string path)
        => Assert.Null(RateLimitMiddleware.BucketFor(path));

    [Fact]
    public void The_plainer_door_to_the_tools_is_counted_with_the_same_bucket()
    {
        Assert.Equal("mcp", RateLimitMiddleware.BucketFor("/mcp"));
        Assert.Equal("mcp", RateLimitMiddleware.BucketFor(ToolCallEndpoint.Path));
        Assert.Equal("mcp", RateLimitMiddleware.BucketFor(ToolCallEndpoint.Path + "/anything"));
    }
}
