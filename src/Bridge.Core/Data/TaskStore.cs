using System.IO;
using Bridge.Core.Domain;

namespace Bridge.Core.Data;

/// <summary>
/// Durable task persistence. A task is written before any work starts, leased while it runs, and
/// checkpointed at each step, so a dropped connection or a killed process leaves evidence instead of
/// a silent gap. Side-effecting work that started but never recorded a result becomes UNKNOWN and is
/// never replayed automatically.
/// </summary>
public sealed class TaskStore
{
    private readonly BridgeDatabase _db;
    private readonly ITaskWrites? _writes;

    /// <summary>
    /// The store, with the choice of writer made once for the installation.
    ///
    /// Every write below asks the writer first. A configured core means the core writes and this class does not: the
    /// table is one file both processes can open, and a table with two writers loses one of them. With no core at all the
    /// host writes, because a bridge with no core still has to run the work. Reads never go to the core - the runner
    /// reads its own task after every transition, and a read is not a write.
    /// </summary>
    public TaskStore(BridgeDatabase db, ITaskWrites? writes = null)
    {
        _db = db;
        _writes = writes;
    }

    /// <summary>True when the core is the writer, so a caller can say which one it is talking to.</summary>
    public bool WritesThroughCore => _writes is { UsesCore: true };

    /// <summary>
    /// The data directory the store writes to. The run loop needs it for the queues that live beside the
    /// database - steering from the phone is one - and threading a second copy of the options through
    /// every caller to reach the same string is how two of them end up disagreeing.
    /// </summary>
    public string DataDirectory => Path.GetDirectoryName(_db.DatabasePath) ?? ".";

    public TaskRecord Create(string toolName, string argumentsJson, string? idempotencyKey, int timeoutSeconds,
        string? parentId = null, int maxAttempts = 3, TaskState state = TaskState.Pending)
    {
        if (_writes is { UsesCore: true })
            return Get(_writes.Create(toolName, argumentsJson, idempotencyKey, timeoutSeconds, parentId, maxAttempts, state))
                   ?? throw new TaskWriteRefusedException("the task store wrote a task it cannot read back");

        var now = DateTimeOffset.UtcNow;
        var id = "task-" + Guid.NewGuid().ToString("N")[..16];

        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            var existing = FindByIdempotencyKey(idempotencyKey!);
            if (existing is not null) return existing;
        }

        using var conn = _db.Open();
        Sql.Exec(conn, """
            INSERT INTO task (id, parent_id, created_at, updated_at, state, tool_name, arguments_json,
                              idempotency_key, attempts, max_attempts, timeout_seconds)
            VALUES ($id, $parent, $created, $updated, $state, $tool, $args, $key, 0, $max, $timeout)
            """,
            ("$id", id), ("$parent", parentId), ("$created", now.ToString("O")), ("$updated", now.ToString("O")),
            ("$state", state.ToString()), ("$tool", toolName), ("$args", argumentsJson),
            ("$key", string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey), ("$max", maxAttempts),
            ("$timeout", timeoutSeconds));

