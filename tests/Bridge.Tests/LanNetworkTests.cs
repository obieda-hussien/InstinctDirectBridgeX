using System.Net;
using Bridge.Core.Configuration;
using Bridge.Mcp.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The phone's own door on the local network. Three things have to hold, and each of them is the difference
/// between a path the owner can use and a port he should not have open: the address he is given is one a
/// phone can actually reach, the port answers the phone page and nothing else, and only this machine's own
/// network gets an answer at all.
/// </summary>
public sealed class LanNetworkTests
{
    [Theory]
    [InlineData("10.0.0.4", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("192.168.1.7", true)]
    [InlineData("100.101.102.103", true)]
    [InlineData("172.15.0.1", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.169.1.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("127.0.0.1", false)]
    public void OnlyPrivateAddressesAreOfferedToAPhone(string address, bool expected) =>
        Assert.Equal(expected, LanNetwork.IsPrivate(IPAddress.Parse(address)));

    [Fact]
    public void ThePortAnswersThePhonePageAndNothingElse()
    {
        var options = BridgeOptions.CreateDefault();
        Assert.True(LanNetwork.AllowsLanRoute(options, "/"));
        Assert.True(LanNetwork.AllowsLanRoute(options, "/m"));
        Assert.True(LanNetwork.AllowsLanRoute(options, "/m/pair"));
        Assert.True(LanNetwork.AllowsLanRoute(options, "/m/state.json"));
        Assert.True(LanNetwork.AllowsLanRoute(options, "/m/icon-192.png"));

        // The MCP endpoint is the one a plain string prefix would let through, and it is the last thing that
        // should answer on a port the WiFi can reach.
        Assert.False(LanNetwork.AllowsLanRoute(options, "/mcp"));
        Assert.False(LanNetwork.AllowsLanRoute(options, "/admin/mobile"));
        Assert.False(LanNetwork.AllowsLanRoute(options, "/health"));
        // The setup document is the one path on this port meant for a client rather than a phone: an agent on
        // this network has to be able to read it, and it carries no secret.
        Assert.True(LanNetwork.AllowsLanRoute(options, "/install.md"));
        Assert.False(LanNetwork.AllowsLanRoute(options, "/pair"));
    }

    [Fact]
    public void TheAddressItHandsOutIsThePageOnThePhonePort()
    {
        var options = BridgeOptions.CreateDefault();
        Assert.Equal(8788, options.Mobile.LanPort);
        Assert.True(options.Mobile.LanEnabled);

        var url = LanNetwork.Url(options);
        if (url is null)
        {
            // A build machine with no private address has no LAN path to offer, and the dashboard says so
            // rather than showing an address that goes nowhere.
            Assert.Null(LanNetwork.PageUrl(options));
            return;
        }

        var parsed = new Uri(url);
        // https when the bridge has a certificate: a browser only offers WebCrypto, service workers and a
        // secure cookie on a secure origin, and the page is built on all three.
        Assert.Equal(options.Server.RequireHttps ? "https" : "http", parsed.Scheme);
        Assert.Equal(options.Mobile.LanPort, parsed.Port);
        Assert.True(LanNetwork.IsPrivate(IPAddress.Parse(parsed.Host)), url);
        Assert.Equal(url + "/m", LanNetwork.PageUrl(options));
    }

    [Fact]
    public void ThisMachineCountsAsItsOwnNetworkAndTheInternetDoesNot()
    {
        // Loopback is the machine talking to itself, which is how the page is exercised on a build machine.
        Assert.True(LanNetwork.OnThisNetwork(IPAddress.Loopback, IPAddress.Loopback));
        Assert.True(LanNetwork.OnThisNetwork(IPAddress.Parse("10.0.0.5"), IPAddress.Loopback));

        var address = LanNetwork.Address();
        if (address is not null)
        {
            // The machine's own address is on the machine's own network, whoever is asking.
            Assert.True(LanNetwork.OnThisNetwork(address, address));
            Assert.False(LanNetwork.OnThisNetwork(address, IPAddress.Parse("8.8.8.8")));
        }

        // A request that arrived on a public address is not from this network, however it got here.
        Assert.False(LanNetwork.OnThisNetwork(IPAddress.Parse("8.8.8.8"), IPAddress.Parse("8.8.8.8")));
        // And a request with no address at all is refused rather than assumed.
        Assert.False(LanNetwork.OnThisNetwork(null, IPAddress.Parse("10.0.0.5")));
        Assert.False(LanNetwork.OnThisNetwork(IPAddress.Parse("10.0.0.5"), null));
    }

    [Fact]
    public void TheTunnelIsNotTheAddressAPhoneOnThisWifiIsGiven()
    {
        // The status the dashboard reads puts the local network first and the tunnel second. It is a
        // decision made in one place, so it can be read in one place: no tunnel is running here, and the
        // origin is still a local address rather than loopback, because loopback is useless to a phone.
        var options = BridgeOptions.CreateDefault();
        options.Mobile.Enabled = true;
        var origin = LanNetwork.Url(options);
        if (origin is null) return;

        Assert.StartsWith(options.Server.RequireHttps ? "https://" : "http://", origin);
        Assert.DoesNotContain("127.0.0.1", origin);
        Assert.DoesNotContain("localhost", origin);
    }
}
