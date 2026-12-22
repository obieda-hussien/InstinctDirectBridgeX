using System.ComponentModel;
using System.Text.Json;
using Bridge.Core.Domain;
using Bridge.Core.Logging;
using Bridge.Engines;
using Bridge.Mcp.Runtime;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Bridge.Mcp.Tools;

/// <summary>
/// Durable task tools. Every call is written to SQLite before it runs, so a dropped connection leaves
/// a record with a state rather than a silent gap, and a batch records one row per step.
/// </summary>
[McpServerToolType]
public sealed class TaskTools
{
    private readonly TaskRunner _runner;
    private readonly AuditJournal _audit;
    private readonly ILogger<TaskTools> _logger;

    public TaskTools(TaskRunner runner, AuditJournal audit, ILogger<TaskTools> logger)
    {
        _runner = runner;
        _audit = audit;
        _logger = logger;
    }

    /// <summary>
    /// The same durable task as tasks.start, but it returns as soon as the row exists instead of
    /// holding the request open for the whole run.
    ///
    /// The notification that follows is best effort - see TaskNotification for why - so the response
    /// names the task id and the tool that answers authoritatively. A client that gets no notification
    /// is not broken; it is polling, which is what it would have done anyway.
    /// </summary>
    [McpServerTool(Name = "tasks.start_async"), Description("Starts a bridge tool as a durable task and returns immediately with the task id. The task row is written before the work starts, exactly as tasks.start. A notification is sent to this client when the task finishes, when the transport can deliver one; tasks.status is the authoritative answer either way.")]
    public string StartAsync(
        McpServer server,
        [Description("Tool name, for example shell.run")] string tool,
        [Description("Tool arguments as a JSON object")] string? arguments_json = null,
        [Description("Idempotency key; a repeat with the same key returns the existing task")] string? idempotency_key = null,
        [Description("Timeout in seconds")] int? timeout_seconds = null) => ToolResult.Guard(() =>
    {
        var json = string.IsNullOrWhiteSpace(arguments_json) ? "{}" : arguments_json!;
        try { using var parsed = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new BridgeToolException("tasks.bad_arguments_json", ex.Message); }

        var task = _runner.Create(tool, json, idempotency_key, timeout_seconds);

        // The request that created the task ends here, so its cancellation token must not reach the
        // work: a client hanging up is not a reason to abandon a command that may already have run.
        _ = Task.Run(async () =>
        {
            var finished = await _runner.RunAsync(task, CancellationToken.None).ConfigureAwait(false);
            await TaskNotifier.SendAsync(server, finished, _audit, _logger).ConfigureAwait(false);
        }, CancellationToken.None);

        return new
        {
            task_id = task.Id,
            tool = task.ToolName,
            state = task.State.ToString(),
            created_at = task.CreatedAt.ToString("O"),
            notification = TaskNotification.Method + " (best effort: delivered only while this client holds an open stream)",
            authoritative = "tasks.status with this task_id"
        };
    });