        return Get(id)!;
    }

    public TaskRecord? Get(string id)
    {
        using var conn = _db.Open();
        var rows = Sql.Query(conn, "SELECT * FROM task WHERE id = $id", Map, ("$id", id));
        return rows.Count == 0 ? null : rows[0];
    }

    public TaskRecord? FindByIdempotencyKey(string key)
    {
        using var conn = _db.Open();
        var rows = Sql.Query(conn, "SELECT * FROM task WHERE idempotency_key = $key", Map, ("$key", key));
        return rows.Count == 0 ? null : rows[0];
    }

    public IReadOnlyList<TaskRecord> List(int limit = 100, TaskState? state = null)
    {
        using var conn = _db.Open();
        return state is null
            ? Sql.Query(conn, "SELECT * FROM task ORDER BY created_at DESC LIMIT $limit", Map, ("$limit", limit))
            : Sql.Query(conn, "SELECT * FROM task WHERE state = $state ORDER BY created_at DESC LIMIT $limit", Map,
                ("$state", state.ToString()), ("$limit", limit));
    }

    /// <summary>Takes a lease so two runners cannot execute the same task at once.</summary>
    public bool TryLease(string id, string owner, TimeSpan lease)
    {
        if (_writes is { UsesCore: true }) return _writes.TryLease(id, owner, lease);

        var now = DateTimeOffset.UtcNow;
        using var conn = _db.Open();
        var updated = Sql.Exec(conn, """
            UPDATE task SET lease_owner = $owner, lease_expires_at = $expires, updated_at = $now
            WHERE id = $id AND (lease_owner IS NULL OR lease_expires_at < $now OR lease_owner = $owner)
            """,
            ("$owner", owner), ("$expires", now.Add(lease).ToString("O")), ("$now", now.ToString("O")), ("$id", id));
        return updated > 0;
    }

    public void Transition(string id, TaskState state, string? error = null)
    {
        if (_writes is { UsesCore: true })
        {
            _writes.Transition(id, state, error);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        using var conn = _db.Open();
        var started = state == TaskState.Running ? now.ToString("O") : null;
        var finished = state is TaskState.Completed or TaskState.Failed or TaskState.Canceled ? now.ToString("O") : null;

        Sql.Exec(conn, """
            UPDATE task SET state = $state, updated_at = $now, error = COALESCE($error, error),
                   started_at = COALESCE(started_at, $started), finished_at = COALESCE($finished, finished_at)
            WHERE id = $id
            """,
            ("$state", state.ToString()), ("$now", now.ToString("O")), ("$error", error),
            ("$started", started), ("$finished", finished), ("$id", id));
    }

    public void Complete(string id, string? resultJson)
    {
        if (_writes is { UsesCore: true })
        {
            _writes.Complete(id, resultJson);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        using var conn = _db.Open();
        Sql.Exec(conn, """
            UPDATE task SET state = 'Completed', result_json = $result, updated_at = $now, finished_at = $now,
                   lease_owner = NULL, lease_expires_at = NULL
            WHERE id = $id
            """, ("$result", resultJson), ("$now", now.ToString("O")), ("$id", id));
    }

    public void Fail(string id, string error, TaskState state = TaskState.Failed)
    {
        if (_writes is { UsesCore: true })
        {
            _writes.Fail(id, error, state);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        using var conn = _db.Open();
        Sql.Exec(conn, """
            UPDATE task SET state = $state, error = $error, updated_at = $now, finished_at = $now,
                   lease_owner = NULL, lease_expires_at = NULL
            WHERE id = $id
            """, ("$state", state.ToString()), ("$error", error), ("$now", now.ToString("O")), ("$id", id));
    }

    public void IncrementAttempts(string id)
    {
        if (_writes is { UsesCore: true })
        {
            _writes.IncrementAttempts(id);
            return;
        }

        using var conn = _db.Open();
        Sql.Exec(conn, "UPDATE task SET attempts = attempts + 1, updated_at = $now WHERE id = $id",
            ("$now", DateTimeOffset.UtcNow.ToString("O")), ("$id", id));
    }

    public void Checkpoint(string id, string checkpointJson)
    {
        if (_writes is { UsesCore: true })
        {
            _writes.Checkpoint(id, checkpointJson);
            return;
        }

        using var conn = _db.Open();
        Sql.Exec(conn, "UPDATE task SET checkpoint_json = $checkpoint, updated_at = $now WHERE id = $id",
            ("$checkpoint", checkpointJson), ("$now", DateTimeOffset.UtcNow.ToString("O")), ("$id", id));
    }

    public void AddStep(string taskId, int sequence, string name, string state, string? outputJson = null, string? error = null)
    {
        if (_writes is { UsesCore: true })
        {
            _writes.AddStep(taskId, sequence, name, state, outputJson, error);
            return;
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        using var conn = _db.Open();
        Sql.Exec(conn, """
            INSERT INTO task_step (task_id, seq, name, state, started_at, finished_at, output_json, error)
            VALUES ($task, $seq, $name, $state, $now, $finished, $output, $error)
            """,
            ("$task", taskId), ("$seq", sequence), ("$name", name), ("$state", state), ("$now", now),
            ("$finished", state is "completed" or "failed" ? now : null), ("$output", outputJson), ("$error", error));
    }

    public IReadOnlyList<(int Seq, string Name, string State, string? Output, string? Error)> Steps(string taskId)
    {
        using var conn = _db.Open();
        return Sql.Query(conn, "SELECT seq, name, state, output_json, error FROM task_step WHERE task_id = $task ORDER BY seq",
            r => (r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetStringOrNull("output_json"), r.GetStringOrNull("error")),
            ("$task", taskId));
    }

    /// <summary>
    /// Tasks left Running with an expired lease mean the host died mid-flight. A task that had already
    /// started side-effecting work is moved to Unknown (its effect may or may not have happened);
    /// one that never started is safe to mark RecoveryRequired and run again.
    /// </summary>
    /// <summary>
    /// Reconciles tasks left behind by a previous process. A fresh host owns no leases, so on a
    /// single-host deployment (the shipping model) every Running task is an orphan regardless of
    /// whether its old lease has expired yet.
    /// </summary>
    public IReadOnlyList<TaskRecord> RecoverOrphans(bool assumeSingleRunner = true)
    {
        if (_writes is { UsesCore: true })
            return _writes.RecoverOrphans(assumeSingleRunner)
                .Select(id => Get(id))
                .Where(task => task is not null)
                .Select(task => task!)
                .ToList();

        var now = DateTimeOffset.UtcNow;
        var recovered = new List<TaskRecord>();
        using var conn = _db.Open();

        var orphans = assumeSingleRunner
            ? Sql.Query(conn, "SELECT * FROM task WHERE state IN ('Running','Pending')", Map)
            : Sql.Query(conn, "SELECT * FROM task WHERE state IN ('Running','Pending') AND (lease_expires_at IS NULL OR lease_expires_at < $now)",
                Map, ("$now", now.ToString("O")));

        foreach (var orphan in orphans)
        {
            var target = orphan.State == TaskState.Running ? TaskState.Unknown : TaskState.RecoveryRequired;
            Sql.Exec(conn, """
                UPDATE task SET state = $state, updated_at = $now, lease_owner = NULL, lease_expires_at = NULL,
                       error = COALESCE(error, $reason)
                WHERE id = $id
                """,
                ("$state", target.ToString()), ("$now", now.ToString("O")), ("$id", orphan.Id),
                ("$reason", target == TaskState.Unknown
                    ? "the host stopped while this task was running; the operation may or may not have taken effect"
                    : "the host stopped before this task started; it can be run again"));
            recovered.Add(Get(orphan.Id)!);
        }

        return recovered;
    }

    /// <summary>Resolves a task whose outcome was uncertain. Retry is only allowed when the caller says so.</summary>
    public TaskRecord? Resolve(string id, string decision, string? note)
    {
        var task = Get(id);
        if (task is null) return null;

        if (_writes is { UsesCore: true })
        {
            _writes.Resolve(id, decision, note);
            return Get(id);
        }

        switch ((decision ?? "").ToLowerInvariant())
        {
            case "completed":
                Complete(id, note ?? "{\"ok\":true,\"data\":\"marked completed by operator\"}");
                break;
            case "failed":
                Fail(id, note ?? "marked failed by operator");
                break;
            case "retry":
                using (var conn = _db.Open())
                {
                    Sql.Exec(conn, """
                        UPDATE task SET state = 'Pending', error = NULL, finished_at = NULL, updated_at = $now
                        WHERE id = $id
                        """, ("$now", DateTimeOffset.UtcNow.ToString("O")), ("$id", id));
                }
                break;
            default:
                throw new InvalidOperationException("decision must be completed, failed or retry");
        }

        return Get(id);
    }

    private static TaskRecord Map(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        r.GetString(r.GetOrdinal("id")),
        r.GetStringOrNull("parent_id"),
        DateTimeOffset.Parse(r.GetString(r.GetOrdinal("created_at"))),
        DateTimeOffset.Parse(r.GetString(r.GetOrdinal("updated_at"))),
        Enum.Parse<TaskState>(r.GetString(r.GetOrdinal("state"))),
        r.GetString(r.GetOrdinal("tool_name")),
        r.GetString(r.GetOrdinal("arguments_json")),
        r.GetStringOrNull("idempotency_key"),
        r.GetIntOrZero("attempts"),
        r.GetIntOrZero("max_attempts"),
        r.GetStringOrNull("lease_owner"),
        r.GetStringOrNull("lease_expires_at") is { } lease ? DateTimeOffset.Parse(lease) : null,
        r.GetStringOrNull("checkpoint_json"),
        r.GetStringOrNull("result_json"),
        r.GetStringOrNull("error"),
        r.GetStringOrNull("started_at") is { } started ? DateTimeOffset.Parse(started) : null,
        r.GetStringOrNull("finished_at") is { } finished ? DateTimeOffset.Parse(finished) : null,
        r.GetIntOrZero("timeout_seconds"));
}
