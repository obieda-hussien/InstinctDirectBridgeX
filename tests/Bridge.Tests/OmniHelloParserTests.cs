using Bridge.Mcp.Omni;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The sidecar handshake is one JSON line on stdout. These tests pin the contract from both sides: a real
/// hello parses, and everything that is not one returns null so the bridge keeps running.
/// </summary>
public sealed class OmniHelloParserTests
{
    private const string RealHello =
        "{\"kind\":\"hello\",\"peerId\":\"bridge-test-pc\",\"fingerprint\":\"ab12cd34ef56\",\"port\":49371," +
        "\"protocolVersion\":2,\"capabilities\":[\"desktop.status\",\"desktop.tools\"]}";

    [Fact]
    public void A_real_hello_line_parses_into_identity_and_capabilities()
    {
        var hello = OmniHelloParser.TryParse(RealHello);

        Assert.NotNull(hello);
        Assert.Equal("bridge-test-pc", hello!.PeerId);
        Assert.Equal("ab12cd34ef56", hello.Fingerprint);
        Assert.Equal(49371, hello.Port);
        Assert.Equal(2, hello.ProtocolVersion);
        Assert.Equal(new[] { "desktop.status", "desktop.tools" }, hello.Capabilities);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json at all")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"kind\":\"error\",\"message\":\"boom\"}")]
    [InlineData("{\"kind\":\"hello\"}")]
    public void Anything_that_is_not_a_hello_returns_null_instead_of_throwing(string? line)
    {
        Assert.Null(OmniHelloParser.TryParse(line));
    }

    [Fact]
    public void A_hello_without_capabilities_still_yields_an_identity()
    {
        var hello = OmniHelloParser.TryParse(
            "{\"kind\":\"hello\",\"peerId\":\"p\",\"fingerprint\":\"ff\",\"port\":1,\"protocolVersion\":2}");

        Assert.NotNull(hello);
        Assert.Empty(hello!.Capabilities);
    }

    [Fact]
    public void The_unavailable_state_always_names_a_reason()
    {
        var state = OmniSidecarState.Unavailable("the OmniLink sidecar is not installed");

        Assert.Equal("unavailable", state.Status);
        Assert.False(string.IsNullOrWhiteSpace(state.Reason));
        Assert.Null(state.Fingerprint);
    }
}

/// <summary>
/// The bind guard. A listener that answers on a public address, or on every interface, is the failure
/// mode that matters, so it is a refusal with a reason rather than a warning in a log nobody reads.
/// </summary>
public sealed class OmniBindGuardTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.9")]
    [InlineData("172.31.255.1")]
    [InlineData("192.168.1.20")]
    [InlineData("169.254.10.1")]
    public void Private_and_loopback_addresses_are_allowed(string bind)
    {
        Assert.True(OmniSidecarHost.TryValidateBind(bind, out _), bind + " should be allowed");
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("*")]
    [InlineData("8.8.8.8")]
    [InlineData("172.32.0.1")]
    [InlineData("203.0.113.7")]
    [InlineData("not-an-ip")]
    [InlineData("")]
    public void Wildcards_and_public_addresses_are_refused_with_a_reason(string bind)
    {
        Assert.False(OmniSidecarHost.TryValidateBind(bind, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }
}
