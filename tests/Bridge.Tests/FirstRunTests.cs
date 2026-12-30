using Bridge.Core.Runtime;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The first-run card is only worth having if it appears exactly once in the life of an install. Too eager and it
/// tells somebody who has been using the product for a week to start; never and it is documentation nobody reads.
/// </summary>
public sealed class FirstRunTests
{
    [Fact]
    public void An_install_that_has_recorded_nothing_is_a_first_run()
    {
        Assert.True(FirstRun.IsFresh(hasAnyJournalRow: false));
    }

    [Fact]
    public void One_recorded_call_ends_the_first_run_for_good()
    {
        // The signal is the journal rather than the connection count or the uptime: a restart is not a fresh
        // install, and the card must not come back after one.
        Assert.False(FirstRun.IsFresh(hasAnyJournalRow: true));
    }
}
