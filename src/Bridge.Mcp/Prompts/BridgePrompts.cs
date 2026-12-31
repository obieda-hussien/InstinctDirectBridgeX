using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Bridge.Mcp.Prompts;

/// <summary>
/// Ready-made prompts for the work this bridge exists to do, so a client does not have to invent the
/// order to ask things in. A prompt here is text, not an action: it names tools that exist in
/// <see cref="Runtime.ToolCatalog"/> and says what each answer means. A unit test checks that every
/// tool a prompt mentions is a real tool, because a prompt that sends an agent to a tool this bridge
/// does not have is a support ticket written in advance.
///
/// The arguments are optional on purpose. A client that lists prompts and gets one with no arguments
/// must still receive something usable.
/// </summary>
[McpServerPromptType]
public sealed class BridgePrompts
{
    [McpServerPrompt(Name = "bridge.diagnose", Title = "Diagnose a client that cannot reach this bridge")]
    [Description("Walks the bridge's own facts in the order that isolates the fault: readiness, identity and profile, permissions, then the audit journal.")]
    public IEnumerable<PromptMessage> Diagnose(
        [Description("What the client sees, in its own words. Optional.")] string? symptom = null)
    {
        var reported = string.IsNullOrWhiteSpace(symptom)
            ? "The person has not described the symptom yet; ask for the exact error the client shows before concluding anything."
            : "The person reports: " + symptom.Trim();

        var text = $"""
            You are diagnosing a client that cannot use this Windows machine through " + Bridge.Core.Runtime.BridgeIdentity.DisplayName + ".
            {reported}

            Work in this order and stop at the first answer that explains the symptom.

            1. Call `bridge.health`. A false check names the failing part: `database` means the bridge cannot
               reach its own SQLite file, `disk` means the data directory is gone or the volume is full,
               `system_engine` means the machine facts cannot be read. Nothing else in this list matters
               until this is true.
            2. Call `bridge.status`. Check `active_profile` and `listening_on`. A profile of Standard refuses
               every tool that needs elevation; a client that can reach the bridge but is refused a tool is
               almost always here, not in the network.
            3. Read the `bridge://permissions` resource. It resolves each tool against the active profile, so
               it tells you which calls will be refused and why, without you trying them one by one.
            4. Call `bridge.audit_tail` with a limit of 100. This is the only record of what actually
               happened. Read the decisions: `denied` rows are refusals with the reason attached, `ok` rows
               prove the call ran, and a row whose outcome is `http_401` or `http_404` means the client never
               got past the transport. Every row carries the client and a token fingerprint, so two clients
               with different fingerprints are two different pairings.
            5. Only if the client cannot reach the endpoint at all: call `system.network_adapters` and
               compare the address the client is configured for with the one the bridge is listening on.

            Report what you found as facts with the values you saw. If the journal shows no request from the
            client at all, say that plainly: it means the request never arrived, which is a different problem
            from one that arrived and was refused.
            """;

        return Single(text);
    }

    [McpServerPrompt(Name = "bridge.run-long-command", Title = "Run a long command so an interrupted run cannot be replayed")]
    [Description("Runs a command as a durable task, then shows how to read its result and what to do if the run was interrupted.")]
    public IEnumerable<PromptMessage> RunLongCommand(
        [Description("The command line to run. Optional.")] string? command = null)
    {
        var target = string.IsNullOrWhiteSpace(command)
            ? "the command the person asked for"
            : "`" + command.Trim() + "`";

        var text = $"""
            Run {target} on this machine so that an interrupted run is recorded as uncertain instead of being
            quietly repeated.

            1. Call `tasks.start` with `tool` set to `shell.run`, `arguments_json` set to a JSON object holding
               the command under the key `command` and optionally `timeout_seconds`, and an `idempotency_key`
               you choose once and reuse. The task row is written before the command starts.
            2. If the call returns a finished task, read the result from that response. Do not call the tool
               again for the same work.
            3. If the connection drops mid-run, do not re-run. Call `tasks.status` with the task id. A state of
               `Unknown` means the bridge restarted while the command may or may not have run.
            4. For a task in `Unknown`, call `tasks.recover` to list what was orphaned, then `tasks.resolve` to
               record what you concluded. `tasks.resolve` is the only way an uncertain task becomes runnable
               again, and it is a decision for the person, not for you.
            5. Use `tasks.result` to fetch the recorded output later. It returns what was recorded; it does not
               run anything.

            Prefer `shell.run` for ordinary work. Use `shell.run_elevated` only when the person asked for
            something that needs elevation, and say that a UAC prompt will appear on their screen.
            """;

        return Single(text);
    }

    [McpServerPrompt(Name = "bridge.summarise-audit", Title = "Summarise what has happened on this machine")]
    [Description("Reads the audit journal and reports who did what, with refusals and elevated runs called out.")]
    public IEnumerable<PromptMessage> SummariseAudit(
        [Description("How many recent entries to read, 1-500. Defaults to 100.")] string? limit = null)
    {
        var count = int.TryParse(limit, out var parsed) ? Math.Clamp(parsed, 1, 500) : 100;

        var text = $"""
            Summarise the last {count} entries of this machine's audit journal for the person who owns it.

            1. Call `bridge.audit_tail` with a limit of {count}, or read the `bridge://audit/tail` resource for
               the default window.
            2. Group by actor. Every actor is either a paired client (`client:<id>`, with a token fingerprint
               in the detail) or the machine itself (`host`, `dashboard`).
            3. Call out, separately and first: every `denied` decision with its reason, every elevated tool
               call, and every tunnel start or stop. Those three are what the owner is actually looking for.
            4. Then summarise the ordinary work as counts by tool name, not as a list of every row.

            Report times as the person's local time and say which timezone you used. If the journal is empty,
            say that instead of describing an absence of activity as calm.
            """;

        return Single(text);
    }

    private static IEnumerable<PromptMessage> Single(string text) =>
        new[] { new PromptMessage { Role = Role.User, Content = new TextContentBlock { Text = text } } };
}
