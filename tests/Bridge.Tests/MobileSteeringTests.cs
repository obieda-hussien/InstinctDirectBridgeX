using Bridge.Core.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// Steering is the phone talking to a session that is already running. The schema is three verbs and 500
/// characters, the queue is read between steps, and nothing in it can start work or approve anything.
/// </summary>
public class MobileSteeringTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "steer-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _now = new(2026, 12, 23, 15, 0, 0, TimeSpan.Zero);

    public MobileSteeringTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    [Fact]
    public void A_note_is_queued_for_one_task_and_read_once()
    {
        var steer = MobileSteerStore.Add(_directory, "task-1", MobileSteerStore.Note, "look at the failing test", _now);
        Assert.NotNull(steer);
        Assert.Equal("task-1", steer!.TaskId);
        Assert.Equal(MobileSteerStore.Note, steer.Action);

        var taken = MobileSteerStore.TakeFor(_directory, "task-1", _now.AddSeconds(5));
        Assert.Single(taken);
        Assert.Equal("look at the failing test", taken[0].Text);

        // Read once: a second pass over the same task has nothing to do.
        Assert.Empty(MobileSteerStore.TakeFor(_directory, "task-1", _now.AddSeconds(6)));
    }

    [Fact]
    public void A_stop_needs_no_words_and_a_note_needs_some()
    {
        Assert.NotNull(MobileSteerStore.Add(_directory, "task-1", MobileSteerStore.Stop, "", _now));
        Assert.Null(MobileSteerStore.Add(_directory, "task-2", MobileSteerStore.Note, "   ", _now));
    }

    [Theory]
    [InlineData("run")]
    [InlineData("approve")]
    [InlineData("shell.run")]
    [InlineData("")]
    [InlineData(null)]
    public void Only_three_verbs_exist(string? action)
    {
        Assert.False(MobileSteerStore.IsAction(action));
        Assert.Null(MobileSteerStore.Add(_directory, "task-1", action, "text", _now));
        Assert.Empty(MobileSteerStore.ReadAll(_directory));
    }

    [Fact]
    public void Long_text_is_cut_not_refused()
    {
        var steer = MobileSteerStore.Add(_directory, "task-1", MobileSteerStore.Note, new string('x', 900), _now);
        Assert.NotNull(steer);
        Assert.Equal(MobileSteerStore.MaxText, steer!.Text.Length);
    }

    [Fact]
    public void A_steer_for_one_task_is_not_handed_to_another()
    {
        MobileSteerStore.Add(_directory, "task-1", MobileSteerStore.Redirect, "do the second file first", _now);
        Assert.Empty(MobileSteerStore.TakeFor(_directory, "task-2", _now));
        Assert.Single(MobileSteerStore.TakeFor(_directory, "task-1", _now));
    }

    [Fact]
    public void Newlines_cannot_smuggle_a_second_instruction()
    {
        var steer = MobileSteerStore.Add(_directory, "task-1", MobileSteerStore.Note, "one\ntwo\rthree", _now);
        Assert.Equal("one two three", steer!.Text);
    }

    [Fact]
    public void The_queue_survives_a_restart()
    {
        MobileSteerStore.Add(_directory, "task-1", MobileSteerStore.Stop, "", _now);
        Assert.True(File.Exists(MobileSteerStore.PathFor(_directory)));
        // Read back from disk the way a new process would.
        Assert.Single(MobileSteerStore.Waiting(_directory));
    }
}
