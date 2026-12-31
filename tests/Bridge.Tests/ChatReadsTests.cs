using Bridge.Core.Data;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// What has arrived and not been read. The reason this lives in the bridge and not in the window: the window is not
/// always open, and a count that resets when it closes is a count that tells the owner nothing when he comes back.
/// </summary>
public sealed class ChatReadsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "chat-reads-" + Guid.NewGuid().ToString("N"));
    private readonly BridgeDatabase _db;
    private readonly DateTimeOffset _start = new(2026, 12, 31, 9, 0, 0, TimeSpan.Zero);

    public ChatReadsTests()
    {
        Directory.CreateDirectory(_directory);
        _db = new BridgeDatabase(Path.Combine(_directory, "bridge.db"));
        _db.Migrate(_ => { });
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    [Fact]
    public void Only_what_the_reader_has_not_seen_counts()
    {
        ChatStore.Add(_db, "main", "agent", "the build is green", _start.AddMinutes(1));
        ChatStore.Add(_db, "main", "agent", "and the tests too", _start.AddMinutes(2));
        ChatStore.Add(_db, "main", ChatReads.Owner, "good", _start.AddMinutes(3));

        // His own words are not news to him, and the other reader sees exactly the one line he wrote.
        Assert.Equal(2, ChatReads.Unread(_db, ChatReads.Owner, "main"));
        Assert.Equal(1, ChatReads.Unread(_db, "agent", "main"));
    }

    [Fact]
    public void Marking_read_clears_the_count_and_only_the_newest_message_brings_it_back()
    {
        ChatStore.Add(_db, "main", "agent", "first", _start.AddMinutes(1));
        ChatReads.MarkRead(_db, ChatReads.Owner, "main", _start.AddMinutes(5));
        Assert.Equal(0, ChatReads.Unread(_db, ChatReads.Owner, "main"));

        ChatStore.Add(_db, "main", "agent", "second", _start.AddMinutes(6));
        Assert.Equal(1, ChatReads.Unread(_db, ChatReads.Owner, "main"));
    }

    [Fact]
    public void The_count_survives_the_window_being_closed()
    {
        // A second database object on the same file is what a fresh start of the app is.
        ChatStore.Add(_db, "main", "agent", "while you were out", _start.AddMinutes(1));
        ChatStore.Add(_db, "deploys", "agent", "the deploy finished", _start.AddMinutes(2));

        using var reopened = new BridgeDatabase(Path.Combine(_directory, "bridge.db"));
        Assert.Equal(1, ChatReads.Unread(reopened, ChatReads.Owner, "main"));
        Assert.Equal(1, ChatReads.Unread(reopened, ChatReads.Owner, "deploys"));

        var byThread = ChatReads.UnreadByThread(reopened, ChatReads.Owner);
        Assert.Equal(1, byThread["main"]);
        Assert.Equal(1, byThread["deploys"]);
    }

    [Fact]
    public void Reading_one_thread_leaves_the_other_unread()
    {
        ChatStore.Add(_db, "main", "agent", "one", _start.AddMinutes(1));
        ChatStore.Add(_db, "deploys", "agent", "two", _start.AddMinutes(2));

        ChatReads.MarkRead(_db, ChatReads.Owner, "main", _start.AddMinutes(3));

        Assert.Equal(0, ChatReads.Unread(_db, ChatReads.Owner, "main"));
        Assert.Equal(1, ChatReads.Unread(_db, ChatReads.Owner, "deploys"));
    }
}
