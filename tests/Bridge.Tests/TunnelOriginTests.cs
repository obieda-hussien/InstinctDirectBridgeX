using Bridge.Mcp.Runtime;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The public address a phone is offered, and the one case that made this worth a rule of its own: the core is
/// restarting.
///
/// The tunnel client is the core's child, so a core that is not answering is not running a tunnel. The host's cached
/// view can still say "running" for a moment after the core goes, and a phone handed that address waits on a page that
/// will never load - worse than being handed the local-network address instead, which is what the page falls back to
/// when no tunnel address is offered.
/// </summary>
public sealed class TunnelOriginTests
{
    [Fact]
    public void An_address_is_offered_only_while_the_core_is_answering_and_says_the_tunnel_is_up()
    {
        Assert.Equal("https://quiet-hill.ngrok.app",
            TunnelState.TunnelOrigin(coreAnswered: true, running: true, publicUrl: "https://quiet-hill.ngrok.app"));

        // The case this rule exists for: the core is restarting. Nothing about the cached view is offered.
        Assert.Null(TunnelState.TunnelOrigin(coreAnswered: false, running: true, publicUrl: "https://quiet-hill.ngrok.app"));

        // The core answered and says the tunnel is down.
        Assert.Null(TunnelState.TunnelOrigin(coreAnswered: true, running: false, publicUrl: "https://quiet-hill.ngrok.app"));
        // Or says it is up with no address, which is a tunnel between states.
        Assert.Null(TunnelState.TunnelOrigin(coreAnswered: true, running: true, publicUrl: null));
        Assert.Null(TunnelState.TunnelOrigin(coreAnswered: true, running: true, publicUrl: "   "));
    }

    [Fact]
    public void A_core_that_exits_takes_the_tunnel_with_it_and_the_address_stops_being_offered()
    {
        // The tunnel client is the core's child: the kernel kills it when the core's job closes. So an exit is not the
        // "cannot vouch" case, it is the tunnel being gone - and the state has to say so rather than keep a cached
        // address that the install document and the phone page would go on offering.
        var state = new TunnelState();
        state.MarkStarted("https://quiet-hill.ngrok.app");
        Assert.True(state.IsRunning);
        Assert.Equal("https://quiet-hill.ngrok.app", TunnelState.TunnelOrigin(true, state.IsRunning, state.PublicUrl));

        state.MarkCoreGone(3);

        Assert.False(state.IsRunning);
        Assert.Null(state.PublicUrl);
        Assert.False(state.Reachable);
        Assert.Contains("exited", state.LastError ?? "");
        Assert.Contains("3", state.LastError ?? "");
        Assert.Null(TunnelState.TunnelOrigin(true, state.IsRunning, state.PublicUrl));
    }

    [Fact]
    public void The_address_loses_a_trailing_slash_so_the_page_path_is_not_doubled()
    {
        // The page is built as origin + "/m", and an address kept with its slash would ask for "//m".
        Assert.Equal("https://quiet-hill.ngrok.app",
            TunnelState.TunnelOrigin(coreAnswered: true, running: true, publicUrl: "https://quiet-hill.ngrok.app/"));
    }
}
