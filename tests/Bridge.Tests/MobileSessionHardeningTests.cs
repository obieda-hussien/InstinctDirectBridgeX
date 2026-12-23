using Bridge.Core.Configuration;
using Bridge.Core.Security;
using Bridge.Mcp.Public;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// A phone session used to be one cookie that lived for thirty days and never changed. Three things fix
/// that, and each of them is checked here the way an attacker would meet it: a token on its own is not a
/// session, an old token stops working, and the cookie carries the strongest prefix a browser offers.
/// </summary>
public sealed class MobileSessionHardeningTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "bridge-session-" + Guid.NewGuid().ToString("N")[..8]);

    public MobileSessionHardeningTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, true); } catch { }
    }

    private static HttpContext Context(string token, string? device, int port, bool https)
    {
        var context = new DefaultHttpContext();
        context.Connection.LocalPort = port;
        if (https) context.Request.Scheme = "https";
        var secure = MobilePage.SecureCookie(context, BridgeOptions.CreateDefault());
        context.Request.Headers.Cookie = MobilePage.CookieNameFor(secure) + "=" + token
            + (device is null ? "" : "; " + MobilePage.DeviceCookieNameFor(secure) + "=" + device);
        return context;
    }

    [Fact]
    public void A_session_lives_twelve_hours_and_not_thirty_days()
    {
        var now = DateTimeOffset.UtcNow;
        var session = MobileSessionStore.Create(_directory, "iPhone", 12, now);
        Assert.Equal(now.AddHours(12), session.ExpiresAt);
        Assert.NotNull(session.DeviceId);
    }

    [Fact]
    public void The_token_without_the_device_cookie_is_not_a_session()
    {
        var options = BridgeOptions.CreateDefault();
        options.DataDirectory = _directory;
        var now = DateTimeOffset.UtcNow;
        var session = MobileSessionStore.Create(_directory, "iPhone", 12, now);

        var withDevice = Context(session.Token, session.DeviceId, options.Server.Port, https: false);
        Assert.NotNull(MobilePage.SessionFor(withDevice, options, now));

        // The token alone: copied out of a log, a screenshot or another browser.
        var tokenOnly = Context(session.Token, null, options.Server.Port, https: false);
        Assert.Null(MobilePage.SessionFor(tokenOnly, options, now));

        // Somebody else's device id: still not this phone.
        var wrongDevice = Context(session.Token, "not-this-phone", options.Server.Port, https: false);
        Assert.Null(MobilePage.SessionFor(wrongDevice, options, now));
    }

    [Fact]
    public void An_old_token_stops_working_when_the_phone_rotates_it()
    {
        var now = DateTimeOffset.UtcNow;
        var session = MobileSessionStore.Create(_directory, "iPhone", 12, now);

        var rotated = MobileSessionStore.Rotate(_directory, session.Token, now.AddHours(2), minimumAge: TimeSpan.FromHours(1));
        Assert.NotNull(rotated);
        Assert.NotEqual(session.Token, rotated!.Token);

        // The token that leaked is dead; the one the phone holds works and its expiry moved out.
        Assert.Null(MobileSessionStore.Find(_directory, session.Token, now.AddHours(2)));
        var live = MobileSessionStore.Find(_directory, rotated.Token, now.AddHours(2));
        Assert.NotNull(live);
        Assert.Equal(now.AddHours(14), live!.ExpiresAt);
    }

    [Fact]
    public void A_fresh_session_is_not_rotated_on_every_request()
    {
        var now = DateTimeOffset.UtcNow;
        var session = MobileSessionStore.Create(_directory, "iPhone", 12, now);
        var same = MobileSessionStore.Rotate(_directory, session.Token, now.AddMinutes(5));
        Assert.Equal(session.Token, same!.Token);
    }

    [Fact]
    public void The_cookie_carries_the_host_prefix_only_where_a_browser_can_keep_it()
    {
        var options = BridgeOptions.CreateDefault();

        // Through the tunnel the browser is on https even though the hop into this process is loopback.
        var tunnelled = Context("t", "d", options.Tunnel.OriginPort, https: false);
        Assert.True(MobilePage.SecureCookie(tunnelled, options));
        Assert.StartsWith("__Host-", MobilePage.CookieNameFor(true));
        Assert.StartsWith("__Host-", MobilePage.DeviceCookieNameFor(true));

        // Plain loopback: a __Host- cookie would be refused outright, so the plain name is used there.
        var loopback = Context("t", "d", options.Server.Port, https: false);
        Assert.False(MobilePage.SecureCookie(loopback, options));
        Assert.Equal("bridge_mobile", MobilePage.CookieNameFor(false));
    }

    [Fact]
    public void Signing_out_every_phone_leaves_nothing_behind()
    {
        var now = DateTimeOffset.UtcNow;
        var first = MobileSessionStore.Create(_directory, "iPhone", 12, now);
        var second = MobileSessionStore.Create(_directory, "Android", 12, now);

        Assert.Equal(2, MobileSessionStore.RevokeAll(_directory));
        Assert.Null(MobileSessionStore.Find(_directory, first.Token, now));
        Assert.Null(MobileSessionStore.Find(_directory, second.Token, now));
    }
}
