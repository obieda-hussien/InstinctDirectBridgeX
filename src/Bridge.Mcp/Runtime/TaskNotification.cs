using Bridge.Core.Domain;

namespace Bridge.Mcp.Runtime;

/// <summary>
/// The notification a client receives when a task it started changes state.
///
/// It is a logging notification (`notifications/message`) rather than a method of this bridge's own,
/// because a client that has already asked for logs receives it without knowing anything about this
/// product, and a client that has not asked simply ignores it.
///
/// Delivery is best effort, and that is a property of the transport rather than a shortcut. Over
/// streamable HTTP the server can only push on a POST response stream that is still open, or on a GET
/// SSE stream the client opened for the session; with neither, the SDK drops the notification and says
/// so at debug level. So the task row stays the source of truth and `tasks.status` stays the way to
/// ask - the notification only saves a client from polling, and a client that never receives one is
/// still correct as long as it asks.
/// </summary>
public static class TaskNotification
{
    public const string Method = "notifications/message";

    public static object Payload(TaskRecord task) => new
    {
        level = Level(task.State),
        logger = "bridge.tasks",
        data = new
        {
            task_id = task.Id,
            tool = task.ToolName,
            state = task.State.ToString(),
            attempts = task.Attempts,
            finished_at = task.FinishedAt?.ToString("O"),
            error = task.Error
        }
    };

    /// <summary>
    /// A finished task is not automatically good news: Failed is an error, and Unknown means the
    /// machine may or may not have done the thing, which is a warning rather than a success.
    /// </summary>
    public static string Level(TaskState state) => state switch
    {
        TaskState.Completed => "info",
        TaskState.Failed => "error",
        TaskState.Unknown => "warning",
        TaskState.Canceled => "warning",
        _ => "info"
    };
}
