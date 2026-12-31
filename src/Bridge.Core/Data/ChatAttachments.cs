using System.Security.Cryptography;
using Bridge.Core.Security;

namespace Bridge.Core.Data;

/// <summary>One file that came with a message: what it was called, what it is, and how big it is.</summary>
public sealed record ChatAttachment(string Id, string MessageId, string Filename, string MimeType, long ByteSize, string Sha256)
{
    /// <summary>A size a person can read, for the chip under a message.</summary>
    public string Size => ByteSize < 1024 ? ByteSize + " B"
        : ByteSize < 1024 * 1024 ? (ByteSize / 1024.0).ToString("0.#") + " KB"
        : (ByteSize / (1024.0 * 1024)).ToString("0.#") + " MB";
}

/// <summary>
/// The files that travel with a conversation.
///
/// Stored in the bridge's own data directory, addressed by the hash of their contents: the same file attached to two
/// messages is one file on disk, and the name a person sees is kept in the database rather than used as a path. That
/// is what keeps an attachment from being a way to write wherever it likes - the store names the file, not the sender.
///
/// The refused extensions are the inbox's list, for the same reason: a chat attachment is a file somebody will open,
/// and "a file arrived" turning into "something ran" is the whole risk. Nothing is executed here; this only decides
/// what is kept.
/// </summary>
public static class ChatAttachments
{
    /// <summary>The largest single attachment. A screenshot, a log, a document: not a disk image.</summary>
    public const long MaxBytes = 25L * 1024 * 1024;

    private static readonly object Gate = new();

    /// <summary>The data directory of a database: the folder the bridge already owns, and where attachments go.</summary>
    public static string DataDirectoryOf(BridgeDatabase db) =>
        Path.GetDirectoryName(db.DatabasePath) ?? Path.GetTempPath();

    /// <summary>Where the bytes live, under the data directory the bridge already owns.</summary>
    public static string DirectoryFor(string dataDirectory) => Path.Combine(dataDirectory, "chat-files");

