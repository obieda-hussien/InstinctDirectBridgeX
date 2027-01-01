using Bridge.Core.Data;
using Bridge.Core.Domain;
using Bridge.Mcp.Core;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The task store's writer, chosen once for the installation.
///
/// The table is one file both processes open, so what has to hold is that only one of them writes: with a core beside it
/// the host writes nothing, and a core that will not take a write is a refusal the runner sees rather than a quiet local
/// row that the core's own record will never know about.
/// </summary>
public sealed class TaskStoreCoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "taskstore-core-" + Guid.NewGuid().ToString("N"));
    private readonly BridgeDatabase _db;

    public TaskStoreCoreTests()
    {
        Directory.CreateDirectory(_directory);
        _db = new BridgeDatabase(Path.Combine(_directory, "bridge.db"));
        _db.Migrate(_ => { });
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    private static string Answer(string toolId) =>
        "{\"ok\":true,\"data\":{\"task_id\":\"" + toolId + "\",\"state\":\"Pending\"}}";

    [Fact]
    public void A_task_is_written_by_the_core_when_there_is_one()
    {
        // The row the core wrote is in the file both processes open, so the host reads it back rather than inventing one.
        // Here the row is put there by the host first, because a stub cannot write to the database - what is asserted is
        // that the tool asked the core and did not write a row of its own beside it.
        var local = new TaskStore(_db);
        var written = local.Create("shell.run", "{}", null, 60);
        using var core = new StubCore(Answer(written.Id));
        var store = new TaskStore(_db, new CoreTasks(new CoreDoor(core.Url, "the-token")));

        var task = store.Create("filesystem.read_text", "{}", "the-key", 60);

        Assert.True(store.WritesThroughCore);
        Assert.Equal(written.Id, task.Id);
        Assert.Equal("create", ReadAction(core.Body!));
        Assert.Contains("filesystem.read_text", core.Body!);
        Assert.Contains("the-key", core.Body!);
        var rows = local.List(50);
        Assert.Single(rows);
        Assert.Equal("shell.run", rows[0].ToolName);
    }

    [Fact]
    public void A_task_the_core_wrote_but_the_host_cannot_read_back_is_a_failure()
    {
        // The two processes share one file, so an id the host cannot read means they are not looking at the same store.
        // Carrying on would run work whose record nobody can find.
        using var core = new StubCore(Answer("task-from-a-store-this-host-cannot-see"));
        var store = new TaskStore(_db, new CoreTasks(new CoreDoor(core.Url, "the-token")));

        var refused = Assert.Throws<TaskWriteRefusedException>(() => store.Create("shell.run", "{}", null, 60));
        Assert.Contains("cannot read back", refused.Message);
    }

    [Fact]
    public void A_core_that_refuses_a_write_is_a_refusal_and_not_a_local_write()
    {
        using var core = new StubCore("{\"ok\":false,\"error\":\"a task needs a tool to run\"}");
        var store = new TaskStore(_db, new CoreTasks(new CoreDoor(core.Url, "the-token")));

        var refused = Assert.Throws<TaskWriteRefusedException>(() => store.Create("shell.run", "{}", null, 60));
        Assert.Contains("a task needs a tool to run", refused.Message);
        Assert.Empty(new TaskStore(_db).List(50));
    }

    [Fact]
    public void A_core_that_is_not_answering_stops_the_runner_instead_of_writing_here()
    {
        var port = StubCore.FreePort();
        var store = new TaskStore(_db, new CoreTasks(new CoreDoor("http://127.0.0.1:" + port, "the-token")));

        var refused = Assert.Throws<TaskWriteRefusedException>(() => store.Transition("task-1", TaskState.Running));
        Assert.Contains("not answering", refused.Message);
    }

    [Fact]
    public void Every_transition_goes_to_the_core_and_leaves_the_hosts_row_alone()
    {
        using var core = new StubCore("{\"ok\":true,\"data\":{\"task_id\":\"task-1\"}}");
        var local = new TaskStore(_db);
        var task = local.Create("shell.run", "{}", null, 60);
        var store = new TaskStore(_db, new CoreTasks(new CoreDoor(core.Url, "the-token")));

        store.Transition(task.Id, TaskState.Running);
        Assert.Equal("transition", ReadAction(core.Body!));
        Assert.Equal(TaskState.Pending, local.Get(task.Id)!.State);

        store.Fail(task.Id, "the disk was full", TaskState.Failed);
        Assert.Equal("fail", ReadAction(core.Body!));
        Assert.Contains("the disk was full", core.Body!);
        Assert.Equal(TaskState.Pending, local.Get(task.Id)!.State);

        store.AddStep(task.Id, 1, "the shell call", "completed");
        Assert.Equal("step", ReadAction(core.Body!));
        Assert.Empty(local.Steps(task.Id));
    }

    [Fact]
    public void A_lease_answers_with_what_the_core_said()
    {
        using var core = new StubCore("{\"ok\":true,\"data\":{\"leased\":false,\"task_id\":\"task-1\"}}");
        var store = new TaskStore(_db, new CoreTasks(new CoreDoor(core.Url, "the-token")));

        Assert.False(store.TryLease("task-1", "runner-a", TimeSpan.FromSeconds(60)));
        Assert.Equal("lease", ReadAction(core.Body!));
        Assert.Contains("runner-a", core.Body!);
    }

    [Fact]
    public void With_no_core_the_host_still_writes_its_own_rows()
    {
        var store = new TaskStore(_db, new CoreTasks(new CoreDoor("", "")));

        Assert.False(store.WritesThroughCore);
        var task = store.Create("shell.run", "{}", "key", 60);
        Assert.StartsWith("task-", task.Id);
        store.Transition(task.Id, TaskState.Running);
        Assert.Equal(TaskState.Running, store.Get(task.Id)!.State);
    }

    private static string ReadAction(string body)
        => System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("action").GetString() ?? "";
}
