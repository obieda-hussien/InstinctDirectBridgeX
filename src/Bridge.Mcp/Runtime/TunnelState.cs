namespace Bridge.Mcp.Runtime;

/// <summary>
/// What the dashboard, the phone page and the rate limiter need to know about the tunnel, in one place.
///
/// The tunnel itself is the core's now - the client, the kill-on-close guard, the health watch and the stop that is only
/// confirmed when the public address stops answering. This is the host's cached view of that answer: it is refreshed from
/// the core on every poll of /admin/tunnel and on both commands, and it is what the phone page reads when it decides
/// whether to offer the tunnel's address.
/// </summary>
public sealed class TunnelState
{
    private readonly object _gate = new();
    private bool _running;
    private string? _url;
    private DateTimeOffset? _startedAt;
    private string? _lastError;

    public bool IsRunning { get { lock (_gate) return _running; } }
    public string? PublicUrl { get { lock (_gate) return _url; } }
    public DateTimeOffset? StartedAt { get { lock (_gate) return _startedAt; } }
    public string? LastError { get { lock (_gate) return _lastError; } }

    public void MarkStarted(string url)
    {
        lock (_gate) { _running = true; _url = url; _startedAt = DateTimeOffset.UtcNow; _lastError = null; _reachable = true; }
    }

    public void MarkStopped(string? error = null)
    {
        lock (_gate) { _running = false; _url = null; _startedAt = null; _lastError = error; }
    }

    public void MarkError(string error)
    {
        lock (_gate) { _running = false; _url = null; _startedAt = null; _lastError = error; }
    }

    private bool _crashGuard = true;
    private bool _reachable = true;

    /// <summary>False when the client could not be placed in a kill-on-close job: a crash would leave it up.</summary>
    public bool CrashGuardActive { get { lock (_gate) return _crashGuard; } }

    /// <summary>False when the periodic check found the public address not answering.</summary>
    public bool Reachable { get { lock (_gate) return _reachable; } }

    public void SetCrashGuard(bool active) { lock (_gate) _crashGuard = active; }

    public void MarkReachable()
    {
        lock (_gate) { _reachable = true; }
    }

    public void MarkUnreachable(string reason)
    {
        lock (_gate) { _reachable = false; _lastError = reason; }
    }

    /// <summary>
    /// The core this host started has exited. The tunnel client was its child, so the tunnel is not running any more and
    /// no surface may keep offering its address - this is a fact rather than the "cannot vouch" case, and it is said as
    /// one so the window can name the reason instead of going quiet.
    /// </summary>
    public void MarkCoreGone(int? exitCode)
    {
        lock (_gate)
        {
            _running = false;
            _url = null;
            _startedAt = null;
            _reachable = false;
            _lastError = exitCode is null
                ? "the Rust core exited, and the tunnel it was running went with it"
                : "the Rust core exited (code " + exitCode + "), and the tunnel it was running went with it";
        }
    }

    /// <summary>
    /// The public address to offer a phone, or null.
    ///
    /// The rule, apart from the request so it can be driven at both ends: an address is offered only while the core is
    /// answering and says the tunnel is running. While the core is restarting nobody can vouch for the address - the
    /// tunnel client is the core's child and dies with it - and a phone handed a dead public address waits on a page
    /// that will never load, which is worse than being handed the local-network one instead.
    /// </summary>
    public static string? TunnelOrigin(bool coreAnswered, bool running, string? publicUrl)
    {
        if (!coreAnswered || !running || string.IsNullOrWhiteSpace(publicUrl)) return null;
        return publicUrl!.TrimEnd('/');
    }
}

/// <summary>
/// Runs the outbound tunnel client as a child process and owns its lifetime.
///
/// Outbound only: the bridge still binds 127.0.0.1 and nothing about how it listens changes. The
/// tunnel is the only thing that leaves the machine, and when it dies the bridge is simply
/// unreachable from outside while continuing to work locally.
///
/// The origin hop is verified, not skipped: the tunnel client is pointed at the bridge's own
/// certificate as its CA pool, and the certificate is issued as its own root so that works.
/// </summary>
