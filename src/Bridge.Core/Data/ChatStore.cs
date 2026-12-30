using System.Security.Cryptography;

namespace Bridge.Core.Data;

/// <summary>One message in the conversation: who said it, what they said, and when.</summary>
public sealed record ChatMessage(string Id, string Thread, string Author, string Body, DateTimeOffset At);

/// <summary>
/// The conversation between the owner and whatever is driving this machine.
///
/// It lives in the bridge's own database rather than in a client's memory because there are four doors onto this
/// machine: an agent speaking MCP, a script on the command line, an OpenAI-style client, and the dashboard. A
/// conversation that only one of them can see is not a conversation, it is a log with a nice font.
///
/// Nothing here decides anything. A message is text: it is not an instruction, and the agent that reads it is
/// reading what a person said, exactly as it reads what a page said.
/// </summary>
public static class ChatStore
{
    public const string DefaultThread = "main";

    /// <summary>Long enough for a real message, short enough that one message cannot fill the database.</summary>
    public const int MaxBody = 8000;

    private static readonly object Gate = new();

    public static ChatMessage Add(BridgeDatabase db, string? thread, string author, string body, DateTimeOffset now)
    {
        var room = Normalise(thread);
        var text = (body ?? "").Trim();
        if (text.Length == 0) throw new ArgumentException("a message needs something in it", nameof(body));
        if (text.Length > MaxBody) text = text[..MaxBody];

        var message = new ChatMessage(
            Id: "msg-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(),
            Thread: room,
            Author: string.IsNullOrWhiteSpace(author) ? "unknown" : author.Trim(),
            Body: text,
            At: now);

        lock (Gate)
        {
            using var conn = db.Open();
            Sql.Exec(conn, """
                INSERT INTO chat_message (id, thread_id, author, body, created_at)
                VALUES ($id, $thread, $author, $body, $at);
                """,
                ("$id", message.Id), ("$thread", message.Thread), ("$author", message.Author),
                ("$body", message.Body), ("$at", message.At.ToString("O")));
        }
        return message;
    }

    /// <summary>The newest messages in a thread, oldest first, so a reader can read them like a conversation.</summary>
    public static IReadOnlyList<ChatMessage> Read(BridgeDatabase db, string? thread, int limit)
    {
        var room = Normalise(thread);
        var take = Math.Clamp(limit, 1, 200);
        using var conn = db.Open();
        var rows = Sql.Query(conn, """
            SELECT id, thread_id, author, body, created_at FROM chat_message
            WHERE thread_id = $thread ORDER BY created_at DESC LIMIT $take;
            """,
            r => new ChatMessage(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                DateTimeOffset.Parse(r.GetString(4))),
            ("$thread", room), ("$take", take));
        rows.Reverse();
        return rows;
    }

    /// <summary>Every thread with its newest message and how many are in it, newest thread first.</summary>
    public static IReadOnlyList<(string Thread, int Count, string Last, DateTimeOffset At)> Threads(BridgeDatabase db)
    {
        using var conn = db.Open();
        return Sql.Query(conn, """
            SELECT thread_id, count(*) AS total, max(created_at) AS newest FROM chat_message GROUP BY thread_id
            ORDER BY newest DESC LIMIT 50;
            """,
            r =>
            {
                var thread = r.GetString(0);
                var at = DateTimeOffset.Parse(r.GetString(2));
                var last = Sql.ScalarString(conn,
                    "SELECT body FROM chat_message WHERE thread_id = $t ORDER BY created_at DESC LIMIT 1;",
                    ("$t", thread)) ?? "";
                return (thread, (int)r.GetInt64(1), last, at);
            });
    }

    private static string Normalise(string? thread) =>
        string.IsNullOrWhiteSpace(thread) ? DefaultThread : thread.Trim().ToLowerInvariant();
}
