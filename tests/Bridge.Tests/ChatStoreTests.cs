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
    public void A_message_posted_is_read_back_in_order()
    {
        // The tools ask the core now, so what this holds is the store both of them share: the order a reader sees is the
        // order the messages were written, and it is the same order from either core.
        ChatStore.Add(_db, null, "agent", "first line", DateTimeOffset.UtcNow);
        ChatStore.Add(_db, null, "agent", "second line", DateTimeOffset.UtcNow);

        var read = ChatStore.Read(_db, null, 30);
        Assert.Equal(new[] { "first line", "second line" }, read.Select(m => m.Body));
    }

    [Fact]
    public void Threads_stay_apart_and_are_listed()
    {
        ChatStore.Add(_db, null, "agent", "in main", DateTimeOffset.UtcNow);
        ChatStore.Add(_db, "build", "agent", "in the other one", DateTimeOffset.UtcNow);

        Assert.DoesNotContain(ChatStore.Read(_db, null, 30), m => m.Body == "in the other one");
        Assert.Contains(ChatStore.Read(_db, "build", 30), m => m.Body == "in the other one");

        var threads = ChatStore.Threads(_db);
        Assert.Contains(threads, t => t.Thread == "main");
        Assert.Contains(threads, t => t.Thread == "build");
    }

    [Fact]
    public void An_empty_message_is_refused_and_a_huge_one_is_cut()
    {
        Assert.Throws<ArgumentException>(() => ChatStore.Add(_db, null, "agent", "   ", DateTimeOffset.UtcNow));

        var big = new string('x', ChatStore.MaxBody + 500);
        ChatStore.Add(_db, null, "agent", big, DateTimeOffset.UtcNow);
        var stored = ChatStore.Read(_db, null, 5).Single();
        Assert.Equal(ChatStore.MaxBody, stored.Body.Length);
    }

    [Fact]
    public async Task Posting_through_the_tool_leaves_a_journal_row_and_reading_does_not()
    {
        // The tool asks the core and journals what came back; the store itself journals nothing, because a store that
        // wrote audit rows would journal twice - once here and once in the tool that called it.
        using var core = new StubCore("{\"ok\":true,\"data\":{\"id\":\"msg-1\",\"thread\":\"main\",\"at\":\"2026-12-31T05:00:00.0000000+00:00\"}}");
        var tools = new ChatTools(new Bridge.Mcp.Core.CoreDoor(core.Url, "the-token"), _audit);
        using var conn = _db.Open();
        var before = Bridge.Core.Data.Sql.ScalarLong(conn, "SELECT count(*) FROM audit_event;");

        await tools.Post("something to journal");
        var afterPost = Bridge.Core.Data.Sql.ScalarLong(conn, "SELECT count(*) FROM audit_event;");
        Assert.Equal(before + 1, afterPost);

        await tools.Read();
        Assert.Equal(afterPost, Bridge.Core.Data.Sql.ScalarLong(conn, "SELECT count(*) FROM audit_event;"));
    }

    [Fact]
    public async Task The_tool_asks_the_core_and_does_not_write_the_hosts_table()
    {
        // The surface is unchanged and the writer moved: chat.post still exists on the host's MCP endpoint, and the
        // message it posts is written by the core. Two writers is the failure mode this change exists to remove, so it
        // is asserted rather than described.
        using var core = new StubCore("{\"ok\":true,\"data\":{\"id\":\"msg-1\",\"thread\":\"main\",\"at\":\"2026-12-31T05:00:00.0000000+00:00\"}}");
        var tools = new ChatTools(new Bridge.Mcp.Core.CoreDoor(core.Url, "the-token"), _audit);

        var answer = await tools.Post("through the core");
        Assert.Contains("\"ok\":true", answer);
        Assert.Equal("chat.post", core.Tool);
        Assert.Contains("through the core", core.Body);
        Assert.Empty(ChatStore.Read(_db, null, 10));
    }

    [Fact]
    public async Task A_core_that_is_not_running_is_a_sentence_from_the_tool()
    {
        // The build with no core beside the host: the tool says so instead of writing the message itself.
        var tools = new ChatTools(new Bridge.Mcp.Core.CoreDoor("", ""), _audit);
        var answer = await tools.Post("nobody will write this");
        Assert.Contains("\"ok\":false", answer);
        Assert.Contains("not running", answer);
        Assert.Empty(ChatStore.Read(_db, null, 10));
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
