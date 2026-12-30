using Microsoft.AspNetCore.Http;
using System.Net;
using Bridge.Core.Configuration;
using Bridge.Mcp.Public;
using Bridge.Mcp.Runtime;

namespace Bridge.Mcp.Security;

/// <summary>
/// Applies the rate limits to the routes that are reachable once the tunnel is up. Runs before
/// authentication so a flood never reaches the token check, and reports 429 with Retry-After so a
/// well-behaved client backs off instead of hammering.
/// </summary>
public sealed class RateLimitMiddleware
{
    private readonly RequestDelegate _next;
    private readonly RateLimiter _limiter;
    private readonly RateLimitOptions _options;
    private readonly TunnelState _tunnel;

    public RateLimitMiddleware(RequestDelegate next, RateLimiter limiter, RateLimitOptions options,
        TunnelState tunnel)
    {
        _next = next;
        _limiter = limiter;
        _options = options;
        _tunnel = tunnel;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";
        var bucket = Bucket(path);
        if (bucket is null)
        {
            await _next(context);
            return;
        }

        // The phone page is counted per device, not per address: a phone on mobile data shares its
        // address with everything else behind the carrier's NAT, and through a tunnel every request
        // arrives from the same loopback hop, so an address is the wrong key for "how busy is this phone".
        var source = bucket == "mobile" ? MobileSource(context) : Source(context);
        var (perMinute, lockoutAfter, lockoutMinutes) = Limits(bucket);
        var decision = _limiter.Check(bucket, source, perMinute, lockoutAfter, lockoutMinutes);
        if (!decision.Allowed)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers["Retry-After"] = decision.RetryAfterSeconds.ToString();
            await context.Response.WriteAsJsonAsync(new { error = "rate_limited", detail = decision.Reason });
            return;
        }

        await _next(context);

