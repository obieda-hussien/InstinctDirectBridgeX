using System.Collections.Concurrent;

namespace Bridge.Mcp.Security;

/// <summary>
/// Per-source fixed-window rate limiting with a failure lockout, for the endpoints that become
/// reachable from the internet once the tunnel is up.
///
/// The pairing code is 72 bits and single use, so guessing it is not the realistic attack. What this
/// stops is the realistic one: a public address getting scanned, hammered, or used to exhaust the
/// host's CPU and connection slots. Limits are deliberately generous for a human and hostile to a
/// script.
///
/// Numbers, and why:
///   /pair            5 attempts per minute, lockout 15 minutes after 10 failed redemptions.
///                    A person pairs once. Ten failures means a script, not a typo.
///   /oauth/register  10 per minute. Registration is free and stateless, so this is purely anti-flood.
///   /oauth/token     20 per minute. A client refreshes hourly; a loop refreshing per second is a bug
///                    or an attack.
///   /admin           300 per minute. The dashboard polls every 3 seconds and one refresh is several
///                    calls (status, profile, tunnel, and the lists), so a single window legitimately
///                    reaches roughly 60 a minute now that the lists refresh every fifth tick; 300
///                    leaves room for several windows and a person clicking. The first value was 120,
///                    which one window plus a scripted probe exceeded - found by the Windows dashboard
///                    probe, not by reasoning.
/// Windows are per source address and are dropped when they go quiet, so the table cannot grow without
/// bound from a scan.
/// </summary>
public sealed class RateLimiter
{
    private sealed class Window
    {
        public long Count;
        public DateTime WindowStart;
        public int Failures;
        public DateTime? LockedUntil;
        public DateTime LastSeen;
    }

    private readonly ConcurrentDictionary<string, Window> _windows = new();
    private readonly TimeProvider _clock;

    public RateLimiter(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    public sealed record Decision(bool Allowed, int RetryAfterSeconds, string? Reason)
    {
        public static readonly Decision Allow = new(true, 0, null);
    }

    public Decision Check(string bucket, string source, int perMinute, int lockoutAfterFailures = 0,
        int lockoutMinutes = 0)
    {
        var key = bucket + "|" + source;
        var now = _clock.GetUtcNow().UtcDateTime;
        var window = _windows.GetOrAdd(key, _ => new Window { WindowStart = now, LastSeen = now });
        lock (window)
        {
            window.LastSeen = now;
            if (window.LockedUntil is { } locked && locked > now)
                return new Decision(false, (int)Math.Ceiling((locked - now).TotalSeconds),
                    "too many failures from this address; locked out for " + (int)Math.Ceiling((locked - now).TotalMinutes) + " more minutes");

            if (now - window.WindowStart >= TimeSpan.FromMinutes(1))
            {
                window.WindowStart = now;
                window.Count = 0;
            }

            window.Count++;
            if (window.Count > perMinute)
            {
                var retry = (int)Math.Ceiling(60 - (now - window.WindowStart).TotalSeconds);
                return new Decision(false, Math.Max(1, retry), "rate limit exceeded for " + bucket);
            }
        }
        return Decision.Allow;
    }

    /// <summary>Called after a request that failed for an authentication reason.</summary>
    public void RecordFailure(string bucket, string source, int lockoutAfterFailures, int lockoutMinutes)
    {
        if (lockoutAfterFailures <= 0) return;
        var key = bucket + "|" + source;
        var now = _clock.GetUtcNow().UtcDateTime;
        var window = _windows.GetOrAdd(key, _ => new Window { WindowStart = now, LastSeen = now });
        lock (window)
        {
            window.Failures++;
            window.LastSeen = now;
            if (window.Failures >= lockoutAfterFailures && lockoutMinutes > 0)
            {
                window.LockedUntil = now.AddMinutes(lockoutMinutes);
                window.Failures = 0;
            }
        }
    }

    public void RecordSuccess(string bucket, string source)
    {
        var key = bucket + "|" + source;
        if (!_windows.TryGetValue(key, out var window)) return;
        lock (window) { window.Failures = 0; }
    }

    /// <summary>Drops windows that have been quiet for an hour. Called periodically, not per request.</summary>
    public int Sweep(TimeSpan? olderThan = null)
    {
        var cutoff = _clock.GetUtcNow().UtcDateTime - (olderThan ?? TimeSpan.FromHours(1));
        var removed = 0;
        foreach (var pair in _windows)
        {
            if (pair.Value.LastSeen < cutoff && _windows.TryRemove(pair.Key, out _)) removed++;
        }
        return removed;
    }

    public int TrackedSources => _windows.Count;
}
