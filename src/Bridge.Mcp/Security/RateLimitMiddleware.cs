using Microsoft.AspNetCore.Http;
using System.Net;
using Bridge.Core.Configuration;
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

        var source = Source(context);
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

    private static string? Bucket(string path)
    {
        if (path.StartsWith("/pair", StringComparison.OrdinalIgnoreCase)) return "pair";
        if (path.StartsWith("/oauth/register", StringComparison.OrdinalIgnoreCase)) return "register";
        if (path.StartsWith("/oauth/authorize", StringComparison.OrdinalIgnoreCase)) return "authorize";
        if (path.StartsWith("/oauth/token", StringComparison.OrdinalIgnoreCase)) return "token";
        if (path.StartsWith("/admin", StringComparison.OrdinalIgnoreCase)) return "admin";
        if (path.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase)) return "mcp";
        return null;
    }

    private (int PerMinute, int LockoutAfter, int LockoutMinutes) Limits(string bucket) => bucket switch
    {
        "pair" => (_options.PairPerMinute, _options.PairLockoutAfterFailures, _options.PairLockoutMinutes),
        "register" => (_options.RegisterPerMinute, 0, 0),
        "authorize" => (_options.AuthorizePerMinute, 10, 5),
        "token" => (_options.TokenPerMinute, _options.TokenLockoutAfterFailures, _options.TokenLockoutMinutes),
        "admin" => (_options.AdminPerMinute, 0, 0),
        _ => (_options.McpPerMinute, 0, 0)
    };

    /// <summary>
    /// The source address to count against. Behind the tunnel every connection arrives from the
    /// tunnel client on loopback, so the real address comes from the header cloudflared sets - and
    /// that header is only believed when the connection really is the local tunnel, because otherwise
    /// any client could pick its own bucket by lying about its address.
    /// </summary>
    private string Source(HttpContext context)
        => SourceFor(context.Connection.RemoteIpAddress,
            header => context.Request.Headers[header].ToString(), _tunnel.IsRunning);

    /// <summary>
    /// Which source a request counts against.
    ///
    /// Behind a tunnel every connection arrives from the tunnel agent on loopback, so the real address is
    /// in a header the provider sets. ngrok sets X-Forwarded-For, Cloudflare sets CF-Connecting-IP, and
    /// X-Real-IP is the other common one - all three are honoured, in that order. They are only believed
    /// when the connection really is the loopback hop and the tunnel is actually running, because
    /// otherwise any local client could choose its own bucket by lying about its address.
    /// </summary>
    public static string SourceFor(IPAddress? remote, Func<string, string?> header, bool tunnelRunning)
    {
        var loopback = remote is not null && IPAddress.IsLoopback(remote);
        if (loopback && tunnelRunning)
        {
            var forwardedFor = header("X-Forwarded-For");
            if (!string.IsNullOrWhiteSpace(forwardedFor))
            {
                var first = forwardedFor.Split(',')[0].Trim();
                if (first.Length > 0) return "tunnel:" + first;
            }
            foreach (var name in new[] { "CF-Connecting-IP", "X-Real-IP" })
            {
                var value = header(name);
                if (!string.IsNullOrWhiteSpace(value)) return "tunnel:" + value.Trim();
            }
        }
        return remote?.ToString() ?? "unknown";
    }
}
