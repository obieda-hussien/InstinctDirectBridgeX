using Bridge.Core.Data;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// Files that travel with a message. What has to hold: a file that is attached can be found again from its message,
/// the same file attached twice is one file on disk, and the store refuses the shapes that turn "a file arrived" into
/// "something ran" - the same list the inbox refuses, for the same reason.
/// </summary>
public sealed class ChatAttachmentTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "chat-att-" + Guid.NewGuid().ToString("N"));
    private readonly BridgeDatabase _db;

    public ChatAttachmentTests()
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

    private string Write(string name, string text)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void An_attached_file_is_found_again_from_its_message()
    {
        var message = ChatStore.Add(_db, "main", "agent", "the log you asked for", DateTimeOffset.UtcNow);
        var (attachment, refusal) = ChatAttachments.Attach(_db, _directory, message.Id, Write("run.log", "line one"), DateTimeOffset.UtcNow);

        Assert.Equal("", refusal);
        Assert.NotNull(attachment);
        Assert.Equal("run.log", attachment!.Filename);
        Assert.Equal("text/plain", attachment.MimeType);
        Assert.Equal(8, attachment.ByteSize);
        Assert.Equal("8 B", attachment.Size);

        var found = ChatAttachments.For(_db, message.Id);
        Assert.Single(found);
        Assert.Equal(attachment.Id, found[0].Id);
        Assert.True(File.Exists(ChatAttachments.PathOf(_directory, found[0])));
    }

    [Fact]
    public void The_same_file_twice_is_one_file_on_disk()
    {
        var first = ChatStore.Add(_db, "main", "agent", "one", DateTimeOffset.UtcNow);
        var second = ChatStore.Add(_db, "main", "agent", "two", DateTimeOffset.UtcNow);
        var path = Write("same.txt", "the same bytes");

        var (a, _) = ChatAttachments.Attach(_db, _directory, first.Id, path, DateTimeOffset.UtcNow);
        var (b, _) = ChatAttachments.Attach(_db, _directory, second.Id, path, DateTimeOffset.UtcNow);

        Assert.Equal(a!.Sha256, b!.Sha256);
        Assert.Single(Directory.GetFiles(ChatAttachments.DirectoryFor(_directory)));
    }

    [Fact]
    public void A_program_is_not_an_attachment()
    {
        var message = ChatStore.Add(_db, "main", "agent", "here it is", DateTimeOffset.UtcNow);
        var (attachment, refusal) = ChatAttachments.Attach(_db, _directory, message.Id, Write("installer.exe", "MZ"), DateTimeOffset.UtcNow);

        Assert.Null(attachment);
        Assert.Contains("not attached on purpose", refusal);
        Assert.Empty(ChatAttachments.For(_db, message.Id));
    }

    [Fact]
    public void Nothing_is_copied_when_the_file_is_not_there_or_is_empty()
    {
        var message = ChatStore.Add(_db, "main", "agent", "look", DateTimeOffset.UtcNow);

        var (missing, missingReason) = ChatAttachments.Attach(_db, _directory, message.Id,
            Path.Combine(_directory, "nothing-here.txt"), DateTimeOffset.UtcNow);
        Assert.Null(missing);
        Assert.Contains("no file at", missingReason);

        var (empty, emptyReason) = ChatAttachments.Attach(_db, _directory, message.Id, Write("empty.txt", ""), DateTimeOffset.UtcNow);
        Assert.Null(empty);
        Assert.Contains("empty", emptyReason);
        Assert.False(Directory.Exists(ChatAttachments.DirectoryFor(_directory)));
    }

    [Fact]
    public void A_file_over_the_limit_is_refused_before_it_is_read()
    {
        var path = Path.Combine(_directory, "big.bin");
        using (var stream = File.Create(path)) stream.SetLength(ChatAttachments.MaxBytes + 1);

        var refusal = ChatAttachments.Refusal(path);
        Assert.Contains("the limit is 25 MB", refusal);
    }

    [Fact]
    public void A_name_that_would_travel_badly_is_cleaned_before_it_is_stored()
    {
        // The name is a label that comes back in a header and becomes a file when the owner opens it: quotes, control
        // characters, separators and the Windows device names are the shapes that turn a label into something else.
        //
        // The hostile names are checked against the cleaner rather than created on disk, because a file called
        // we"ird na:me.txt cannot exist on Windows and this suite runs there too.
        Assert.Equal("weird name.txt", ChatAttachments.SafeName("we\"ird na:me.txt"));
        Assert.Equal("ab.txt", ChatAttachments.SafeName("a\u0001b.txt"));
        // A path is already reduced to its name before it gets here; the separators are removed anyway.
        Assert.Equal("..etcpasswd", ChatAttachments.SafeName("../etc/passwd"));
        Assert.Equal("attachment", ChatAttachments.SafeName(""));
        Assert.Equal("attachment", ChatAttachments.SafeName("   "));
        Assert.Equal("file-CON.txt", ChatAttachments.SafeName("CON.txt"));
        Assert.Equal("file-nul", ChatAttachments.SafeName("nul"));
        Assert.Equal(120, ChatAttachments.SafeName(new string('a', 400) + ".txt").Length);

        // And the same cleaning is applied on the way in, not only when asked.
        var message = ChatStore.Add(_db, "main", "agent", "here", DateTimeOffset.UtcNow);
        var (attachment, refusal) = ChatAttachments.Attach(_db, _directory, message.Id,
            Write("weird name.txt", "x"), DateTimeOffset.UtcNow);
        Assert.Equal("", refusal);
        Assert.Equal("weird name.txt", attachment!.Filename);
    }
}
