using System.Text.Json;

namespace Bridge.Core.Security;

/// <summary>A line the owner left from his phone for a running task.</summary>
public sealed record MobileNote(string Id, string TaskId, string Text, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt);

/// <summary>
/// The note queue behind the phone's one write.
///
/// It is deliberately not a tool call and not a task: a note is text a running session can read on its
/// next step, and nothing about it can start work, change a switch or approve anything. If the queue is
/// empty the session reads nothing, and a note nobody reads simply expires from view.
/// </summary>
public static class MobileNoteStore
{
    private static readonly object Gate = new();
    private const int MaxText = 500;

    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, "mobile.notes.json");

    public static IReadOnlyList<MobileNote> ReadAll(string dataDirectory)
    {
        lock (Gate)
        {
            var path = PathFor(dataDirectory);
            if (!File.Exists(path)) return Array.Empty<MobileNote>();
            try
            {
                return JsonSerializer.Deserialize<List<MobileNote>>(File.ReadAllText(path)) ?? new List<MobileNote>();
            }
            catch (Exception)
            {
                // An unreadable queue is an empty queue: losing a note is recoverable, serving a
                // half-written file to every session is not.
                return Array.Empty<MobileNote>();
            }
        }
    }

    public static MobileNote? Add(string dataDirectory, string? taskId, string? text, DateTimeOffset now)
    {
        var body = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        if (body.Length == 0) return null;
        if (body.Length > MaxText) body = body[..MaxText];

        var note = new MobileNote(
            Id: "note-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(),
            TaskId: (taskId ?? "").Trim(),
            Text: body,
            CreatedAt: now,
            ReadAt: null);

        lock (Gate)
        {
            var all = ReadAll(dataDirectory).Where(n => n.ReadAt is null || now - n.ReadAt.Value < TimeSpan.FromDays(7)).ToList();
            all.Add(note);
            Write(dataDirectory, all);
        }
        return note;
    }

    /// <summary>The notes a session has not read yet, oldest first.</summary>
    public static IReadOnlyList<MobileNote> Pending(string dataDirectory, string? taskId)
    {
        var wanted = (taskId ?? "").Trim();
        return ReadAll(dataDirectory)
            .Where(n => n.ReadAt is null && (wanted.Length == 0 || n.TaskId == wanted))
            .OrderBy(n => n.CreatedAt)
            .ToList();
    }

    public static bool MarkRead(string dataDirectory, string? id, DateTimeOffset now)
    {
        lock (Gate)
        {
            var all = ReadAll(dataDirectory).ToList();
            var index = all.FindIndex(n => n.Id == id);
            if (index < 0) return false;
            all[index] = all[index] with { ReadAt = now };
            Write(dataDirectory, all);
            return true;
        }
    }

    private static void Write(string dataDirectory, List<MobileNote> notes)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = PathFor(dataDirectory);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(notes));
        File.Move(temporary, path, overwrite: true);
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception) { }
    }
}
