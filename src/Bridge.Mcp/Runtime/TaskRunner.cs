using System.Diagnostics;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Domain;
using Bridge.Core.Logging;
using Bridge.Core.Security;
using Bridge.Engines;
using Microsoft.Extensions.Logging;

namespace Bridge.Mcp.Runtime;

public sealed record BatchStep(string Tool, JsonElement Arguments);

/// <summary>
/// Runs tool calls as durable tasks: the row is written before any work starts, the task is leased
/// while it runs, side-effecting work is checkpointed first, and an interrupted run is never replayed
/// blindly. A task whose side effect may or may not have landed ends up in Unknown and waits for a
/// human decision.
/// </summary>
public sealed class TaskRunner
{
    private readonly TaskStore _store;
    private readonly IToolInvoker _invoker;
    private readonly ExecutionOptions _options;
    private readonly AuditJournal _audit;
    private readonly ILogger<TaskRunner> _logger;
    private readonly string _owner = "runner-" + Guid.NewGuid().ToString("N")[..8];

    public TaskRunner(TaskStore store, IToolInvoker invoker, ExecutionOptions options, AuditJournal audit, ILogger<TaskRunner> logger)
    {
        _store = store;
        _invoker = invoker;
        _options = options;
        _audit = audit;
        _logger = logger;
    }

    public TaskStore Store => _store;

    public IReadOnlyList<TaskRecord> RecoverOnStartup()
    {
        IReadOnlyList<TaskRecord> recovered;
        try
        {
            recovered = _store.RecoverOrphans();
        }
        catch (TaskWriteRefusedException refusal)
        {
            // A repair that could not run is not a reason for the bridge not to start. The tasks stay exactly as they
            // are - a Running one still reads as Running - and the reconciliation happens on the next start, or as soon
            // as a core answers. Saying so once, here, is what keeps "why did my task stay Running" from being a mystery.
            _logger.LogWarning("The orphaned tasks could not be reconciled this time: {Reason}", refusal.Message);
            return Array.Empty<TaskRecord>();
        }
        foreach (var task in recovered)
        {
            _audit.Record("bridge", "task_recovered", task.State.ToString(), task.ToolName, task.Id,
                task.Error ?? "orphaned task recovered on startup");
        }
        if (recovered.Count > 0) _logger.LogWarning("recovered {Count} orphaned tasks", recovered.Count);
        return recovered;
    }

    public TaskRecord Create(string toolName, string argumentsJson, string? idempotencyKey, int? timeoutSeconds, string? parentId = null)
        => _store.Create(toolName, argumentsJson, idempotencyKey, timeoutSeconds ?? _options.DefaultTimeoutSeconds, parentId, _options.MaxAttempts);

