namespace Bridge.Core.Domain;

public enum PermissionLevel
{
    Standard = 0,
    Elevated = 1,
    OwnerFullTrust = 2
}

public enum TaskState
{
    Pending,
    Running,
    Completed,
    Failed,
    Canceled,
    Unknown,
    RecoveryRequired,
    AwaitingApproval
}

public enum ToolCategory
{
    Bridge,
    System,
    Shell,
    Filesystem,
    Process,
    Desktop,
    Applications,
    Tasks,
    Network
}

/// <summary>Static description of an MCP tool the bridge exposes.</summary>
public sealed record ToolDescriptor(
    string Name,
    string Title,
    string Description,
    ToolCategory Category,
    bool Mutating = false,
    bool RequiresElevation = false,
    bool LongRunning = false);

public sealed record DeviceInfo(
    string Id,
    string MachineGuid,
    string Name,
    string Os,
    string OsVersion,
    string Architecture,
    string UserName,
    bool IsElevated,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen)
{
    public string Summary => $"{Name} - {Os} {OsVersion} ({Architecture}) as {UserName}{(IsElevated ? " [elevated]" : "")}";
}

public sealed record AuditEvent(
    long Id,
    DateTimeOffset Ts,
    string Actor,
    string Action,
    string? ToolName,
    string? Target,
    string Decision,
    string Detail,
    string? CorrelationId);

public sealed record ConnectionEvent(
    long Id,
    DateTimeOffset Ts,
    string? ClientId,
    string Kind,
    string? RemoteAddress,
    string? UserAgent,
    string Outcome,
    string Detail);

public sealed record PermissionEntry(
    string ToolName,
    string Category,
    bool Allowed,
    bool RequiresElevation,
    string ProfileName);

public sealed record TaskRecord(
    string Id,
    string? ParentId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    TaskState State,
    string ToolName,
    string ArgumentsJson,
    string? IdempotencyKey,
    int Attempts,
    int MaxAttempts,
    string? LeaseOwner,
    DateTimeOffset? LeaseExpiresAt,
    string? CheckpointJson,
    string? ResultJson,
    string? Error,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    int TimeoutSeconds);
