using System.Security.Cryptography;
using System.Text.Json;

namespace Bridge.Core.Security;

/// <summary>One instruction the owner sent from his phone about a running task.</summary>
public sealed record MobileSteer(string Id, string TaskId, string Action, string Text, DateTimeOffset CreatedAt, DateTimeOffset? ConsumedAt);

/// <summary>
/// Steering: what the phone may say to a session that is already running.
///
/// Three actions and no more - a note, a redirect of the next step, and a stop. The schema is fixed
/// because a queue that takes arbitrary JSON is a second tool API with none of the gate's checks: here the
/// only things that travel are a task id, one of three words, and up to 500 characters of text.
///
/// A steering entry can end work and can change what the next step is asked to do. It cannot start work,
/// approve a request, change a switch, or reach a tool: the run loop reads it between steps, and the gate
/// is still the gate.
/// </summary>
public static class MobileSteerStore
{
    public const string Note = "note";
    public const string Redirect = "redirect";
    public const string Stop = "stop";

    public static readonly string[] Actions = { Note, Redirect, Stop };

    public const int MaxText = 500;

    private static readonly object Gate = new();

    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, "mobile.steering.json");

    public static bool IsAction(string? action) =>
        action is not null && Actions.Contains(action.Trim().ToLowerInvariant());

    public static IReadOnlyList<MobileSteer> ReadAll(string dataDirectory)
    {
        lock (Gate)
        {
            var path = PathFor(dataDirectory);
            if (!File.Exists(path)) return Array.Empty<MobileSteer>();
            try
            {
                return JsonSerializer.Deserialize<List<MobileSteer>>(File.ReadAllText(path)) ?? new List<MobileSteer>();
            }
            catch (Exception)
            {
                // An unreadable queue is an empty queue: losing one instruction is recoverable, handing a
                // half-written file to a run loop is not.
                return Array.Empty<MobileSteer>();
            }
        }
    }

    public static MobileSteer? Add(string dataDirectory, string? taskId, string? action, string? text, DateTimeOffset now)
    {
        var verb = (action ?? "").Trim().ToLowerInvariant();
        if (!IsAction(verb)) return null;

        var body = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        if (body.Length > MaxText) body = body[..MaxText];
        // A note with nothing in it says nothing; a stop does not need words.
        if (body.Length == 0 && verb != Stop) return null;

        var steer = new MobileSteer(
            Id: "steer-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(),
            TaskId: (taskId ?? "").Trim(),
            Action: verb,
            Text: body,
            CreatedAt: now,
            ConsumedAt: null);

        lock (Gate)
        {
            var all = ReadAll(dataDirectory)
                .Where(s => s.ConsumedAt is null || now - s.ConsumedAt.Value < TimeSpan.FromDays(7))
                .ToList();
            all.Add(steer);
            Write(dataDirectory, all);
        }
        return steer;
    }

    /// <summary>
    /// Takes the instructions waiting for one task, oldest first, and marks them consumed. A stop stays in
    /// the answer even if a later one already consumed it: stopping twice is not an error, and a run loop
    /// that misses a stop because another reader got there first would be the worst kind of bug.
    /// </summary>
    public static IReadOnlyList<MobileSteer> TakeFor(string dataDirectory, string taskId, DateTimeOffset now)
    {
        lock (Gate)
        {
            var all = ReadAll(dataDirectory);
            var mine = all
                .Where(s => string.Equals(s.TaskId, taskId, StringComparison.Ordinal) && s.ConsumedAt is null)
                .OrderBy(s => s.CreatedAt)
                .ToList();
            if (mine.Count == 0) return Array.Empty<MobileSteer>();

            var consumed = new HashSet<string>(mine.Select(s => s.Id), StringComparer.Ordinal);
            var updated = all.Select(s => consumed.Contains(s.Id) ? s with { ConsumedAt = now } : s).ToList();
            Write(dataDirectory, updated);
            return mine;
        }
    }

    /// <summary>Instructions a session can read without consuming them, for the page and the journal.</summary>
    public static IReadOnlyList<MobileSteer> Waiting(string dataDirectory) =>
        ReadAll(dataDirectory).Where(s => s.ConsumedAt is null).ToList();

    private static void Write(string dataDirectory, List<MobileSteer> all)
    {
        var path = PathFor(dataDirectory);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(all));
        File.Move(temporary, path, overwrite: true);
    }
}