    /// <summary>
    /// Why this file cannot be attached, or an empty string when it can. Asked before anything is copied, so a
    /// refusal costs nothing and reads the same from every door.
    /// </summary>
    public static string Refusal(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath)) return "no file was named";
        string full;
        try { full = Path.GetFullPath(sourcePath); }
        catch (Exception) { return "that is not a path"; }
        if (!File.Exists(full)) return "there is no file at " + full;
        var info = new FileInfo(full);
        if (info.Length == 0) return "that file is empty";
        if (info.Length > MaxBytes) return "that file is " + (info.Length / (1024.0 * 1024)).ToString("0.#") + " MB; the limit is 25 MB";
        var extension = Path.GetExtension(full).ToLowerInvariant();
        if (FileInboxPolicy.RefusedExtensions.Contains(extension))
            return "a " + extension + " file is not attached on purpose: an attachment is something a person opens";
        return "";
    }

    /// <summary>
    /// Copy a file in and record it against a message. Refuses with a reason rather than throwing, because every
    /// caller has to say something to somebody and a sentence is more useful than a stack trace.
    /// </summary>
    public static (ChatAttachment? Attachment, string Refusal) Attach(
        BridgeDatabase db, string dataDirectory, string messageId, string sourcePath, DateTimeOffset now)
    {
        var refusal = Refusal(sourcePath);
        if (refusal.Length > 0) return (null, refusal);

        var full = Path.GetFullPath(sourcePath);
        var bytes = File.ReadAllBytes(full);
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        var directory = DirectoryFor(dataDirectory);
        var stored = Path.Combine(directory, hash);
        lock (Gate)
        {
            Directory.CreateDirectory(directory);
            if (!File.Exists(stored)) File.WriteAllBytes(stored, bytes);

            var attachment = new ChatAttachment(
                Id: "att-" + hash[..12],
                MessageId: messageId,
                Filename: SafeName(Path.GetFileName(full)),
                MimeType: MimeFor(full),
                ByteSize: bytes.LongLength,
                Sha256: hash);

            using var conn = db.Open();
            Sql.Exec(conn, """
                INSERT INTO chat_attachment (id, message_id, filename, mime_type, byte_size, sha256, created_at)
                VALUES ($id, $message, $name, $mime, $size, $hash, $at)
                ON CONFLICT(id) DO NOTHING;
                """,
                ("$id", attachment.Id), ("$message", attachment.MessageId), ("$name", attachment.Filename),
                ("$mime", attachment.MimeType), ("$size", attachment.ByteSize), ("$hash", attachment.Sha256),
                ("$at", now.ToString("O")));
            return (attachment, "");
        }
    }

    /// <summary>The attachments of one message, oldest first.</summary>
    public static IReadOnlyList<ChatAttachment> For(BridgeDatabase db, string messageId)
    {
        using var conn = db.Open();
        return Sql.Query(conn, """
            SELECT id, message_id, filename, mime_type, byte_size, sha256 FROM chat_attachment
            WHERE message_id = $message ORDER BY created_at;
            """,
            r => new ChatAttachment(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetString(5)),
            ("$message", messageId));
    }

    /// <summary>Every attachment in the conversation, keyed by the message it belongs to.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<ChatAttachment>> ForThread(BridgeDatabase db, string thread)
    {
        using var conn = db.Open();
        var rows = Sql.Query(conn, """
            SELECT a.id, a.message_id, a.filename, a.mime_type, a.byte_size, a.sha256
            FROM chat_attachment a JOIN chat_message m ON m.id = a.message_id
            WHERE m.thread_id = $thread ORDER BY a.created_at;
            """,
            r => new ChatAttachment(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetString(5)),
            ("$thread", thread));
        return rows.GroupBy(a => a.MessageId).ToDictionary(g => g.Key, g => (IReadOnlyList<ChatAttachment>)g.ToList());
    }

    /// <summary>One attachment by id, or null when it is not there.</summary>
    public static ChatAttachment? ById(BridgeDatabase db, string id)
    {
        using var conn = db.Open();
        return Sql.Query(conn, """
            SELECT id, message_id, filename, mime_type, byte_size, sha256 FROM chat_attachment WHERE id = $id LIMIT 1;
            """,
            r => new ChatAttachment(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetString(5)),
            ("$id", id)).FirstOrDefault();
    }

    /// <summary>Where the bytes of an attachment are on this machine, or an empty string if they are gone.</summary>
    public static string PathOf(string dataDirectory, ChatAttachment attachment)
    {
        var path = Path.Combine(DirectoryFor(dataDirectory), attachment.Sha256);
        return File.Exists(path) ? path : "";
    }

    /// <summary>
    /// The name a person sees, cleaned to something that is safe to put in a header and on a disk.
    ///
    /// The bytes are stored under their hash, so the name is only ever a label - but a label travels: it comes back in
    /// a Content-Disposition header and becomes a file name when the owner opens it. Control characters, quotes, path
    /// separators and the Windows device names are the shapes that turn a label into something else, so they are
    /// removed here rather than trusted because the sender meant well.
    /// </summary>
    public static string SafeName(string? name)
    {
        var cleaned = new string((name ?? "").Where(c => c >= ' ' && c != '\u007f' && c != '"' && c != '\''
                                                        && c != '/' && c != ':' && c != '*' && c != '?'
                                                        && c != '<' && c != '>' && c != '|').ToArray()).Trim().TrimEnd('.');
        if (cleaned.Length == 0) return "attachment";
        if (cleaned.Length > 120)
        {
            var extension = Path.GetExtension(cleaned);
            if (extension.Length > 20) extension = "";
            cleaned = cleaned[..(120 - extension.Length)] + extension;
        }
        var stem = Path.GetFileNameWithoutExtension(cleaned);
        string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7",
                              "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
        return reserved.Contains(stem, StringComparer.OrdinalIgnoreCase) ? "file-" + cleaned : cleaned;
    }

    private static string MimeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".pdf" => "application/pdf",
        ".txt" or ".log" or ".md" => "text/plain",
        ".json" => "application/json",
        ".csv" => "text/csv",
        ".zip" => "application/zip",
        _ => "application/octet-stream"
    };
}