    [McpServerTool(Name = "tasks.start"), Description("Runs any bridge tool as a durable task: the task row is written before the work starts, side effects are checkpointed first, and an interrupted run is marked Unknown instead of being replayed. Pass an idempotency_key to make a repeat call return the original task.")]
    public async Task<string> Start(
        [Description("Tool name, for example shell.run")] string tool,
        [Description("Tool arguments as a JSON object")] string? arguments_json = null,
        [Description("Idempotency key; a repeat with the same key returns the existing task")] string? idempotency_key = null,
        [Description("Timeout in seconds")] int? timeout_seconds = null,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var json = string.IsNullOrWhiteSpace(arguments_json) ? "{}" : arguments_json!;
        try { using var parsed = JsonDocument.Parse(json); } catch (JsonException ex)
        {
            throw new BridgeToolException("tasks.bad_arguments_json", ex.Message);
        }

        var task = _runner.Create(tool, json, idempotency_key, timeout_seconds);
        var finished = await _runner.RunAsync(task, cancellationToken);
        return Summarise(finished);
    });

    [McpServerTool(Name = "tasks.batch"), Description("Runs several tool calls in order as one durable task, with a child task and a step row per call. Stops at the first failure.")]
    public async Task<string> Batch(
        [Description("JSON array of {tool, arguments} objects")] string steps_json,
        [Description("Idempotency key for the whole batch")] string? idempotency_key = null,
        [Description("Timeout in seconds per step")] int? timeout_seconds = null,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        List<BatchStep> steps;
        try
        {
            using var document = JsonDocument.Parse(steps_json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new BridgeToolException("tasks.bad_steps", "steps_json must be a JSON array");
            steps = document.RootElement.EnumerateArray().Select(entry => new BatchStep(
                entry.TryGetProperty("tool", out var tool) ? tool.GetString() ?? "" : "",
                entry.TryGetProperty("arguments", out var args) ? args.Clone() : JsonDocument.Parse("{}").RootElement.Clone())).ToList();
        }
        catch (JsonException ex)
        {
            throw new BridgeToolException("tasks.bad_steps", ex.Message);
        }

        if (steps.Count == 0) throw new BridgeToolException("tasks.empty_batch", "steps_json contained no steps");
        if (steps.Any(s => string.IsNullOrWhiteSpace(s.Tool))) throw new BridgeToolException("tasks.bad_steps", "every step needs a tool");

        var (parent, children) = await _runner.RunBatchAsync(steps, idempotency_key, timeout_seconds, cancellationToken);
        return new
        {
            task_id = parent.Id,
            state = parent.State.ToString(),
            error = parent.Error,
            steps = children.Select(c => new { id = c.Id, tool = c.ToolName, state = c.State.ToString(), error = c.Error })
        };
    });

    [McpServerTool(Name = "tasks.status"), Description("State, attempts, checkpoint and error for one task, plus its step rows.")]
    public string Status([Description("Task id")] string task_id) => ToolResult.Guard(() =>
    {
        var task = _runner.Store.Get(task_id) ?? throw new BridgeToolException("tasks.not_found", "no task " + task_id);
        var steps = _runner.Store.Steps(task_id);
        return new
        {
            task = Summarise(task),
            steps = steps.Select(s => new { seq = s.Seq, name = s.Name, state = s.State, error = s.Error })
        };
    });

    [McpServerTool(Name = "tasks.result"), Description("The recorded result of a finished task. Evidence retrieval: nothing is recomputed.")]
    public string Result([Description("Task id")] string task_id) => ToolResult.Guard(() =>
    {
        var task = _runner.Store.Get(task_id) ?? throw new BridgeToolException("tasks.not_found", "no task " + task_id);
        return new { task_id = task.Id, state = task.State.ToString(), result = task.ResultJson, error = task.Error };
    });

    [McpServerTool(Name = "tasks.list"), Description("Recent tasks, newest first, optionally filtered by state.")]
    public string List(
        [Description("Maximum rows")] int limit = 50,
        [Description("Pending, Running, Completed, Failed, Canceled, Unknown, RecoveryRequired, AwaitingApproval")] string? state = null) => ToolResult.Guard(() =>
    {
        TaskState? filter = null;
        if (!string.IsNullOrWhiteSpace(state) && Enum.TryParse<TaskState>(state, true, out var parsed)) filter = parsed;
        var tasks = _runner.Store.List(Math.Clamp(limit, 1, 500), filter);
        return new { count = tasks.Count, tasks = tasks.Select(Summarise) };
    });

    [McpServerTool(Name = "tasks.cancel"), Description("Cancels a task that has not finished. A task already running in another process is marked Canceled and will be recorded as Unknown if it turns out to have run.")]
    public string Cancel([Description("Task id")] string task_id) => ToolResult.Guard(() =>
    {
        var task = _runner.Store.Get(task_id) ?? throw new BridgeToolException("tasks.not_found", "no task " + task_id);
        if (task.State is TaskState.Completed or TaskState.Failed or TaskState.Canceled)
            return new { task_id, state = task.State.ToString(), changed = false };

        _runner.Store.Fail(task_id, "canceled by request", TaskState.Canceled);
        return new { task_id, state = TaskState.Canceled.ToString(), changed = true };
    });

    [McpServerTool(Name = "tasks.recover"), Description("Finds tasks orphaned by a host restart. Running tasks become Unknown (their effect may or may not have happened); unstarted ones become RecoveryRequired.")]
    public string Recover() => ToolResult.Guard(() =>
    {
        var recovered = _runner.RecoverOnStartup();
        return new
        {
            recovered = recovered.Count,
            tasks = recovered.Select(Summarise)
        };
    });

    [McpServerTool(Name = "tasks.resolve"), Description("Resolves a task whose outcome was uncertain: mark it completed, mark it failed, or explicitly allow a retry. This is the only way an Unknown task can run again.")]
    public string Resolve(
        [Description("Task id")] string task_id,
        [Description("completed, failed or retry")] string decision,
        [Description("Optional note recorded with the decision")] string? note = null) => ToolResult.Guard(() =>
    {
        try
        {
            var task = _runner.Store.Resolve(task_id, decision, note)
                       ?? throw new BridgeToolException("tasks.not_found", "no task " + task_id);
            return Summarise(task);
        }
        catch (InvalidOperationException ex)
        {
            throw new BridgeToolException("tasks.bad_decision", ex.Message);
        }
    });

    private static object Summarise(TaskRecord task) => new
    {
        task_id = task.Id,
        parent_id = task.ParentId,
        tool = task.ToolName,
        state = task.State.ToString(),
        attempts = task.Attempts,
        max_attempts = task.MaxAttempts,
        created_at = task.CreatedAt.ToString("O"),
        updated_at = task.UpdatedAt.ToString("O"),
        finished_at = task.FinishedAt?.ToString("O"),
        checkpoint = task.CheckpointJson,
        error = task.Error
    };
}
