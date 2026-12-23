using Bridge.Core.Configuration;
using Bridge.Mcp.Public;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The phone's session cookie has to be Secure whenever the browser is on https - and a phone that
/// paired through the tunnel is on https even though the hop into this process is plain loopback,
/// because the provider terminates TLS. Reading only Request.IsHttps left every tunnel-paired phone
/// with a cookie that could be sent over plain http to the same host.
/// </summary>
public sealed class MobileCookieTests
{
    private static HttpContext Context(int localPort, bool https)
    {
        var context = new DefaultHttpContext();
        context.Connection.LocalPort = localPort;
        if (https) context.Request.Scheme = "https";
        return context;
    }

    [Fact]
    public void A_phone_that_paired_over_the_tunnel_gets_a_secure_cookie()
    {
        var options = BridgeOptions.CreateDefault();
        Assert.True(MobilePage.SecureCookie(Context(options.Tunnel.OriginPort, https: false), options));
    }

    [Fact]
    public void A_phone_on_the_loopback_port_is_not_forced_into_a_cookie_it_cannot_send()
    {
        var options = BridgeOptions.CreateDefault();
        // The owner's own browser on http://127.0.0.1: the cookie is still HttpOnly and SameSite=Strict,
        // and marking it Secure here would make the page unusable over plain loopback.
        Assert.False(MobilePage.SecureCookie(Context(options.Server.Port, https: false), options));
    }

    [Fact]
    public void Https_is_secure_wherever_it_arrives()
    {
        var options = BridgeOptions.CreateDefault();
        Assert.True(MobilePage.SecureCookie(Context(options.Server.Port, https: true), options));
    }
}
