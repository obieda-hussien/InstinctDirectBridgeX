using Bridge.Core.Domain;
using Bridge.Mcp.Runtime;
using Xunit;

namespace Bridge.Tests;

public sealed class TaskNotificationTests
{
    private static TaskRecord Task(TaskState state, string? error = null) => new(
        "task-0123456789abcdef", null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, state,
        "shell.run", "{}", null, 1, 3, null, null, null, null, error, null,
        state is TaskState.Completed or TaskState.Failed ? DateTimeOffset.UnixEpoch : null, 60);

    [Theory]
    [InlineData(TaskState.Completed, "info")]
    [InlineData(TaskState.Failed, "error")]
    [InlineData(TaskState.Unknown, "warning")]
    [InlineData(TaskState.Canceled, "warning")]
    [InlineData(TaskState.Running, "info")]
    public void TheLevelSaysWhetherTheWorkWorked(TaskState state, string level)
        => Assert.Equal(level, TaskNotification.Level(state));

    /// <summary>
    /// A finished task is not automatically good news, and Unknown is the case that matters most: the
    /// machine may or may not have done the thing, so it must not arrive looking like success.
    /// </summary>
    [Fact]
    public void AnUncertainTaskIsNeverReportedAsSuccess()
    {
        Assert.NotEqual("info", TaskNotification.Level(TaskState.Unknown));
        Assert.Equal("error", TaskNotification.Level(TaskState.Failed));
    }

    [Fact]
    public void ThePayloadCarriesTheTaskTheToolAndTheState()
    {
        var payload = System.Text.Json.JsonSerializer.Serialize(TaskNotification.Payload(Task(TaskState.Failed, "boom")));

        Assert.Contains("\"task_id\":\"task-0123456789abcdef\"", payload);
        Assert.Contains("\"tool\":\"shell.run\"", payload);
        Assert.Contains("\"state\":\"Failed\"", payload);
        Assert.Contains("\"level\":\"error\"", payload);
        Assert.Contains("\"logger\":\"bridge.tasks\"", payload);
        Assert.Contains("\"error\":\"boom\"", payload);
    }

    [Fact]
    public void TheNotificationIsALoggingNotification()
        => Assert.Equal("notifications/message", TaskNotification.Method);
}
