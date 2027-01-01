using Bridge.Core.Domain;

namespace Bridge.Core.Data;

/// <summary>
/// Where a task's writes go.
///
/// The task table is one file both processes can open, and a table with two writers loses one of them. So the choice
/// between "the core writes" and "this host writes" is made once, for the installation, exactly as it is for the OAuth
/// tables: if the core is running, every transition is a call to the core and the host writes nothing; with no core at
/// all the host keeps its own path, because a bridge with no core still has to run the work.
///
/// What must never happen is a per-call fallback. A core that refuses a write is a refusal, and a runner that carried on
/// as though the row had been written would be running work with no record of it - the one thing this store exists to
/// prevent. So the methods here throw when the core will not take the write.
///
/// Reads are not here. Reading a row is not writing it, and the runner reads its own task after every transition.
///
/// The ids come back rather than whole rows: the caller already has a way to read a task, and two shapes of one row is
/// two places for them to disagree.
/// </summary>
public interface ITaskWrites
{
    /// <summary>True when the core is the writer. Decided once, from whether the core came up with the host.</summary>
    bool UsesCore { get; }

    /// <summary>Writes the row before the work starts, and answers with the id - the original one for a repeated key.</summary>
    string Create(string toolName, string argumentsJson, string? idempotencyKey, int timeoutSeconds,
        string? parentId, int maxAttempts, TaskState state);

    bool TryLease(string id, string owner, TimeSpan lease);

    void Transition(string id, TaskState state, string? error);

    void IncrementAttempts(string id);

    void Checkpoint(string id, string checkpointJson);

    void Complete(string id, string? resultJson);

    void Fail(string id, string error, TaskState state);

    void AddStep(string taskId, int sequence, string name, string state, string? outputJson, string? error);

    /// <summary>
    /// Resolves a task whose outcome was uncertain. It is one write rather than a caller picking between complete, fail
    /// and a raw retry: the retry resets the row, and a caller that reached the table itself would be the second writer.
    /// </summary>
    void Resolve(string id, string decision, string? note);

    /// <summary>Reconciles what a stopped process left behind, and answers with the ids it moved.</summary>
    IReadOnlyList<string> RecoverOrphans(bool assumeSingleRunner);
}

/// <summary>
/// A task write the store would not take.
///
/// It is an exception rather than a return value because there is no correct way for the runner to carry on: a task that
/// was not written down cannot be reported on, and one that was not moved cannot be finished.
/// </summary>
public sealed class TaskWriteRefusedException : Exception
{
    public TaskWriteRefusedException(string message) : base(message) { }
}
