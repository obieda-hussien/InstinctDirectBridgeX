using System.Text.Json;

namespace Bridge.Core.Security;

/// <summary>One instruction the owner typed on his phone, and what became of it.</summary>
public sealed record MobileCommand(
    string Id,
    string Text,
    string By,
    DateTimeOffset CreatedAt,
    string State,
    DateTimeOffset? ClaimedAt = null,
    DateTimeOffset? FinishedAt = null,
    bool? Ok = null,
    string? Result = null);

/// <summary>
/// The queue behind the phone's composer: an instruction in the owner's own words, waiting for the agent on
/// this machine to pick it up.
///
/// It is a queue and not an execution. The bridge never interprets this text and never turns it into a tool
/// call: the agent claims it, does the work with the same tools, the same profile and the same confirmation
/// gate it uses for anything else, and writes the answer back. That split is the whole safety story - a
/// phone can ask, and only the gate can let the answer touch the machine.
/// </summary>
public static class MobileCommandStore
{
    public const string Pending = "pending";
    public const string Claimed = "claimed";
    public const string Done = "done";
    public const string Failed = "failed";

    /// <summary>Long enough for a paragraph, short enough that the queue stays a queue.</summary>
    public const int MaxText = 2000;

    /// <summary>The answer is for a phone screen: a summary, not a log.</summary>
    public const int MaxResult = 4000;

    private const int KeepFinished = 50;
    private static readonly object Gate = new();

    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, "mobile.commands.json");

    public static IReadOnlyList<MobileCommand> ReadAll(string dataDirectory)
    {
        lock (Gate)
        {
            var path = PathFor(dataDirectory);
            if (!File.Exists(path)) return Array.Empty<MobileCommand>();
            try
            {
                return JsonSerializer.Deserialize<List<MobileCommand>>(File.ReadAllText(path)) ?? new List<MobileCommand>();
            }
            catch (Exception)
            {
                // An unreadable queue is an empty queue: losing one instruction is recoverable, and serving a
                // half-written file to an agent is not.
                return Array.Empty<MobileCommand>();
            }
        }
    }

    public static MobileCommand? Add(string dataDirectory, string? text, string? by, DateTimeOffset now)
    {
        var body = (text ?? "").Replace("\r\n", "\n").Trim();
        if (body.Length == 0) return null;
        if (body.Length > MaxText) body = body[..MaxText];

        var command = new MobileCommand(
            Id: "cmd-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(),
            Text: body,
            By: (by ?? "").Trim(),
            CreatedAt: now,
            State: Pending);

        lock (Gate)
        {
            var all = ReadAll(dataDirectory).ToList();
            all.Add(command);
            Write(dataDirectory, Prune(all, now));
        }
        return command;
    }

    /// <summary>What is still waiting to be taken. Named Waiting rather than Pending because the state's own
    /// name is Pending, and one identifier cannot be both.</summary>
    public static IReadOnlyList<MobileCommand> Waiting(string dataDirectory) =>
        ReadAll(dataDirectory).Where(c => c.State == Pending).OrderBy(c => c.CreatedAt).ToList();

    /// <summary>What the phone shows: what is still open, and the newest answers, newest first.</summary>
    public static IReadOnlyList<MobileCommand> Recent(string dataDirectory, int count)
    {
        var all = ReadAll(dataDirectory);
        var open = all.Where(c => c.State is Pending or Claimed).OrderBy(c => c.CreatedAt);
        var finished = all.Where(c => c.State is Done or Failed)
            .OrderByDescending(c => c.FinishedAt ?? c.CreatedAt)
            .Take(Math.Max(0, count));
        return open.Concat(finished).ToList();
    }

    /// <summary>
    /// Takes one command for work. A named id must still be pending; no id takes the oldest. Claiming is what
    /// stops two sessions from doing the same instruction twice.
    /// </summary>
    public static MobileCommand? Claim(string dataDirectory, string? id, string? by, DateTimeOffset now)
    {
        lock (Gate)
        {
            var all = ReadAll(dataDirectory).ToList();
            var wanted = (id ?? "").Trim();
            var index = wanted.Length == 0
                ? all.FindIndex(c => c.State == Pending)
                : all.FindIndex(c => c.Id == wanted && c.State == Pending);
            if (index < 0) return null;
            // Oldest first when no id was named: a queue, not a stack.
            if (wanted.Length == 0)
            {
                var oldest = all.Where(c => c.State == Pending).OrderBy(c => c.CreatedAt).First();
                index = all.FindIndex(c => c.Id == oldest.Id);
            }
            all[index] = all[index] with { State = Claimed, ClaimedAt = now, By = (by ?? all[index].By).Trim() };
            Write(dataDirectory, Prune(all, now));
            return all[index];
        }
    }

    /// <summary>Writes the answer back. A command that was never claimed can still be completed: an agent that
    /// answered in one step should not have to claim first.</summary>
    public static MobileCommand? Complete(string dataDirectory, string? id, bool ok, string? result, DateTimeOffset now)
    {
        lock (Gate)
        {
            var all = ReadAll(dataDirectory).ToList();
            var index = all.FindIndex(c => c.Id == (id ?? "").Trim() && c.State is Pending or Claimed);
            if (index < 0) return null;
            var text = (result ?? "").Trim();
            if (text.Length > MaxResult) text = text[..MaxResult];
            all[index] = all[index] with
            {
                State = ok ? Done : Failed,
                Ok = ok,
                Result = text,
                FinishedAt = now
            };
            Write(dataDirectory, Prune(all, now));
            return all[index];
        }
    }

    /// <summary>Open commands stay; finished ones are capped so the file cannot grow without limit.</summary>
    private static List<MobileCommand> Prune(List<MobileCommand> all, DateTimeOffset now)
    {
        var open = all.Where(c => c.State is Pending or Claimed).ToList();
        var finished = all.Where(c => c.State is Done or Failed)
            .OrderByDescending(c => c.FinishedAt ?? c.CreatedAt)
            .Take(KeepFinished)
            .ToList();
        // Anything claimed but never finished ages out after a day: the session that took it is gone.
        open = open.Where(c => c.ClaimedAt is null || now - c.ClaimedAt.Value < TimeSpan.FromDays(1)).ToList();
        return open.OrderBy(c => c.CreatedAt).Concat(finished).ToList();
    }

    private static void Write(string dataDirectory, List<MobileCommand> commands)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = PathFor(dataDirectory);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(commands));
        File.Move(temporary, path, overwrite: true);
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception) { }
    }
}
