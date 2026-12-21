using Bridge.Engines;
using Xunit;

namespace Bridge.Tests;

public sealed class SessionPolicyTests
{
    [Fact]
    public void NormalInteractiveSessionIsAvailable()
    {
        var state = SessionPolicy.Evaluate(1, 1, "abboudi", false, true, false);
        Assert.Equal(DesktopAvailability.Available, state.Availability);
        Assert.True(state.CanAutomateDesktop);
        Assert.Contains("session 1", state.Reason);
    }

    [Fact]
    public void SessionZeroIsNeverUsableForGuiWork()
    {
        var state = SessionPolicy.Evaluate(0, 1, "SYSTEM", false, true, true);
        Assert.Equal(DesktopAvailability.SessionZero, state.Availability);
        Assert.False(state.CanAutomateDesktop);
        Assert.Contains("session 0", state.Reason);
    }

    [Fact]
    public void ServiceHostFlagAloneBlocksAutomation()
    {
        var state = SessionPolicy.Evaluate(2, 1, "abboudi", false, true, isServiceHost: true);
        Assert.Equal(DesktopAvailability.SessionZero, state.Availability);
        Assert.False(state.CanAutomateDesktop);
    }

    [Fact]
    public void LockedSessionIsRefused()
    {
        var state = SessionPolicy.Evaluate(1, 1, "abboudi", locked: true, connected: true, isServiceHost: false);
        Assert.Equal(DesktopAvailability.Locked, state.Availability);
        Assert.False(state.CanAutomateDesktop);
        Assert.Contains("locked", state.Reason);
    }

    [Fact]
    public void DisconnectedSessionIsRefused()
    {
        var state = SessionPolicy.Evaluate(3, 1, "abboudi", locked: false, connected: false, isServiceHost: false);
        Assert.Equal(DesktopAvailability.Disconnected, state.Availability);
        Assert.False(state.CanAutomateDesktop);
    }

    [Fact]
    public void NoLoggedOnUserIsRefused()
    {
        var state = SessionPolicy.Evaluate(1, 1, null, false, true, false);
        Assert.Equal(DesktopAvailability.NoInteractiveUser, state.Availability);
        Assert.False(state.CanAutomateDesktop);
    }

    [Fact]
    public void DifferentSessionIsAllowedButExplainsItself()
    {
        var state = SessionPolicy.Evaluate(2, 1, "abboudi", false, true, false);
        Assert.Equal(DesktopAvailability.DifferentSession, state.Availability);
        Assert.True(state.CanAutomateDesktop);
        Assert.Contains("console session is 1", state.Reason);
    }

    [Fact]
    public void LockedTakesPrecedenceOverDifferentSession()
    {
        var state = SessionPolicy.Evaluate(2, 1, "abboudi", locked: true, connected: true, isServiceHost: false);
        Assert.Equal(DesktopAvailability.Locked, state.Availability);
        Assert.False(state.CanAutomateDesktop);
    }

    [Fact]
    public void StateCarriesTheLastObservedEvent()
    {
        var state = SessionPolicy.Evaluate(1, 1, "abboudi", false, true, false,
            lastEvent: "session_switch:SessionLock", lastEventAt: "2026-12-21T15:00:00Z");
        Assert.Equal("session_switch:SessionLock", state.LastEvent);
        Assert.Equal("2026-12-21T15:00:00Z", state.LastEventAt);
        Assert.False(string.IsNullOrWhiteSpace(state.ObservedAt));
    }
}
