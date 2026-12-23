using Bridge.Core.Data;
using Bridge.Core.Logging;

namespace Bridge.Mcp.Admin;

/// <summary>One step of a task, as the phone shows it.</summary>
public sealed record ProgressStep(int Seq, string Name, string State, string When);

/// <summary>A task, what it is made of, and the last few lines it produced.</summary>
public sealed record TaskProgress(
    string Id,
    string Tool,
    string State,
    string Age,
    IReadOnlyList<ProgressStep> Steps,
    IReadOnlyList<string> Log);

/// <summary>
/// "What is it doing right now" - the question a phone exists to answer.
///
/// The session list the page already had said which tool ran and how long ago it moved, which is the
/// difference between working and stuck, and nothing more. This reads the steps a task is actually made of
/// (`task_step`) and the last lines it wrote, so the owner can see a long job moving instead of guessing
/// from a timestamp.
///
/// Two rules shape everything here. The projection is read-only: it opens the database and the journal and
/// returns text, and there is no path from it to starting, stopping or changing a task. And every line goes
/// through <see cref="LogSanitizer"/> before it is returned - the projection never decides for itself what
/// is safe to show, because a second opinion is how a full path ends up on a phone.
/// </summary>
public static class ProgressProjection
{
    public const int MaxTasks = 3;
    public const int MaxSteps = 12;
    public const int MaxLogLines = 20;

    public static IReadOnlyList<TaskProgress> Recent(BridgeDatabase db, AuditJournal audit,
        int tasks = MaxTasks, int logLines = MaxLogLines)
    {
        var rows = new List<TaskProgress>();
        try
        {
            using var conn = db.Open();
            var ids = Sql.Query(conn, """
                SELECT id, state, tool_name, updated_at, started_at, finished_at
                FROM task ORDER BY updated_at DESC LIMIT $limit
                """,
                r => new
                {
                    Id = r.GetString(0),
                    State = r.GetString(1),
                    Tool = r.GetString(2),
                    UpdatedAt = r.IsDBNull(3) ? null : r.GetString(3),
                    StartedAt = r.IsDBNull(4) ? null : r.GetString(4),
                    FinishedAt = r.IsDBNull(5) ? null : r.GetString(5)
                },
                ("$limit", tasks));

            var journal = audit.Tail(200);
            foreach (var task in ids)
            {
                var steps = Sql.Query(conn, """
                    SELECT seq, name, state, COALESCE(finished_at, started_at, '')
                    FROM task_step WHERE task_id = $id ORDER BY seq LIMIT $limit
                    """,
                    r => new ProgressStep(r.GetInt32(0), r.GetString(1), r.GetString(2), Ago(r.GetString(3))),
                    ("$id", task.Id), ("$limit", MaxSteps));

                // The lines this task wrote. The journal carries the task id as the correlation id, which
                // is what makes "the log for this task" a fact rather than the last twenty lines of
                // whatever happened to run.
                var lines = journal
                    .Where(e => string.Equals(e.CorrelationId, task.Id, StringComparison.Ordinal))
                    .Take(logLines)
                    .Select(e => LogSanitizer.Line(Describe(e)))
                    .Where(text => text.Length > 0)
                    .ToList();

                if (lines.Count == 0)
                {
                    // No correlation id (older rows, or a task that has not written yet): the journal's
                    // own view of this tool, still sanitized, still capped.
                    lines = journal
                        .Where(e => string.Equals(e.ToolName, task.Tool, StringComparison.Ordinal))
                        .Take(logLines)
                        .Select(e => LogSanitizer.Line(Describe(e)))
                        .Where(text => text.Length > 0)
                        .ToList();
                }

                rows.Add(new TaskProgress(task.Id, task.Tool, task.State,
                    Ago(task.FinishedAt ?? task.UpdatedAt ?? task.StartedAt ?? ""), steps, lines));
            }
        }
        catch (Exception)
        {
            // A page that cannot show progress is worse than a page that says it could not read it.
            return rows;
        }
        return rows;
    }

    private static string Describe(Bridge.Core.Domain.AuditEvent entry)
        => entry.ToolName is { Length: > 0 }
            ? entry.ToolName + " " + entry.Decision + (entry.Detail.Length > 0 ? ": " + entry.Detail : "")
            : entry.Action + " " + entry.Decision + (entry.Detail.Length > 0 ? ": " + entry.Detail : "");

    internal static string Ago(string? timestamp)
    {
        if (string.IsNullOrWhiteSpace(timestamp)) return "just now";
        if (!DateTimeOffset.TryParse(timestamp, null, System.Globalization.DateTimeStyles.RoundtripKind, out var when))
            return "just now";
        var delta = DateTimeOffset.UtcNow - when;
        if (delta < TimeSpan.FromSeconds(45)) return "just now";
        if (delta < TimeSpan.FromMinutes(90)) return Math.Max(1, (int)delta.TotalMinutes) + "m ago";
        if (delta < TimeSpan.FromHours(36)) return (int)delta.TotalHours + "h ago";
        return (int)delta.TotalDays + "d ago";
    }
}
