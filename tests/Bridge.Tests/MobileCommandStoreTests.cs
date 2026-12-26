using Bridge.Core.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The queue a phone writes into. What matters here is that an instruction is taken once, that the answer
/// comes back to the command that asked for it, and that the file cannot grow without limit.
/// </summary>
public sealed class MobileCommandStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bridge-cmd-" + Guid.NewGuid().ToString("n"));

    public MobileCommandStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (Exception) { }
    }

    [Fact]
    public void AnEmptyInstructionIsNotQueued()
    {
        Assert.Null(MobileCommandStore.Add(_dir, "   ", "phone", DateTimeOffset.UtcNow));
        Assert.Empty(MobileCommandStore.Pending(_dir));
    }

    [Fact]
    public void ALongInstructionIsCutToTheLimitAndTheRestIsNotStored()
    {
        var command = MobileCommandStore.Add(_dir, new string('x', MobileCommandStore.MaxText + 500), "phone", DateTimeOffset.UtcNow);
        Assert.NotNull(command);
        Assert.Equal(MobileCommandStore.MaxText, command!.Text.Length);
    }

    [Fact]
    public void ClaimTakesTheOldestAndOnlyOnce()
    {
        var now = DateTimeOffset.UtcNow;
        var first = MobileCommandStore.Add(_dir, "first", "phone", now);
        var second = MobileCommandStore.Add(_dir, "second", "phone", now.AddSeconds(1));
        Assert.NotNull(first);
        Assert.NotNull(second);

        var claimed = MobileCommandStore.Claim(_dir, null, "agent-a", now.AddSeconds(2));
        Assert.Equal(first!.Id, claimed!.Id);
        Assert.Equal(MobileCommandStore.Claimed, claimed.State);

        // A second session asking for work gets the next one, not the same instruction again.
        var next = MobileCommandStore.Claim(_dir, null, "agent-b", now.AddSeconds(3));
        Assert.Equal(second!.Id, next!.Id);

        Assert.Null(MobileCommandStore.Claim(_dir, null, "agent-c", now.AddSeconds(4)));
    }

    [Fact]
    public void AClaimedCommandCannotBeClaimedByName()
    {
        var now = DateTimeOffset.UtcNow;
        var command = MobileCommandStore.Add(_dir, "do it", "phone", now);
        Assert.NotNull(MobileCommandStore.Claim(_dir, command!.Id, "agent", now));
        Assert.Null(MobileCommandStore.Claim(_dir, command.Id, "other-agent", now.AddSeconds(1)));
    }

    [Fact]
    public void TheAnswerLandsOnTheCommandThatAskedAndCanBeReadBack()
    {
        var now = DateTimeOffset.UtcNow;
        var command = MobileCommandStore.Add(_dir, "what is the disk usage?", "phone", now);
        MobileCommandStore.Claim(_dir, command!.Id, "agent", now.AddSeconds(1));
        var done = MobileCommandStore.Complete(_dir, command.Id, true, "C: is 61% full", now.AddSeconds(2));

        Assert.NotNull(done);
        Assert.Equal(MobileCommandStore.Done, done!.State);
        Assert.True(done.Ok);
        Assert.Equal("C: is 61% full", done.Result);

        var recent = MobileCommandStore.Recent(_dir, 10);
        var one = Assert.Single(recent);
        Assert.Equal("C: is 61% full", one.Result);
    }

    [Fact]
    public void AFailedAnswerIsRecordedAsFailedWithItsReason()
    {
        var now = DateTimeOffset.UtcNow;
        var command = MobileCommandStore.Add(_dir, "restart the printer spooler", "phone", now);
        var done = MobileCommandStore.Complete(_dir, command!.Id, false, "the service did not answer", now.AddSeconds(1));
        Assert.Equal(MobileCommandStore.Failed, done!.State);
        Assert.False(done.Ok);
        Assert.Equal("the service did not answer", done.Result);
    }

    [Fact]
    public void AResultIsCutToWhatAPhoneScreenCanHold()
    {
        var now = DateTimeOffset.UtcNow;
        var command = MobileCommandStore.Add(_dir, "dump everything", "phone", now);
        var done = MobileCommandStore.Complete(_dir, command!.Id, true, new string('y', MobileCommandStore.MaxResult + 100), now);
        Assert.Equal(MobileCommandStore.MaxResult, done!.Result!.Length);
    }

    [Fact]
    public void CompletingSomethingThatWasNeverQueuedAnswersNull()
    {
        Assert.Null(MobileCommandStore.Complete(_dir, "cmd-does-not-exist", true, "fine", DateTimeOffset.UtcNow));
    }

    [Fact]
    public void RecentShowsOpenWorkFirstAndTheNewestAnswersAfterIt()
    {
        var now = DateTimeOffset.UtcNow;
        var first = MobileCommandStore.Add(_dir, "one", "phone", now);
        MobileCommandStore.Complete(_dir, first!.Id, true, "done one", now.AddSeconds(1));
        var second = MobileCommandStore.Add(_dir, "two", "phone", now.AddSeconds(2));

        var recent = MobileCommandStore.Recent(_dir, 10);
        Assert.Equal(second!.Id, recent[0].Id);
        Assert.Equal(first.Id, recent[1].Id);
    }

    [Fact]
    public void FinishedCommandsAreCappedSoTheQueueFileCannotGrowForever()
    {
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 60; i++)
        {
            var command = MobileCommandStore.Add(_dir, "step " + i, "phone", now.AddSeconds(i));
            MobileCommandStore.Complete(_dir, command!.Id, true, "ok", now.AddSeconds(i));
        }
        var all = MobileCommandStore.ReadAll(_dir);
        Assert.True(all.Count <= 50, "the queue kept " + all.Count + " finished commands");
    }
}
