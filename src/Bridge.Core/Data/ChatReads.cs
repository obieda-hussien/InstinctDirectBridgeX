namespace Bridge.Core.Data;

/// <summary>
/// What the owner has not read yet, and where that is remembered.
///
/// The point of keeping it in the bridge rather than in the window is that the window is not always open. A message
/// that arrives while the dashboard is closed is not lost - it is a row with a time - and what matters when the window
/// opens again is how many of those there are. That count is a fact about the database, so closing the window, logging
/// out, or starting the app again tomorrow does not reset it.
///
/// The watermark is one timestamp per reader and thread, in the settings table the bridge already has. A message
/// counts as unread when it is newer than the watermark and was not written by the reader himself: his own words are
/// not news to him.
/// </summary>
public static class ChatReads
{
    /// <summary>The reader name the dashboard uses. An agent reading through MCP is a different reader.</summary>
    public const string Owner = "owner";

    private static string KeyFor(string reader, string thread) => "chat.read." + reader + "." + thread;

    /// <summary>When this reader last looked at this thread, or null when he never has.</summary>
    public static DateTimeOffset? Watermark(BridgeDatabase db, string reader, string thread)
    {
        using var conn = db.Open();
        var value = Sql.ScalarString(conn, "SELECT value FROM settings WHERE key = $key LIMIT 1;",
            ("$key", KeyFor(reader, Normalise(thread))));
        return DateTimeOffset.TryParse(value, out var at) ? at : null;
    }

    /// <summary>Messages in this thread this reader has not seen, oldest first is not needed: only the count matters.</summary>
    public static int Unread(BridgeDatabase db, string reader, string thread)
    {
        using var conn = db.Open();
        return (int)Sql.ScalarLong(conn, """
            SELECT count(*) FROM chat_message
            WHERE thread_id = $thread AND author <> $reader AND created_at > $since;
            """,
            ("$thread", Normalise(thread)), ("$reader", reader), ("$since", Since(db, reader, thread)));
    }

    /// <summary>Every thread with how much of it is unread, keyed by thread name.</summary>
    public static IReadOnlyDictionary<string, int> UnreadByThread(BridgeDatabase db, string reader)
    {
        using var conn = db.Open();
        var rows = Sql.Query(conn, "SELECT DISTINCT thread_id FROM chat_message;",
            r => r.GetString(0));
        return rows.ToDictionary(thread => thread, thread => Unread(db, reader, thread));
    }

    /// <summary>The reader has seen everything in this thread as of now.</summary>
    public static void MarkRead(BridgeDatabase db, string reader, string thread, DateTimeOffset now)
    {
        var stamp = now.ToUniversalTime().ToString("O");
        using var conn = db.Open();
        Sql.Exec(conn, """
            INSERT INTO settings (key, value, updated_at) VALUES ($key, $value, $ts)
            ON CONFLICT(key) DO UPDATE SET value = $value, updated_at = $ts;
            """,
            ("$key", KeyFor(reader, Normalise(thread))), ("$value", stamp), ("$ts", stamp));
    }

    private static string Since(BridgeDatabase db, string reader, string thread) =>
        (Watermark(db, reader, thread) ?? DateTimeOffset.MinValue).ToUniversalTime().ToString("O");

    private static string Normalise(string? thread) =>
        string.IsNullOrWhiteSpace(thread) ? ChatStore.DefaultThread : thread.Trim().ToLowerInvariant();
}
