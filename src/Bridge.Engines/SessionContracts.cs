namespace Bridge.Engines;

public enum DesktopAvailability
{
    Available,
    SessionZero,
    NoInteractiveUser,
    Locked,
    Disconnected,
    DifferentSession
}

public sealed record DesktopSessionState(
    int SessionId,
    int ActiveConsoleSessionId,
    string UserName,
    bool Locked,
    bool Connected,
    bool IsServiceHost,
    DesktopAvailability Availability,
    string Reason,
    string ObservedAt,
    string? LastEvent,
    string? LastEventAt)
{
    public bool CanAutomateDesktop => Availability is DesktopAvailability.Available or DesktopAvailability.DifferentSession;
}

/// <summary>
/// Decides whether GUI automation may run at all. Pure logic so the rules are unit-testable off Windows,
/// and strict on purpose: a locked or session-0 host must never look like a working desktop.
/// </summary>
public static class SessionPolicy
{
    public static DesktopSessionState Evaluate(
        int sessionId,
        int activeConsoleSessionId,
        string? userName,
        bool locked,
        bool connected,
        bool isServiceHost,
        string? lastEvent = null,
        string? lastEventAt = null,
        DateTimeOffset? now = null)
    {
        var observed = (now ?? DateTimeOffset.UtcNow).ToString("O");
        var user = userName ?? "";

        DesktopAvailability availability;
        string reason;

        if (isServiceHost || sessionId == 0)
        {
            availability = DesktopAvailability.SessionZero;
            reason = "the bridge is running in session 0, which has no interactive desktop; GUI automation is impossible there";
        }
        else if (string.IsNullOrWhiteSpace(user))
        {
            availability = DesktopAvailability.NoInteractiveUser;
            reason = "no interactive user is logged on in session " + sessionId;
        }
        else if (!connected)
        {
            availability = DesktopAvailability.Disconnected;
            reason = "session " + sessionId + " for " + user + " is disconnected; screenshots and input would not reach a real desktop";
        }
        else if (locked)
        {
            availability = DesktopAvailability.Locked;
            reason = "session " + sessionId + " is locked; screenshots would be black and input would go nowhere";
        }
        else if (activeConsoleSessionId != 0 && sessionId != activeConsoleSessionId)
        {
            availability = DesktopAvailability.DifferentSession;
            reason = "the bridge runs in session " + sessionId + " while the console session is " + activeConsoleSessionId +
                     "; automation targets the bridge's own session";
        }
        else
        {
            availability = DesktopAvailability.Available;
            reason = "interactive desktop available in session " + sessionId + " for " + user;
        }

        return new DesktopSessionState(sessionId, activeConsoleSessionId, user, locked, connected, isServiceHost,
            availability, reason, observed, lastEvent, lastEventAt);
    }
}
