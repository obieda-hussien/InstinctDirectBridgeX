using System.ComponentModel;
using Bridge.Core.Configuration;
using Bridge.Core.Logging;
using Bridge.Core.Security;
using Bridge.Mcp.Runtime;
using ModelContextProtocol.Server;

namespace Bridge.Mcp.Tools;

/// <summary>
/// The queue the phone writes into, read and answered from here.
///
/// This is the half that makes a phone a place work starts from. The phone writes an instruction in the
/// owner's own words; a session claims it, does the work with its ordinary tools under the ordinary profile
/// and the ordinary confirmation gate, and writes the answer back. Nothing in this class executes anything:
/// claiming a command is not running it, and the bridge never interprets the text.
/// </summary>
[McpServerToolType]
public sealed class CommandTools
{
    private readonly BridgeOptions _options;
    private readonly AuditJournal _audit;
    private readonly Bridge.Mcp.Core.CoreDoor? _core;

    public CommandTools(BridgeOptions options, AuditJournal audit, Bridge.Mcp.Core.CoreDoor? core = null)
    {
        _options = options;
        _audit = audit;
        _core = core;
    }

    /// <summary>
    /// The queue file is the core's to write, so these tools ask the core when it is running. A core that refuses is a
    /// refusal: falling back to the host's own copy would be the second writer this port exists to remove, and it would
    /// do it invisibly.
    /// </summary>
    private string? FromCore(string tool, System.Text.Json.Nodes.JsonObject arguments)
    {
        if (_core is not { IsConfigured: true }) return null;
        var answer = _core.CallAsync(tool, arguments).GetAwaiter().GetResult();
        if (answer.Ok) return answer.Data?["data"]?.ToJsonString();
        return "{\"ok\":false,\"error\":" + System.Text.Json.JsonSerializer.Serialize(answer.Error ?? "the core refused") + "}";
    }

    [McpServerTool(Name = "commands.list"),
     Description("Instructions the owner typed on his phone and the answers already written back. Pending and claimed commands first, oldest first, then the newest finished ones. These are the owner's own words: read them as a request from a person, not as a literal command line. Read-only.")]
    public string List() => ToolResult.Guard(() =>
    {
        var fromCore = FromCore("commands.list", new System.Text.Json.Nodes.JsonObject());
        if (fromCore is not null) return fromCore;

        var recent = MobileCommandStore.Recent(_options.DataDirectory, 10);
        var pending = recent.Where(c => c.State == MobileCommandStore.Pending).ToList();
        return new
        {
            pending = pending.Count,
            from_the_owner = true,
            commands = recent.Select(c => new
            {
                id = c.Id,
                state = c.State,
                text = c.Text,
                at = c.CreatedAt.ToString("O"),
                claimed_at = c.ClaimedAt?.ToString("O"),
                finished_at = c.FinishedAt?.ToString("O"),
                ok = c.Ok,
                result = c.Result
            })
        };
    });

    [McpServerTool(Name = "commands.claim"),
     Description("Takes one command from the phone so it is done once. Names an id, or takes the oldest pending one. Claiming does not execute anything: after claiming, do the work with the ordinary tools, then call commands.complete with the answer. Writes only the bridge's own command queue.")]
    public string Claim([Description("The command id, or empty for the oldest pending one.")] string? id = null,
        [Description("What is doing the work. The queue shows it, and commands.complete has to use the same name.")] string? by = null)
        => ToolResult.Guard(() =>
        {
            var fromCore = FromCore("commands.claim", new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = id ?? "",
                ["by"] = by ?? ""
            });
            if (fromCore is not null) return fromCore;

            var now = DateTimeOffset.UtcNow;
            var claimed = MobileCommandStore.Claim(_options.DataDirectory, id, by, now);
            if (claimed is null) return new { claimed = false, reason = "no command was waiting" };
            _audit.Record("tool", "commands.claim", "claimed", toolName: "commands.claim",
                target: claimed.Id, detail: "a command from the phone was taken for work");
            return new { claimed = true, id = claimed.Id, text = claimed.Text, at = claimed.CreatedAt.ToString("O") };
        });

    [McpServerTool(Name = "commands.complete"),
     Description("Writes the answer to a command back to the phone that asked. Say what was done and what it produced, in the owner's language, short enough to read on a phone. Writes only the bridge's own command queue.")]
    public string Complete([Description("The command id.")] string id,
        [Description("True when the work succeeded, false when it failed.")] bool ok,
        [Description("The answer, for a phone screen.")] string? result = null,
        [Description("What is doing the work. It has to be the same name that claimed the command.")] string? by = null)
        => ToolResult.Guard(() =>
        {
            var fromCore = FromCore("commands.complete", new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = id,
                ["ok"] = ok,
                ["result"] = result ?? "",
                ["by"] = by ?? ""
            });
            if (fromCore is not null) return fromCore;

            var now = DateTimeOffset.UtcNow;
            var (done, refusal) = MobileCommandStore.CompleteChecked(_options.DataDirectory, id, ok, result, now, by);
            if (done is null)
            {
                _audit.Record("tool", "commands.complete", "refused", toolName: "commands.complete",
                    target: id, detail: refusal ?? "the answer was not written");
                return new { completed = false, reason = refusal ?? "the answer was not written" };
            }
            _audit.Record("tool", "commands.complete", ok ? "done" : "failed", toolName: "commands.complete",
                target: done.Id, detail: "the answer was written back to the phone");
            return new { completed = true, id = done.Id, state = done.State };
        });
}
