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
        Assert.Empty(MobileCommandStore.Waiting(_dir));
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
        // The answer has to come from the session that claimed it, so the name travels with it.
        var done = MobileCommandStore.Complete(_dir, command.Id, true, "C: is 61% full", now.AddSeconds(2), by: "agent");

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
    public void ACorruptQueueFileIsSetAsideInsteadOfBeingOverwritten()
    {
        // The old read answered "empty" to a file it could not parse, and the next write put that empty list
        // over the file: every waiting instruction and every answer gone, without a word to anyone.
        var path = MobileCommandStore.PathFor(_dir);
        var garbage = "{ this is not a command list";
        File.WriteAllText(path, garbage);

        var now = DateTimeOffset.UtcNow;
        var added = MobileCommandStore.Add(_dir, "still here", "phone", now);

        Assert.NotNull(added);
        // The instruction that arrived is in a queue that parses, and it is the only thing in it.
        var all = MobileCommandStore.ReadAll(_dir);
        Assert.Single(all);
        Assert.Equal("still here", all[0].Text);

        // The bad bytes are not deleted: they are set aside under a name that says what they are.
        var aside = Directory.GetFiles(_dir, "mobile.commands.corrupt-*.json");
        Assert.Single(aside);
        Assert.Equal(garbage, File.ReadAllText(aside[0]));

        // And it is said out loud, where the phone and the dashboard read the state.
        var problem = MobileCommandStore.Problem(_dir);
        Assert.NotNull(problem);
        Assert.Contains("set aside", problem);
    }

    [Fact]
    public void ACorruptQueueFileThatCannotBeSetAsideStopsTheWrite()
    {
        // Refusing is the only safe answer when the bytes cannot even be moved: overwriting them is the one
        // outcome that destroys the owner's instructions. A read-only directory makes the rename fail.
        if (OperatingSystem.IsWindows()) return; // the directory's own permissions do not stop a move there

        var path = MobileCommandStore.PathFor(_dir);
        var garbage = "{ still not a command list";
        File.WriteAllText(path, garbage);
        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.Null(MobileCommandStore.Add(_dir, "cannot be written", "phone", DateTimeOffset.UtcNow));
        }
        finally
        {
            File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Equal(garbage, File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_dir, "mobile.commands.corrupt-*.json"));
    }

    [Fact]
    public void AClaimedCommandThatIsNeverFinishedIsClosedWithAReasonInsteadOfDisappearing()
    {
        var now = DateTimeOffset.UtcNow;
        var command = MobileCommandStore.Add(_dir, "delete the old logs", "phone", now);
        MobileCommandStore.Claim(_dir, command!.Id, "agent-a", now);

        // Two days later something else is queued, which is when the queue is pruned.
        MobileCommandStore.Add(_dir, "and then this", "phone", now.AddDays(2));

        var all = MobileCommandStore.ReadAll(_dir);
        var closed = Assert.Single(all.Where(c => c.Id == command.Id));
        Assert.Equal(MobileCommandStore.Abandoned, closed.State);
        Assert.False(closed.Ok);
        Assert.False(string.IsNullOrWhiteSpace(closed.Result));
        Assert.Contains("never finished", closed.Result!);

        // And it is still shown: the phone sees an answer, not a command that evaporated.
        Assert.Contains(MobileCommandStore.Recent(_dir, 10), c => c.Id == command.Id);
    }

    [Fact]
    public void OnlyTheSessionThatClaimedACommandCanWriteItsAnswer()
    {
        var now = DateTimeOffset.UtcNow;
        var command = MobileCommandStore.Add(_dir, "check the disk", "phone", now);
        MobileCommandStore.Claim(_dir, command!.Id, "agent-a", now);

        // Somebody else answering would be answering work it never did.
        var (refused, why) = MobileCommandStore.CompleteChecked(_dir, command.Id, true, "done", now, "agent-b");
        Assert.Null(refused);
        Assert.Contains("agent-a", why);

        // A completion that names nobody cannot be matched to a claim at all.
        var (anonymous, whyAnonymous) = MobileCommandStore.CompleteChecked(_dir, command.Id, true, "done", now);
        Assert.Null(anonymous);
        Assert.Contains("say who is completing it", whyAnonymous);

        // The claimer's own answer lands.
        var (done, refusal) = MobileCommandStore.CompleteChecked(_dir, command.Id, true, "61% full", now, "agent-a");
        Assert.Null(refusal);
        Assert.Equal(MobileCommandStore.Done, done!.State);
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
