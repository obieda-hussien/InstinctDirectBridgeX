using System.Net;
using Bridge.Mcp.Security;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The consent gate. A client can register itself and post decision=approve, but a code is only issued
/// when the decision came from the machine itself and carried the token the bridge set on the page it
/// served. These tests fail if the gate is ever opened to a request that arrived through the tunnel.
/// </summary>
public sealed class OwnerConsentTests
{
    private static DefaultHttpContext OnTheMachine()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        return context;
    }

    private static OAuthEndpoints.Consent NewConsent() => OAuthEndpoints.ConsentStore.Create(
        "bridge-test", "http://127.0.0.1:9999/callback", "challenge", "S256", "bridge", "state-1");

    [Fact]
    public void ARequestFromTheMachineMayApprove()
    {
        Assert.True(OAuthEndpoints.IsLocalDirect(OnTheMachine().Request));
    }

    [Fact]
    public void ARequestThroughTheTunnelMayNotApprove()
    {
        // The tunnel client connects from loopback, so the forwarding header is what tells a visitor
        // apart from the owner. ngrok sets X-Forwarded-For; Cloudflare sets CF-Connecting-IP.
        var ngrok = OnTheMachine();
        ngrok.Request.Headers["X-Forwarded-For"] = "203.0.113.9";
        Assert.False(OAuthEndpoints.IsLocalDirect(ngrok.Request));

        var cloudflare = OnTheMachine();
        cloudflare.Request.Headers["CF-Connecting-IP"] = "203.0.113.9";
        Assert.False(OAuthEndpoints.IsLocalDirect(cloudflare.Request));
    }

    [Fact]
    public void ARequestFromAnotherAddressMayNotApprove()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.20");
        Assert.False(OAuthEndpoints.IsLocalDirect(context.Request));
    }

    [Fact]
    public void AnUnknownOrMissingRequestIsNeverApproved()
    {
        Assert.Null(OAuthEndpoints.ConsentStore.Find(""));
        Assert.Null(OAuthEndpoints.ConsentStore.Find("not-a-real-request"));
    }

    [Fact]
    public void AConsentIsOneTimeAndCarriesItsOwnToken()
    {
        var consent = NewConsent();
        Assert.NotNull(OAuthEndpoints.ConsentStore.Find(consent.RequestId));
        Assert.NotEqual(consent.Csrf, NewConsent().Csrf);

        OAuthEndpoints.ConsentStore.Remove(consent.RequestId);
        Assert.Null(OAuthEndpoints.ConsentStore.Find(consent.RequestId));
    }

    [Fact]
    public void TheDoubleSubmitTokenMustMatchTheRecord()
    {
        var consent = NewConsent();
        var other = NewConsent().Csrf;

        Assert.True(OAuthEndpoints.FixedEquals(consent.Csrf, consent.Csrf));
        Assert.False(OAuthEndpoints.FixedEquals(consent.Csrf, other));
        Assert.False(OAuthEndpoints.FixedEquals(consent.Csrf, ""));
    }
}

/// <summary>
/// Two approvals arriving at the same instant must not both turn one pending consent into a code.
/// </summary>
public sealed class ConsentConsumptionTests
{
    [Fact]
    public void Exactly_one_of_many_concurrent_approvals_wins()
    {
        var consent = Bridge.Mcp.Security.OAuthEndpoints.ConsentStore.Create(
            "bridge-test", "http://127.0.0.1:9999/cb", "challenge", "S256", "bridge", "xyz");

        var winners = 0;
        var threads = Enumerable.Range(0, 16).Select(_ => new Thread(() =>
        {
            if (Bridge.Mcp.Security.OAuthEndpoints.ConsentStore.Take(consent.RequestId) is not null)
                Interlocked.Increment(ref winners);
        })).ToList();

        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());

        Assert.Equal(1, winners);
    }

    [Fact]
    public void A_consumed_consent_cannot_be_taken_twice()
    {
        var consent = Bridge.Mcp.Security.OAuthEndpoints.ConsentStore.Create(
            "bridge-test", "http://127.0.0.1:9999/cb", "challenge", "S256", "bridge", "xyz");
        Assert.NotNull(Bridge.Mcp.Security.OAuthEndpoints.ConsentStore.Take(consent.RequestId));
        Assert.Null(Bridge.Mcp.Security.OAuthEndpoints.ConsentStore.Take(consent.RequestId));
    }
}
