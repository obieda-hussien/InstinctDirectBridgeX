using System.Text;
using System.Text.Json.Nodes;
using Bridge.Core.Data;
using Bridge.Core.Domain;

namespace Bridge.Mcp.Core;

/// <summary>
/// The task store's writes, sent to the core.
///
/// The rows are the core's to write now, and this is the one place the host asks. It is the same shape as the OAuth
/// door: the decision is made once, from whether the core came up with the host, and a configured core that will not
/// take a write is a refusal the runner sees - never a quiet local write beside the core's own.
///
/// A write that the core did not acknowledge throws. A task that was not written down cannot be reported on, and a task
/// that was not moved cannot be finished, so there is no safe way for the runner to carry on past this.
/// </summary>
public sealed class CoreTasks : ITaskWrites
{
    private readonly CoreDoor? _core;

    public CoreTasks(CoreDoor? core = null) => _core = core;

    public bool UsesCore => _core is { IsConfigured: true };

    private JsonObject Write(string action, JsonObject fields)
    {
        fields["action"] = action;
        var answer = _core?.PostAsync("core/tasks/write", Encoding.UTF8.GetBytes(fields.ToJsonString()))
            .GetAwaiter().GetResult();
        if (answer is null)
            throw new TaskWriteRefusedException("the task store could not be reached: the Rust core is not answering");
        var text = Encoding.UTF8.GetString(answer.Body);
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(text); }
        catch (System.Text.Json.JsonException)
        {
            throw new TaskWriteRefusedException("the task store answered with something that is not an answer");
        }
        if (parsed is JsonObject obj)
        {
            if (obj["ok"] is JsonNode ok && ok.GetValueKind() == System.Text.Json.JsonValueKind.False)
                throw new TaskWriteRefusedException(obj["error"]?.GetValue<string>() ?? "the task store refused the write");
            if (obj["data"] is JsonObject data) return data;
            if (obj["ok"] is JsonNode fine && fine.GetValueKind() == System.Text.Json.JsonValueKind.True)
                throw new TaskWriteRefusedException("the task store answered " + action + " with nothing this door could read");
        }
        throw new TaskWriteRefusedException("the task store answered " + action + " with something this door could not read");
    }

    private static string Required(JsonObject data, string key, string action)
        => data[key]?.GetValue<string>() ?? throw new TaskWriteRefusedException("the task store answered " + action + " without a " + key);

    public string Create(string toolName, string argumentsJson, string? idempotencyKey, int timeoutSeconds,
        string? parentId, int maxAttempts, TaskState state)
    {
        var data = Write("create", new JsonObject
        {
            ["tool"] = toolName,
            ["arguments_json"] = argumentsJson,
            ["idempotency_key"] = idempotencyKey ?? "",
            ["timeout_seconds"] = timeoutSeconds,
            ["parent_id"] = parentId ?? "",
            ["max_attempts"] = maxAttempts,
            ["state"] = state.ToString()
        });
        return Required(data, "task_id", "create");
    }

    public bool TryLease(string id, string owner, TimeSpan lease)
    {
        var data = Write("lease", new JsonObject
        {
            ["id"] = id,
            ["owner"] = owner,
            ["seconds"] = (int)Math.Max(1, lease.TotalSeconds)
        });
        return data["leased"]?.GetValue<bool>() ?? false;
    }

    public void Transition(string id, TaskState state, string? error)
        => Write("transition", new JsonObject
        {
            ["id"] = id, ["state"] = state.ToString(), ["error"] = error ?? "",
        });

    public void IncrementAttempts(string id)
        => Write("attempts", new JsonObject { ["id"] = id, });

    public void Checkpoint(string id, string checkpointJson)
        => Write("checkpoint", new JsonObject { ["id"] = id, ["checkpoint"] = checkpointJson, });

    public void Complete(string id, string? resultJson)
        => Write("complete", new JsonObject { ["id"] = id, ["result"] = resultJson ?? "", });

    public void Fail(string id, string error, TaskState state)
        => Write("fail", new JsonObject
        {
            ["id"] = id, ["error"] = error, ["state"] = state.ToString(),
        });

    public void AddStep(string taskId, int sequence, string name, string state, string? outputJson, string? error)
        => Write("step", new JsonObject
        {
            ["task_id"] = taskId, ["seq"] = sequence, ["name"] = name, ["state"] = state,
            ["output"] = outputJson ?? "", ["error"] = error ?? "",
        });

    public void Resolve(string id, string decision, string? note)
        => Write("resolve", new JsonObject { ["id"] = id, ["decision"] = decision, ["note"] = note ?? "" });

    public IReadOnlyList<string> RecoverOrphans(bool assumeSingleRunner)
    {
        var data = Write("recover", new JsonObject
        {
            ["assume_single_runner"] = assumeSingleRunner,
        });
        var ids = new List<string>();
        if (data["tasks"] is JsonArray tasks)
            foreach (var task in tasks)
                if (task?["task_id"]?.GetValue<string>() is { } id) ids.Add(id);
        return ids;
    }
}
