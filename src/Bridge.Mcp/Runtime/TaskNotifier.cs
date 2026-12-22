using Bridge.Core.Domain;
using Bridge.Core.Logging;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Bridge.Mcp.Runtime;

/// <summary>
/// Sends a task's state change to the client that started it.
///
/// A notification that cannot be delivered is not an error: it is the expected outcome when the client
/// closed its stream or never opened one. The send is therefore journalled as dropped and swallowed,
/// because a failed courtesy must never fail the work or leave a task looking unfinished.
/// </summary>
public static class TaskNotifier
{
    public static async Task SendAsync(McpServer? server, TaskRecord task, AuditJournal audit, ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (server is null) return;
        try
        {
            await server.SendNotificationAsync(TaskNotification.Method, TaskNotification.Payload(task),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            audit.Record("bridge", "task_notified", task.State.ToString(), task.ToolName, task.Id,
                "notification " + TaskNotification.Method);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No open stream, a closed session, or a client that does not read logs. The task row is
            // still the record of what happened; say so in the journal and carry on.
            audit.Record("bridge", "task_notify", "dropped", task.ToolName, task.Id, ex.GetType().Name + ": " + ex.Message);
            logger.LogDebug(ex, "task notification dropped for {TaskId}", task.Id);
        }
    }
}