        // A 400 or 401 from the pairing and token routes counts toward the lockout.
        if (context.Response.StatusCode is 400 or 401 or 403 && bucket is "pair" or "token")
            _limiter.RecordFailure(bucket, source, lockoutAfter, lockoutMinutes);
        else if (context.Response.StatusCode < 400)
            _limiter.RecordSuccess(bucket, source);
    }

    /// <summary>Which limit a path is counted against. Public so a test can pin the mapping.</summary>
    public static string? BucketFor(string path) => Bucket(path);

    private static string? Bucket(string path)
    {
        if (path.StartsWith("/pair", StringComparison.OrdinalIgnoreCase)) return "pair";
        if (path.StartsWith("/oauth/register", StringComparison.OrdinalIgnoreCase)) return "register";
        if (path.StartsWith("/oauth/authorize", StringComparison.OrdinalIgnoreCase)) return "authorize";
        if (path.StartsWith("/oauth/token", StringComparison.OrdinalIgnoreCase)) return "token";
        if (path.StartsWith("/admin", StringComparison.OrdinalIgnoreCase)) return "admin";
        if (path.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase)) return "mcp";
        // The plain-HTTP door to the same tools. The document said this was limited with /mcp while the
        // code quietly let it through unlimited, which is the kind of gap that only shows up when someone
        // reads the two side by side.
        if (path.StartsWith("/tools/call", StringComparison.OrdinalIgnoreCase)) return "mcp";
        // The OpenAI pair is the same tools through another spelling, so it is the same bucket. A door added
        // without a bucket is a door with no limit, and the limit is the only thing that makes a flood cost the
        // caller something.
        if (path.StartsWith(Public.OpenAiToolsEndpoint.ToolsPath, StringComparison.OrdinalIgnoreCase)) return "mcp";
        if (path.StartsWith(Public.OpenAiToolsEndpoint.CallPath, StringComparison.OrdinalIgnoreCase)) return "mcp";
        // The phone page had no bucket at all: it fell through to "no limit", and its approve route does an
        // ECDSA verification per call. The page polls while it is open, so the number is generous and the
        // point is only that a flood is bounded at all.
        // The bare host is the phone page's front door: a redirect to /m, and nothing else. It shares the
        // page's bucket so that a flood against the address printed in a chat is bounded like the page.
        if (path == "/") return "mobile";
        if (path.StartsWith("/m", StringComparison.OrdinalIgnoreCase))
            return IsMobileAsset(path) ? null : "mobile";
        return null;
    }

    /// <summary>
    /// The page's own bytes: the script, the worker, the manifest, the icons. They carry no session, no
    /// crypto and no database read, and a phone that installs the page asks for all of them at once plus
    /// every time the launcher refreshes it. Counting them against the same window as the poll is how a
    /// normal first visit ends in 429.
    /// </summary>
    private static readonly string[] MobileAssets =
    {
        MobilePage.ScriptPath, MobilePage.PairScanScriptPath, MobilePage.ServiceWorkerPath, MobilePage.ManifestPath
    };

    private static bool IsMobileAsset(string path) =>
        MobileAssets.Contains(path, StringComparer.OrdinalIgnoreCase)
        || path.StartsWith(MobilePage.Path + "/icon-", StringComparison.OrdinalIgnoreCase);

    private (int PerMinute, int LockoutAfter, int LockoutMinutes) Limits(string bucket) => bucket switch
    {
        "pair" => (_options.PairPerMinute, _options.PairLockoutAfterFailures, _options.PairLockoutMinutes),
        "register" => (_options.RegisterPerMinute, 0, 0),
        "authorize" => (_options.AuthorizePerMinute, 0, 0),
        "token" => (_options.TokenPerMinute, _options.TokenLockoutAfterFailures, _options.TokenLockoutMinutes),
        "admin" => (_options.AdminPerMinute, 0, 0),
        "mobile" => (_options.MobilePerMinute, 0, 0),
        _ => (_options.McpPerMinute, 0, 0)
    };

    /// <summary>
    /// Which device a phone request counts against: the device cookie the session is bound to, so two
    /// phones behind one address do not share a window, and one phone reloading does not look like a
    /// flood from an address. The value is an opaque id and is never logged.
    /// </summary>
    private static string MobileSource(HttpContext context)
    {
        foreach (var name in new[] { MobilePage.DeviceCookieNameFor(secure: true), MobilePage.DeviceCookieNameFor(secure: false) })
        {
            var value = context.Request.Cookies[name];
            if (!string.IsNullOrWhiteSpace(value)) return "device:" + value;
        }
        return "anonymous";
    }

    /// <summary>
    /// The source address to count against. Behind the tunnel every connection arrives from the
    /// tunnel client on loopback, so the real address comes from a forwarding header - and that header
    /// is only believed when the connection really is the local tunnel, because otherwise any client
    /// could pick its own bucket by lying about its address.
    /// </summary>
    private string Source(HttpContext context)
        => SourceFor(context.Connection.RemoteIpAddress,
            header => context.Request.Headers[header].ToString(), _tunnel.IsRunning);

    /// <summary>
    /// Which source a request counts against.
    ///
    /// Behind a tunnel every connection arrives from the tunnel agent on loopback, so the real address is
    /// in a header the provider sets. They are only believed when the connection really is the loopback
    /// hop and the tunnel is actually running: otherwise any local client could pick its own bucket by
    /// lying about its address.
    ///
    /// Order and position both matter. X-Real-IP wins when present, because a single-valued header is what
    /// the edge itself sets. Otherwise the LAST entry of X-Forwarded-For is used: a client can send its
    /// own X-Forwarded-For and every hop appends to it, so the first entry is whatever the caller chose to
    /// claim while the last was written by the hop nearest to us. CF-Connecting-IP is the last fallback. A
    /// forwarded address is prefixed so it can never collide with the loopback bucket.
    /// </summary>
    public static string SourceFor(IPAddress? remote, Func<string, string?> header, bool tunnelRunning)
    {
        var loopback = remote is not null && IPAddress.IsLoopback(remote);
        if (loopback && tunnelRunning)
        {
            var realIp = header("X-Real-IP");
            if (!string.IsNullOrWhiteSpace(realIp)) return "tunnel:" + realIp.Trim();

            var forwardedFor = header("X-Forwarded-For");
            if (!string.IsNullOrWhiteSpace(forwardedFor))
            {
                var entries = forwardedFor.Split(',', StringSplitOptions.RemoveEmptyEntries);
                for (var index = entries.Length - 1; index >= 0; index--)
                {
                    var candidate = entries[index].Trim();
                    if (candidate.Length > 0) return "tunnel:" + candidate;
                }
            }

            var cloudflare = header("CF-Connecting-IP");
            if (!string.IsNullOrWhiteSpace(cloudflare)) return "tunnel:" + cloudflare.Trim();
        }
        return remote?.ToString() ?? "unknown";
    }


}

