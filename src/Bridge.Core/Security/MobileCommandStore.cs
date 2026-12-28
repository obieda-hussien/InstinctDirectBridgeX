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
    string? Result = null,
    /// <summary>Who took it for work. Empty when the claim did not say, and then any session may answer: the
    /// phone's own label lives in <see cref="By"/> and is not an identity for the answer.</summary>
    string? ClaimedBy = null);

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
    /// <summary>A session took the instruction and never came back. It stays in the history with the reason,
    /// because an instruction that vanishes is one the owner cannot tell from one that was never sent.</summary>
    public const string Abandoned = "abandoned";

    /// <summary>How long a claimed instruction is given before it is closed as abandoned.</summary>
    public static readonly TimeSpan ClaimLifetime = TimeSpan.FromDays(1);

    /// <summary>Long enough for a paragraph, short enough that the queue stays a queue.</summary>
    public const int MaxText = 2000;

    /// <summary>The answer is for a phone screen: a summary, not a log.</summary>
    public const int MaxResult = 4000;

    private const int KeepFinished = 50;
    private static readonly object Gate = new();

    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, "mobile.commands.json");

    /// <summary>Where a bad queue file is put, and where the note about it lives.</summary>
    public static string QuarantinePath(string dataDirectory, DateTimeOffset now) =>
        Path.Combine(dataDirectory, "mobile.commands.corrupt-" + now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'") + ".json");

    private static string NotePath(string dataDirectory) =>
        Path.Combine(dataDirectory, "mobile.commands.recovered.txt");

    /// <summary>
    /// What is wrong with the file itself, in a sentence, or null when nothing is.
    ///
    /// This is the difference between a queue that is empty and a queue that could not be read. The old read
    /// path answered "empty" to both, so the next write put an empty list over the file and every waiting
    /// instruction and every answer disappeared without a word.
    /// </summary>
    public static string? Problem(string dataDirectory)
    {
        lock (Gate)
        {
            var note = NotePath(dataDirectory);
            if (File.Exists(note))
            {
                try
                {
                    var text = File.ReadAllText(note).Trim();
                    if (text.Length > 0) return text;
                }
                catch (Exception) { /* a note that cannot be read is not a reason to fail a read */ }
            }
            if (!File.Exists(PathFor(dataDirectory))) return null;
            return TryRead(dataDirectory, out _, out var error) ? null : error;
        }
    }

    /// <summary>Reads the file. False means the file is there and is not usable; the bytes are left alone.</summary>
    private static bool TryRead(string dataDirectory, out List<MobileCommand> commands, out string? error)
    {
        commands = new List<MobileCommand>();
        error = null;
        var path = PathFor(dataDirectory);
        if (!File.Exists(path)) return true;
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = "the queue file could not be read (" + exception.GetType().Name + ")";
            return false;
        }
        if (string.IsNullOrWhiteSpace(text)) return true;
        try
        {
            commands = JsonSerializer.Deserialize<List<MobileCommand>>(text) ?? new List<MobileCommand>();
            return true;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            error = "the queue file is not readable as a command list";
            return false;
        }
    }

    public static IReadOnlyList<MobileCommand> ReadAll(string dataDirectory)
    {
        lock (Gate)
        {
            // A read never changes the file: what it does instead is refuse to pretend. The bad bytes stay
            // where they are until a write sets them aside, and Problem() says so in the meantime.
            return TryRead(dataDirectory, out var commands, out _) ? commands : Array.Empty<MobileCommand>();
        }
    }

    /// <summary>
    /// The list a write starts from. A file that cannot be parsed is set aside, by name, and the queue starts
    /// again; a file that cannot even be set aside stops the write, because overwriting it is the one outcome
    /// that destroys the owner's instructions.
    /// </summary>
    private static List<MobileCommand>? LoadForWrite(string dataDirectory, DateTimeOffset now, out string? problem)
    {
        problem = null;
        if (TryRead(dataDirectory, out var commands, out var error)) return commands;
        var path = PathFor(dataDirectory);
        var aside = QuarantinePath(dataDirectory, now);
        try
        {
            Directory.CreateDirectory(dataDirectory);
            File.Move(path, aside, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            problem = error + "; it could not be set aside (" + exception.GetType().Name
                + "), so nothing was written and the file is unchanged";
            return null;
        }
        problem = error + "; it was set aside as " + Path.GetFileName(aside) + " and the queue started empty";
        try
        {
            File.WriteAllText(NotePath(dataDirectory), problem + " (" + now.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss") + " UTC)");
        }
        catch (Exception) { /* the sentence is also returned and logged by the caller */ }
        return new List<MobileCommand>();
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
            var all = LoadForWrite(dataDirectory, now, out _);
            if (all is null) return null;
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
        var finished = all.Where(c => c.State is Done or Failed or Abandoned)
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
            var all = LoadForWrite(dataDirectory, now, out _);
            if (all is null) return null;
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
            var claimer = (by ?? "").Trim();
            all[index] = all[index] with
            {
                State = Claimed,
                ClaimedAt = now,
                ClaimedBy = claimer.Length == 0 ? all[index].ClaimedBy : claimer
            };
            Write(dataDirectory, Prune(all, now));
            return all[index];
        }
    }

    /// <summary>Writes the answer back. A command that was never claimed can still be completed: an agent that
    /// answered in one step should not have to claim first.</summary>
    public static MobileCommand? Complete(string dataDirectory, string? id, bool ok, string? result, DateTimeOffset now,
        string? by = null) => CompleteChecked(dataDirectory, id, ok, result, now, by).Command;

    /// <summary>
    /// The same write, with the reason when it does not happen.
    ///
    /// A claimed instruction belongs to the session that claimed it: another session answering it would be
    /// answering work it never did, and the phone would read an answer to a question somebody else asked. So a
    /// completion has to name the same worker the claim named, and a completion that names nobody cannot be
    /// matched to a claim at all.
    /// </summary>
    public static (MobileCommand? Command, string? Refusal) CompleteChecked(string dataDirectory, string? id, bool ok,
        string? result, DateTimeOffset now, string? by = null)
    {
        lock (Gate)
        {
            var all = LoadForWrite(dataDirectory, now, out _);
            if (all is null) return (null, "the queue file could not be written, so nothing was recorded");
            var index = all.FindIndex(c => c.Id == (id ?? "").Trim() && c.State is Pending or Claimed);
            if (index < 0) return (null, "no open command had that id");

            var command = all[index];
            var who = (by ?? "").Trim();
            if (command.State == Claimed && !string.IsNullOrWhiteSpace(command.ClaimedBy))
            {
                if (who.Length == 0)
                    return (null, "this command was taken by " + command.ClaimedBy
                        + "; say who is completing it with by=<the same name>");
                if (!string.Equals(command.ClaimedBy, who, StringComparison.OrdinalIgnoreCase))
                    return (null, "this command was taken by " + command.ClaimedBy + ", so only that session can answer it");
            }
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
            return (all[index], null);
        }
    }

    /// <summary>Open commands stay; finished ones are capped so the file cannot grow without limit.</summary>
    private static List<MobileCommand> Prune(List<MobileCommand> all, DateTimeOffset now)
    {
        // A claim that was never answered is closed, not deleted. The session that took it is gone, and the
        // owner is owed the difference between "nobody has looked at this yet" and "something took it and
        // dropped it" - the first is a queue, the second is a fault, and only one of them was ever visible.
        var closed = new List<MobileCommand>();
        var open = new List<MobileCommand>();
        foreach (var command in all)
        {
            if (command.State == Claimed && command.ClaimedAt is not null
                && now - command.ClaimedAt.Value >= ClaimLifetime)
            {
                closed.Add(command with
                {
                    State = Abandoned,
                    Ok = false,
                    Result = "Whoever took this never finished it, so it was closed after a day. Ask again if it still matters.",
                    FinishedAt = command.ClaimedAt.Value + ClaimLifetime
                });
            }
            else if (command.State is Pending or Claimed)
            {
                open.Add(command);
            }
        }

        var finished = all.Where(c => c.State is Done or Failed).Concat(closed)
            .OrderByDescending(c => c.FinishedAt ?? c.CreatedAt)
            .Take(KeepFinished)
            .ToList();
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
