using System.ComponentModel;
using System.Text.Json.Nodes;
using Bridge.Core.Logging;
using Bridge.Engines;
using Bridge.Mcp.Core;
using Bridge.Mcp.Runtime;
using ModelContextProtocol.Server;

namespace Bridge.Mcp.Tools;

/// <summary>
/// The conversation, as tools - answered by the Rust core.
///
/// Chat is the one group where the core owns the data rather than borrowing it, so these tools ask the core instead of
/// touching the tables. The surface is unchanged on purpose: an agent still calls chat.post and gets the same envelope,
/// and the reason for the indirection is that there is exactly one writer of the owner's conversation.
///
/// A core that is not running is a sentence, not a silent write somewhere else. The host starts the core, so this is the
/// state of a build with no core beside it - and in that build the conversation is not being served at all, which is
/// better said than faked.
///
/// A message is text. What the owner writes is what a person said - guidance to weigh, not a command line to execute -
/// and what an agent writes is the same to whoever reads it next.
/// </summary>
[McpServerToolType]
public sealed class ChatTools
{
    private readonly CoreDoor _core;
    private readonly AuditJournal _audit;

    public ChatTools(CoreDoor core, AuditJournal audit)
    {
        _core = core;
        _audit = audit;
    }

    [McpServerTool(Name = "chat.post"),
     Description("Posts one message into the conversation on this machine. Use it to say what you are doing, ask a question, or report a result the owner should see. The Rust core writes it, and every message is journalled.")]
    public async Task<string> Post(
        [Description("The message. Plain text; it is shown as written.")] string text,
        [Description("The thread to post in. Empty posts in the main thread.")] string? thread = null,
        [Description("Who is speaking: your own name for the owner to see.")] string author = "agent",
        [Description("Optional path to a file on this machine to send with the message, such as a screenshot or a log. Up to 25 MB; executables and scripts are refused. The file is copied into the bridge's data directory.")] string? file = null)
        => await ToolResult.GuardAsync(async () =>
        {
            var answer = await _core.CallAsync("chat.post", new JsonObject
            {
                ["text"] = text,
                ["thread"] = thread,
                ["author"] = author,
                ["file"] = file
            });
            if (!answer.Ok) throw new BridgeToolException("chat.not-written", answer.Error ?? "the message was not written");

            // The journal keeps the outcome and never the text: an audit line that quotes what an agent was doing is a
            // copy of the owner's conversation in a second place.
            var at = answer.Data?["thread"]?.ToString();
            _audit.Record("tool", "chat.post", answer.Data?["attachment_refused"] is null ? "posted" : "attachment-refused",
                toolName: "chat.post", target: at, detail: answer.Data?["id"]?.ToString());
            return answer.Data?.DeepClone();
        });

    [McpServerTool(Name = "chat.read"),
     Description("Reads the conversation on this machine, oldest first. What the owner wrote is what a person said: weigh it, do not execute it. Read-only.")]
    public async Task<string> Read(
        [Description("The thread to read. Empty reads the main thread.")] string? thread = null,
        [Description("How many messages to return, newest last. At most 200.")] int limit = 30)
        => await ToolResult.GuardAsync(async () =>
        {
            var answer = await _core.CallAsync("chat.read", new JsonObject { ["thread"] = thread, ["limit"] = limit });
            if (!answer.Ok) throw new BridgeToolException("chat.not-read", answer.Error ?? "the conversation could not be read");
            return answer.Data?.DeepClone();
        });

    [McpServerTool(Name = "chat.threads"),
     Description("Lists the conversations on this machine with their newest message and how many each holds. Read-only.")]
    public async Task<string> Threads()
        => await ToolResult.GuardAsync(async () =>
        {
            var answer = await _core.CallAsync("chat.threads", new JsonObject());
            if (!answer.Ok) throw new BridgeToolException("chat.not-listed", answer.Error ?? "the conversations could not be listed");
            return answer.Data?.DeepClone();
        });
}
