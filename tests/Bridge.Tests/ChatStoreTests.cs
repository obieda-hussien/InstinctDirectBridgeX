using Bridge.Core.Data;
using Bridge.Core.Logging;
using Bridge.Mcp.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The conversation on this machine. Four doors reach it, so what has to hold is that a message written through
/// one is read through another, that a thread is a thread and not a global pile, and that nothing silently
/// vanishes: a message that was posted is a message somebody can read.
/// </summary>
public class ChatStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "chat-" + Guid.NewGuid().ToString("N"));
    private readonly BridgeDatabase _db;
    private readonly AuditJournal _audit;

    public ChatStoreTests()
    {
        Directory.CreateDirectory(_directory);
        _db = new BridgeDatabase(Path.Combine(_directory, "bridge.db"));
        _db.Migrate(_ => { });
        _audit = new AuditJournal(_db, NullLogger<AuditJournal>.Instance);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    [Fact]
    public void A_message_posted_through_the_tool_is_read_back_in_order()
    {
        var tools = new ChatTools(_db, _audit);
        tools.Post("first line");
        tools.Post("second line");

        var read = tools.Read();
        Assert.Contains("first line", read);
        Assert.Contains("second line", read);
        Assert.True(read.IndexOf("first line", StringComparison.Ordinal)
                    < read.IndexOf("second line", StringComparison.Ordinal));
    }

    [Fact]
    public void Threads_stay_apart_and_are_listed()
    {
        var tools = new ChatTools(_db, _audit);
        tools.Post("in main");
        tools.Post("in the other one", thread: "build");

        Assert.DoesNotContain("in the other one", tools.Read());
        Assert.Contains("in the other one", tools.Read(thread: "build"));

        var threads = tools.Threads();
        Assert.Contains("\"thread\": \"main\"", threads.Replace(":", ": ").Replace("  ", " "));
        Assert.Contains("build", threads);
    }

    [Fact]
    public void An_empty_message_is_refused_and_a_huge_one_is_cut()
    {
        var tools = new ChatTools(_db, _audit);
        Assert.Contains("\"ok\":false", tools.Post("   "));

        var big = new string('x', ChatStore.MaxBody + 500);
        Assert.Contains("\"ok\":true", tools.Post(big));
        var stored = ChatStore.Read(_db, null, 5).Single();
        Assert.Equal(ChatStore.MaxBody, stored.Body.Length);
    }

    [Fact]
    public void Posting_leaves_a_journal_row_and_reading_does_not()
    {
        var tools = new ChatTools(_db, _audit);
        using var conn = _db.Open();
        var before = Bridge.Core.Data.Sql.ScalarLong(conn, "SELECT count(*) FROM audit_event;");

        tools.Post("something to journal");
        var afterPost = Bridge.Core.Data.Sql.ScalarLong(conn, "SELECT count(*) FROM audit_event;");
        Assert.Equal(before + 1, afterPost);

        tools.Read();
        Assert.Equal(afterPost, Bridge.Core.Data.Sql.ScalarLong(conn, "SELECT count(*) FROM audit_event;"));
    }

    [Fact]
    public void The_body_is_stored_whole_even_when_it_is_a_sentence_with_quotes_and_newlines()
    {
        // A message is text a person wrote. Round-tripping it through SQL and JSON must not lose a quote, a
        // newline or a backslash - the kind of damage that makes the owner think he said something he did not.
        var text = "he said \"do it\"\nand then:\nC:\\temp\\file.txt";
        ChatStore.Add(_db, null, "owner", text, DateTimeOffset.UtcNow);
        Assert.Equal(text, ChatStore.Read(_db, null, 1).Single().Body);
    }
}
