using Bridge.Mcp.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The limiter is the thing standing between a public address and the pairing endpoint, so its
/// behaviour is tested rather than asserted in prose: it must let a person through, refuse a script,
/// and lock an address out after repeated failures.
/// </summary>
public sealed class RateLimiterTests
{
    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public void AllowsUpToTheLimitThenRefuses()
    {
        var clock = new ManualClock();
        var limiter = new RateLimiter(clock);

        for (var i = 0; i < 5; i++)
            Assert.True(limiter.Check("pair", "1.2.3.4", 5).Allowed, "request " + (i + 1) + " should be allowed");

        var refused = limiter.Check("pair", "1.2.3.4", 5);
        Assert.False(refused.Allowed);
        Assert.InRange(refused.RetryAfterSeconds, 1, 60);
        Assert.Contains("rate limit", refused.Reason);
    }

    [Fact]
    public void TheWindowRollsOver()
    {
        var clock = new ManualClock();
        var limiter = new RateLimiter(clock);

        for (var i = 0; i < 5; i++) limiter.Check("pair", "1.2.3.4", 5);
        Assert.False(limiter.Check("pair", "1.2.3.4", 5).Allowed);

        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(limiter.Check("pair", "1.2.3.4", 5).Allowed, "a new minute must start a new window");
    }

    [Fact]
    public void SourcesAreCountedSeparately()
    {
        var limiter = new RateLimiter(new ManualClock());
        for (var i = 0; i < 5; i++) limiter.Check("pair", "1.2.3.4", 5);

        Assert.False(limiter.Check("pair", "1.2.3.4", 5).Allowed);
        Assert.True(limiter.Check("pair", "5.6.7.8", 5).Allowed, "one noisy address must not lock out another");
    }

    [Fact]
    public void FailuresLockTheAddressOut()
    {
        var clock = new ManualClock();
        var limiter = new RateLimiter(clock);

        for (var i = 0; i < 10; i++) limiter.RecordFailure("pair", "9.9.9.9", 10, 15);

        var decision = limiter.Check("pair", "9.9.9.9", 5, 10, 15);
        Assert.False(decision.Allowed);
        Assert.Contains("locked out", decision.Reason);

        clock.Advance(TimeSpan.FromMinutes(16));
        Assert.True(limiter.Check("pair", "9.9.9.9", 5, 10, 15).Allowed, "the lockout must expire");
    }

    [Fact]
    public void ASuccessClearsTheFailureCount()
    {
        var clock = new ManualClock();
        var limiter = new RateLimiter(clock);

        for (var i = 0; i < 9; i++) limiter.RecordFailure("token", "7.7.7.7", 10, 5);
        limiter.RecordSuccess("token", "7.7.7.7");
        for (var i = 0; i < 9; i++) limiter.RecordFailure("token", "7.7.7.7", 10, 5);

        // Nine failures, a success, then nine more: without the reset this would be eighteen.
        Assert.True(limiter.Check("token", "7.7.7.7", 100, 10, 5).Allowed);
    }

    [Fact]
    public void QuietSourcesAreDroppedSoAScanCannotGrowTheTable()
    {
        var clock = new ManualClock();
        var limiter = new RateLimiter(clock);

        for (var i = 0; i < 50; i++) limiter.Check("mcp", "10.0.0." + i, 240);
        Assert.Equal(50, limiter.TrackedSources);

        clock.Advance(TimeSpan.FromMinutes(10));
        var removed = limiter.Sweep(TimeSpan.FromMinutes(5));

        Assert.Equal(50, removed);
        Assert.Equal(0, limiter.TrackedSources);
    }

    [Theory]
    [InlineData("/m", "mobile")]
    [InlineData("/m/state.json", "mobile")]
    [InlineData("/m/approve/abc123", "mobile")]
    [InlineData("/m/pair/ABCDEFGH", "mobile")]
    [InlineData("/mcp", "mcp")]
    [InlineData("/tools/call", "mcp")]
    [InlineData("/tools/call/anything", "mcp")]
    [InlineData("/v1/tools", "mcp")]
    [InlineData("/v1/tools/call", "mcp")]
    [InlineData("/pair", "pair")]
    [InlineData("/admin/tunnel", "admin")]
    [InlineData("/health", null)]
    public void Every_path_lands_in_the_bucket_it_belongs_to(string path, string? expected)
        => Assert.Equal(expected, Bridge.Mcp.Security.RateLimitMiddleware.BucketFor(path));
}
