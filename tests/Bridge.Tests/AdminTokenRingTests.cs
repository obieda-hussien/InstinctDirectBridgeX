using Bridge.Mcp.Admin;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// A rotation that logs the dashboard out is a rotation nobody performs. These tests pin the overlap: the new
/// token works immediately, the old one keeps working for five minutes, and then it does not.
/// </summary>
public class AdminTokenRingTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "tokenring-" + Guid.NewGuid().ToString("N"));
    private DateTimeOffset _now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    public AdminTokenRingTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    private AdminTokenRing Ring() => new(_directory, () => _now);

    [Fact]
    public void The_current_token_is_accepted_and_nothing_else_is()
    {
        var ring = Ring();
        Assert.True(ring.Accepts(ring.Current));
        Assert.False(ring.Accepts(""));
        Assert.False(ring.Accepts(null));
        Assert.False(ring.Accepts(new string('b', 64)));
    }

    [Fact]
    public void A_rotation_keeps_the_previous_token_working_for_the_overlap()
    {
        var ring = Ring();
        var before = ring.Current;

        var fresh = ring.Rotate();

        Assert.NotEqual(before, fresh);
        Assert.Equal(fresh, ring.Current);
        // The dashboard that is already open holds the old value and must not be logged out mid-click.
        Assert.True(ring.Accepts(before));
        Assert.True(ring.Accepts(fresh));

        _now = _now.AddMinutes(4);
        Assert.True(ring.Accepts(before));

        _now = _now.AddMinutes(2);
        Assert.False(ring.Accepts(before));
        Assert.True(ring.Accepts(fresh));
    }

    [Fact]
    public void The_file_holds_the_new_token_and_the_host_reads_it_back()
    {
        var ring = Ring();
        var fresh = ring.Rotate();
        var restarted = Ring();
        Assert.Equal(fresh, restarted.Current);
        Assert.True(restarted.Accepts(fresh));
    }

    [Fact]
    public void A_second_rotation_drops_the_first_overlap()
    {
        var ring = Ring();
        var first = ring.Current;
        ring.Rotate();
        ring.Rotate();
        // The overlap is one deep on purpose: two rotations in a minute must not leave three live tokens.
        Assert.False(ring.Accepts(first));
    }
}