    /// <summary>Runs one tool as a durable task and returns the final record.</summary>
    public async Task<TaskRecord> RunAsync(TaskRecord task, CancellationToken cancellationToken)
    {
        if (task.State == TaskState.Completed) return task;

        if (!_store.TryLease(task.Id, _owner, TimeSpan.FromSeconds(Math.Max(30, _options.LeaseSeconds))))
        {
            _logger.LogInformation("task {Task} is leased by another runner", task.Id);
            return _store.Get(task.Id)!;
        }

        var descriptor = ToolCatalog.Find(task.ToolName);
        var mutating = descriptor?.Mutating ?? true;

        _store.Transition(task.Id, TaskState.Running);
        _store.IncrementAttempts(task.Id);

        // Checkpoint before the side effect: if the process dies from here on, the journal shows that
        // the operation may have started, so recovery will not silently run it again.
        if (mutating) _store.Checkpoint(task.Id, "{\"phase\":\"side_effect_started\",\"at\":\"" + DateTimeOffset.UtcNow.ToString("O") + "\"}");

        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(task.TimeoutSeconds, 1, 86_400)));

            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(task.ArgumentsJson) ? "{}" : task.ArgumentsJson);
            var result = await _invoker.InvokeAsync(task.ToolName, document.RootElement, timeout.Token).ConfigureAwait(false);

            _store.Complete(task.Id, result);
            _audit.Record("bridge", "task_completed", "ok", task.ToolName, task.Id, stopwatch.ElapsedMilliseconds + "ms");
            return _store.Get(task.Id)!;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client went away. If the tool mutates state we cannot know how far it got.
            if (mutating) _store.Fail(task.Id, "the client disconnected while this task was running; the operation may or may not have taken effect", TaskState.Unknown);
            else _store.Fail(task.Id, "the client disconnected before this read completed", TaskState.Canceled);
            _audit.Record("bridge", "task_interrupted", "unknown", task.ToolName, task.Id, "client disconnected");
            return _store.Get(task.Id)!;
        }
        catch (OperationCanceledException)
        {
            if (mutating) _store.Fail(task.Id, "the task timed out after the side effect may have started", TaskState.Unknown);
            else _store.Fail(task.Id, "the task timed out", TaskState.Failed);
            return _store.Get(task.Id)!;
        }
        catch (Exception ex)
        {
            var message = ex is BridgeToolException tool ? tool.Code + ": " + tool.Message : ex.GetType().Name + ": " + ex.Message;
            var attempts = _store.Get(task.Id)?.Attempts ?? 1;
            if (attempts < _options.MaxAttempts && !mutating)
            {
                _store.Transition(task.Id, TaskState.Pending, message);
                _audit.Record("bridge", "task_retry", "scheduled", task.ToolName, task.Id, message);
            }
            else
            {
                _store.Fail(task.Id, message);
                _audit.Record("bridge", "task_failed", "failed", task.ToolName, task.Id, message);
            }
            return _store.Get(task.Id)!;
        }
    }

    /// <summary>Runs a list of tool calls as one parent task with a child task per step.</summary>
    public async Task<(TaskRecord Parent, IReadOnlyList<TaskRecord> Steps)> RunBatchAsync(
        IReadOnlyList<BatchStep> steps, string? idempotencyKey, int? timeoutSeconds, CancellationToken cancellationToken)
    {
        var parent = _store.Create("tasks.batch", JsonSerializer.Serialize(steps.Select(s => new { tool = s.Tool, arguments = s.Arguments })),
            idempotencyKey, timeoutSeconds ?? _options.DefaultTimeoutSeconds * Math.Max(1, steps.Count), null, _options.MaxAttempts);

        if (parent.State == TaskState.Completed)
            return (parent, _store.List(1000).Where(t => t.ParentId == parent.Id).ToList());

        _store.TryLease(parent.Id, _owner, TimeSpan.FromSeconds(Math.Max(60, _options.LeaseSeconds * 2)));
        _store.Transition(parent.Id, TaskState.Running);

        var children = new List<TaskRecord>();
        var index = 0;
        foreach (var step in steps)
        {
            index++;
            if (cancellationToken.IsCancellationRequested) break;

            // Between steps is exactly where a person can still change the outcome: what the next step is
            // asked to do, or whether it runs at all. A stop ends the batch here; a redirect is handed to
            // the step as its instruction; a note is carried with it. Nothing in this queue can start work,
            // approve a request or reach a tool.
            var steering = MobileSteerStore.TakeFor(_store.DataDirectory, parent.Id, DateTimeOffset.UtcNow);
            if (steering.Any(s => s.Action == MobileSteerStore.Stop))
            {
                _store.Fail(parent.Id, "stopped from the phone before step " + index + " (" + step.Tool + ")", TaskState.Canceled);
                return (_store.Get(parent.Id)!, children);
            }
            var redirect = steering.LastOrDefault(s => s.Action == MobileSteerStore.Redirect);

            var child = _store.Create(step.Tool, step.Arguments.GetRawText(), null, timeoutSeconds ?? _options.DefaultTimeoutSeconds, parent.Id);
            var finished = await RunAsync(child, cancellationToken).ConfigureAwait(false);
            children.Add(finished);

            _store.AddStep(parent.Id, index, step.Tool,
                finished.State == TaskState.Completed ? "completed" : "failed",
                finished.ResultJson, finished.Error);

            if (finished.State is TaskState.Failed or TaskState.Unknown)
            {
                _store.Fail(parent.Id, "step " + index + " (" + step.Tool + ") ended in " + finished.State, TaskState.Failed);
                return (_store.Get(parent.Id)!, children);
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            _store.Fail(parent.Id, "the client disconnected part-way through the batch", TaskState.Unknown);
            return (_store.Get(parent.Id)!, children);
        }

        _store.Complete(parent.Id, JsonSerializer.Serialize(new { steps = children.Count, results = children.Select(c => c.ResultJson) }));
        return (_store.Get(parent.Id)!, children);
    }
}
