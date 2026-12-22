using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Domain;
using Bridge.Core.Logging;
using Bridge.Mcp.Runtime;
using Bridge.Mcp.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Bridge.Tests;

/// <summary>A stand-in invoker so the runner's state machine is tested without touching a real tool.</summary>
internal sealed class FakeInvoker : IToolInvoker
{
    private readonly Func<string, JsonElement, CancellationToken, Task<string>> _handler;

    public FakeInvoker(Func<string, JsonElement, CancellationToken, Task<string>> handler) => _handler = handler;

    public IReadOnlyCollection<string> ToolNames => new[] { "shell.run", "filesystem.read_text" };

    public Task<string> InvokeAsync(string toolName, JsonElement arguments, CancellationToken ct) => _handler(toolName, arguments, ct);
}

public sealed class TaskRuntimeTests : IDisposable
{
    private readonly string _directory;
    private readonly BridgeDatabase _db;
    private readonly TaskStore _store;
    private readonly AuditJournal _audit;
    private readonly ExecutionOptions _options = new() { MaxAttempts = 2, DefaultTimeoutSeconds = 30, LeaseSeconds = 60 };

    public TaskRuntimeTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "bridge-tasks-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_directory);
        _db = new BridgeDatabase(BridgePaths.DatabasePath(_directory));
        _db.Migrate();
        _store = new TaskStore(_db);
        _audit = new AuditJournal(_db, NullLogger<AuditJournal>.Instance);
    }

    private TaskRunner Runner(FakeInvoker invoker)
        => new(_store, invoker, _options, _audit, NullLogger<TaskRunner>.Instance);

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void TasksArePersistedBeforeTheyRun()
    {
        var task = _store.Create("shell.run", "{\"command\":\"echo hi\"}", null, 30);
        var loaded = _store.Get(task.Id);

        Assert.NotNull(loaded);
        Assert.Equal(TaskState.Pending, loaded!.State);
        Assert.Equal("shell.run", loaded.ToolName);
        Assert.Equal(0, loaded.Attempts);
    }

    [Fact]
    public void IdempotencyKeyReturnsTheOriginalTask()
    {
        var first = _store.Create("shell.run", "{}", "key-1", 30);
        var second = _store.Create("shell.run", "{}", "key-1", 30);
        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public void LeasesAreExclusiveUntilTheyExpire()
    {
        var task = _store.Create("shell.run", "{}", null, 30);
        Assert.True(_store.TryLease(task.Id, "runner-a", TimeSpan.FromMinutes(5)));
        Assert.False(_store.TryLease(task.Id, "runner-b", TimeSpan.FromMinutes(5)));
        Assert.True(_store.TryLease(task.Id, "runner-a", TimeSpan.FromMinutes(5)));

        // A lease that has already expired can be taken by someone else.
        var expiring = _store.Create("shell.run", "{}", null, 30);
        Assert.True(_store.TryLease(expiring.Id, "runner-a", TimeSpan.FromSeconds(-1)));
        Assert.True(_store.TryLease(expiring.Id, "runner-b", TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task SuccessfulTaskIsCompletedWithItsResult()
    {
        var runner = Runner(new FakeInvoker((_, _, _) => Task.FromResult("{\"ok\":true,\"data\":\"pong\"}")));
        var task = runner.Create("shell.run", "{\"command\":\"echo\"}", null, 30);

        var finished = await runner.RunAsync(task, CancellationToken.None);

        Assert.Equal(TaskState.Completed, finished.State);
        Assert.Contains("pong", finished.ResultJson);
        Assert.NotNull(finished.FinishedAt);
    }

    [Fact]
    public async Task MutatingTaskIsCheckpointedBeforeTheSideEffect()
    {
        string? checkpointSeenByTool = null;
        var runner = Runner(new FakeInvoker((_, _, _) =>
        {
            checkpointSeenByTool = _store.List(10).First().CheckpointJson;
            return Task.FromResult("{\"ok\":true}");
        }));

        var task = runner.Create("shell.run", "{}", null, 30);
        await runner.RunAsync(task, CancellationToken.None);

        Assert.NotNull(checkpointSeenByTool);
        Assert.Contains("side_effect_started", checkpointSeenByTool);
    }

    [Fact]
    public async Task FailureIsRecordedAndNotRetriedForMutatingTools()
    {
        var runner = Runner(new FakeInvoker((_, _, _) => throw new InvalidOperationException("boom")));
        var task = runner.Create("shell.run", "{}", null, 30);

        var finished = await runner.RunAsync(task, CancellationToken.None);

        Assert.Equal(TaskState.Failed, finished.State);
        Assert.Contains("boom", finished.Error);
    }

    [Fact]
    public async Task ClientDisconnectDuringAMutatingTaskLeavesItUnknown()
    {
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = Runner(new FakeInvoker(async (_, _, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return "{\"ok\":true}";
        }));

        var task = runner.Create("shell.run", "{}", null, 60);
        var run = runner.RunAsync(task, cts.Token);
        await started.Task;              // the tool is running, so the cancel lands mid-flight
        cts.Cancel();

        var finished = await run;

        Assert.Equal(TaskState.Unknown, finished.State);
        Assert.Contains("disconnected", finished.Error);
        Assert.Contains("side_effect_started", finished.CheckpointJson);
    }

    [Fact]
    public async Task ClientDisconnectDuringAReadOnlyTaskIsCanceledNotUnknown()
    {
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = Runner(new FakeInvoker(async (_, _, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return "{}";
        }));

        var task = runner.Create("filesystem.read_text", "{}", null, 60);
        var run = runner.RunAsync(task, cts.Token);
        await started.Task;
        cts.Cancel();

        var finished = await run;
        Assert.Equal(TaskState.Canceled, finished.State);
    }

    [Fact]
    public void RecoveryMarksRunningTasksUnknownAndUnstartedOnesRecoveryRequired()
    {
        var running = _store.Create("shell.run", "{}", null, 30);
        _store.Transition(running.Id, TaskState.Running);
        _store.Checkpoint(running.Id, "{\"phase\":\"side_effect_started\"}");

        var pending = _store.Create("filesystem.read_text", "{}", null, 30);

        var recovered = _store.RecoverOrphans();

        Assert.Equal(2, recovered.Count);
        Assert.Equal(TaskState.Unknown, _store.Get(running.Id)!.State);
        Assert.Equal(TaskState.RecoveryRequired, _store.Get(pending.Id)!.State);
        Assert.Contains("may or may not", _store.Get(running.Id)!.Error);
    }

    [Fact]
    public void AnUnknownTaskIsNeverReplayedWithoutAnExplicitDecision()
    {
        var task = _store.Create("shell.run", "{}", null, 30);
        _store.Transition(task.Id, TaskState.Running);
        _store.RecoverOrphans();
        Assert.Equal(TaskState.Unknown, _store.Get(task.Id)!.State);

        var retried = _store.Resolve(task.Id, "retry", "checked by hand, nothing happened");
        Assert.Equal(TaskState.Pending, retried!.State);
        Assert.Null(retried.Error);

        var resolved = _store.Resolve(task.Id, "completed", "it did land");
        Assert.Equal(TaskState.Completed, resolved!.State);
    }

    [Fact]
    public void BadResolutionDecisionIsRejected()
    {
        var task = _store.Create("shell.run", "{}", null, 30);
        Assert.Throws<InvalidOperationException>(() => _store.Resolve(task.Id, "whatever", null));
    }

    [Fact]
    public async Task BatchRecordsAParentAndOneChildPerStep()
    {
        var runner = Runner(new FakeInvoker((name, _, _) => Task.FromResult("{\"ok\":true,\"tool\":\"" + name + "\"}")));
        var steps = new List<BatchStep>
        {
            new("shell.run", Args("{\"command\":\"echo one\"}")),
            new("filesystem.read_text", Args("{\"path\":\"/tmp/x\"}"))
        };

        var (parent, children) = await runner.RunBatchAsync(steps, "batch-1", 30, CancellationToken.None);

        Assert.Equal(TaskState.Completed, parent.State);
        Assert.Equal(2, children.Count);
        Assert.All(children, c => Assert.Equal(TaskState.Completed, c.State));
        Assert.All(children, c => Assert.Equal(parent.Id, c.ParentId));
        var rows = _store.Steps(parent.Id);
        Assert.Equal(2, rows.Count);
        Assert.Equal("completed", rows[1].State);
    }

    [Fact]
    public async Task BatchStopsAtTheFirstFailingStep()
    {
        var runner = Runner(new FakeInvoker((name, _, _) =>
            name == "shell.run" ? throw new InvalidOperationException("nope") : Task.FromResult("{}")));

        var steps = new List<BatchStep>
        {
            new("shell.run", Args("{}")),
            new("filesystem.read_text", Args("{}"))
        };

        var (parent, children) = await runner.RunBatchAsync(steps, null, 30, CancellationToken.None);

        Assert.Equal(TaskState.Failed, parent.State);
        Assert.Single(children);
        Assert.Contains("step 1", parent.Error);
    }

    [Fact]
    public void TaskToolsSurfaceRejectsUnknownTaskIds()
    {
        var runner = Runner(new FakeInvoker((_, _, _) => Task.FromResult("{}")));
        var tools = new TaskTools(runner, _audit, NullLogger<TaskTools>.Instance);

        var result = tools.Status("task-does-not-exist");
        Assert.Contains("tasks.not_found", result);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_directory, true); } catch { }
    }
}
