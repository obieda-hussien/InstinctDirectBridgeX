using System.ComponentModel;
using Bridge.Core.Logging;
using Bridge.Mcp.Runtime;
using Bridge.Mcp.Security;
using ModelContextProtocol.Server;

namespace Bridge.Mcp.Tools;

/// <summary>
/// What is waiting for the owner, read by a session.
///
/// It exists so an agent can say "two things are waiting for you" instead of retrying a refused call and
/// guessing why. It is a read and only a read: it cannot approve, decline, create or cancel anything. The
/// ids it returns are not capabilities - an answer needs the owner, in the dashboard or on his phone, with
/// a signature the phone holds the key for.
/// </summary>
[McpServerToolType]
public sealed class ConfirmationTools
{
    public const int MaxPerCall = 20;

    private readonly ConfirmationGate _gate;
    private readonly AuditJournal _audit;

    public ConfirmationTools(ConfirmationGate gate, AuditJournal audit)
    {
        _gate = gate;
        _audit = audit;
    }

    [McpServerTool(Name = "bridge.pending_confirmations"),
     Description("Calls the bridge is holding until the owner answers. Read-only: it lists them and cannot approve, decline or create one. Use it to tell the person what is waiting instead of retrying a refused call.")]
    public string Pending() => ToolResult.Guard(() =>
    {
        var now = DateTimeOffset.UtcNow;
        var all = _gate.Recent(MaxPerCall * 2);
        var waiting = all
            .Where(p => p.State == "pending" && p.ExpiresAt > now)
            .OrderBy(p => p.CreatedAt)
            .Take(MaxPerCall)
            .ToList();

        _audit.Record("tool", "bridge.pending_confirmations", "read",
            toolName: "bridge.pending_confirmations", detail: waiting.Count + " request(s) are waiting");

        return new
        {
            count = waiting.Count,
            // The target is reduced to a file name for the same reason the phone does it: this answer goes
            // into a model's context, and a model does not need to know where the file lives.
            waiting = waiting.Select(p => new
            {
                id = p.Id,
                tool = p.Tool,
                target = LogSanitizer.Line(p.Target ?? ""),
                asked = p.CreatedAt.ToString("O"),
                expires = p.ExpiresAt.ToString("O"),
                seconds_left = Math.Max(0, (int)(p.ExpiresAt - now).TotalSeconds)
            }),
            recently_decided = all
                .Where(p => p.State != "pending")
                .Take(5)
                .Select(p => new { id = p.Id, tool = p.Tool, state = p.State })
        };
    });
}
