using Bridge.Core.Runtime;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The card that answers "is it running, and what is it running". What has to hold: every row tells the truth for the
/// state it is given, and no row offers an action that cannot work in that state - a button that does nothing is how a
/// person learns to stop reading buttons.
/// </summary>
public sealed class ControlSurfaceTests
{
    private static ControlSnapshot Snapshot(bool online = true, bool host = true, bool tunnel = false,
        string url = "", bool phone = true, int sessions = 0, int paired = 0) =>
        new(online, host, tunnel, url, phone, sessions, paired);

    [Fact]
    public void A_bridge_that_is_not_running_says_what_can_be_done_about_it()
    {
        var withHost = ControlSurface.Bridge(Snapshot(online: false, host: true));
        Assert.Equal("not running", withHost.Value);
        Assert.Equal("Start it", withHost.Action);

        var withoutHost = ControlSurface.Bridge(Snapshot(online: false, host: false));
        Assert.Equal("not running", withoutHost.Value);
        Assert.Contains("Start menu", withoutHost.Detail);
        Assert.NotEqual("Start it", withoutHost.Action);
    }

    [Fact]
    public void A_running_bridge_is_never_offered_a_start()
    {
        var row = ControlSurface.Bridge(Snapshot());
        Assert.Equal("running", row.Value);
        Assert.DoesNotContain("Start", row.Action);
    }

    [Fact]
    public void The_tunnel_says_whether_this_machine_is_reachable_from_outside()
    {
        var off = ControlSurface.InternetAccess(Snapshot());
        Assert.Equal("off", off.Value);
        Assert.Contains("local network only", off.Detail);

        var on = ControlSurface.InternetAccess(Snapshot(tunnel: true, url: "https://abc123.ngrok-free.dev/m"));
        Assert.Equal("on", on.Value);
        Assert.Contains("abc123.ngrok-free.dev", on.Detail);
        Assert.Equal("Stop it", on.Action);
    }

    [Fact]
    public void Nothing_is_claimed_about_a_bridge_that_is_not_answering()
    {
        var snapshot = Snapshot(online: false, tunnel: true, url: "https://x.ngrok-free.dev");
        Assert.Equal("not known", ControlSurface.InternetAccess(snapshot).Value);
        Assert.Equal("not known", ControlSurface.PhonePage(snapshot).Value);
        Assert.Equal("not known", ControlSurface.Devices(snapshot).Value);
        Assert.Equal("", ControlSurface.InternetAccess(snapshot).Action);
    }

    [Fact]
    public void The_phone_and_the_devices_count_what_is_actually_there()
    {
        Assert.Equal("on, no phone", ControlSurface.PhonePage(Snapshot()).Value);
        Assert.Equal("one phone", ControlSurface.PhonePage(Snapshot(sessions: 1)).Value);
        Assert.Equal("3 phones", ControlSurface.PhonePage(Snapshot(sessions: 3)).Value);

        Assert.Equal("none", ControlSurface.Devices(Snapshot()).Value);
        Assert.Equal("one", ControlSurface.Devices(Snapshot(paired: 1)).Value);
        Assert.Equal("2 devices", ControlSurface.Devices(Snapshot(paired: 2)).Value);
    }

    [Fact]
    public void The_page_is_said_to_be_off_when_it_is_off()
    {
        var row = ControlSurface.PhonePage(Snapshot(phone: false));
        Assert.Equal("off", row.Value);
        Assert.Equal("", row.Action);
    }

    [Fact]
    public void The_rows_are_in_the_order_a_person_asks_the_questions()
    {
        var rows = ControlSurface.Rows(Snapshot());
        Assert.Equal(new[] { "The bridge", "Internet access", "The phone page", "Paired devices" },
            rows.Select(row => row.Label).ToArray());
    }
}
