using Bridge.Core.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// A standing grant is the exception to per-call approval, so every test here is a way the exception could
/// become the rule: a grant that covers a delete, a grant with no named target, a grant that outlives the
/// afternoon, a grant that outlives its expiry, or a use that happens without a row.
/// </summary>
public class GrantStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "grants-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 19, 0, 0, TimeSpan.Zero);

    public GrantStoreTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { }
    }

    [Fact]
    public void A_grant_that_is_used_stops_working_when_it_expires()
    {
        var grant = GrantStore.Add(_directory, "files.write", "/inbox", 30, Now, out var error);
        Assert.NotNull(grant);
        Assert.Equal("", error);

        Assert.True(GrantStore.TryUse(_directory, "files.write", "/inbox", Now.AddMinutes(10), out var used));
        Assert.Equal(1, used!.Uses);

        Assert.False(GrantStore.TryUse(_directory, "files.write", "/inbox", Now.AddMinutes(31), out _));
        // And the expired one is gone from the file, not just filtered out.
        Assert.Empty(GrantStore.ReadAll(_directory));
    }

    [Fact]
    public void A_grant_covers_only_its_own_tool_and_target()
    {
        GrantStore.Add(_directory, "files.write", "/inbox", 30, Now, out _);

        Assert.False(GrantStore.TryUse(_directory, "files.write", "/elsewhere", Now, out _));
        Assert.False(GrantStore.TryUse(_directory, "shell.run", "/inbox", Now, out _));
        Assert.True(GrantStore.TryUse(_directory, "files.write", "/inbox", Now, out _));
    }

    [Fact]
    public void Every_use_is_counted_so_the_journal_can_show_how_much_it_was_used()
    {
        GrantStore.Add(_directory, "files.write", "/inbox", 60, Now, out _);
        for (var i = 0; i < 3; i++) GrantStore.TryUse(_directory, "files.write", "/inbox", Now.AddMinutes(i), out _);

        var grant = Assert.Single(GrantStore.ReadAll(_directory));
        Assert.Equal(3, grant.Uses);
    }

    [Theory]
    [InlineData("files.delete", "/inbox")]
    [InlineData("files.remove", "/inbox")]
    [InlineData("shell.run", null)]
    [InlineData("files.write", null)]
    [InlineData("files.write", "   ")]
    [InlineData("", "/inbox")]
    public void A_grant_that_should_not_exist_is_refused(string tool, string? target)
    {
        Assert.NotNull(GrantStore.RefusalFor(tool, target, 30));
        Assert.Null(GrantStore.Add(_directory, tool, target, 30, Now, out var error));
        Assert.NotEqual("", error);
        Assert.Empty(GrantStore.ReadAll(_directory));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(241)]
    public void A_grant_that_outlives_the_afternoon_is_refused(int minutes)
    {
        Assert.NotNull(GrantStore.RefusalFor("files.write", "/inbox", minutes));
    }

    [Fact]
    public void Asking_again_replaces_the_end_time_instead_of_stacking_a_second_grant()
    {
        GrantStore.Add(_directory, "files.write", "/inbox", 15, Now, out _);
        var second = GrantStore.Add(_directory, "files.write", "/inbox", 60, Now, out _);

        var grant = Assert.Single(GrantStore.ReadAll(_directory));
        Assert.Equal(second!.Id, grant.Id);
        Assert.Equal(Now.AddMinutes(60), grant.ExpiresAt);
    }

    [Fact]
    public void Revoking_a_grant_stops_it_immediately()
    {
        var grant = GrantStore.Add(_directory, "files.write", "/inbox", 60, Now, out _)!;
        Assert.True(GrantStore.Revoke(_directory, grant.Id));
        Assert.False(GrantStore.TryUse(_directory, "files.write", "/inbox", Now, out _));
    }

    [Fact]
    public void There_is_a_ceiling_on_how_many_grants_can_exist()
    {
        for (var i = 0; i < GrantStore.MaxGrants; i++)
            Assert.NotNull(GrantStore.Add(_directory, "files.write", "/inbox/" + i, 30, Now, out _));

        Assert.Null(GrantStore.Add(_directory, "files.write", "/one-too-many", 30, Now, out var error));
        Assert.Contains("revoke one first", error);
    }
}
