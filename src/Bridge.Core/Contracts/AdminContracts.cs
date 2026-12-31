namespace Bridge.Core.Contracts;

/// <summary>Payloads for the local admin API the WPF dashboard reads. Dashboard never talks to the MCP endpoint.</summary>
public sealed record BridgeStatusDto(
    string BridgeVersion,
    string ProductName,
    long UptimeSeconds,
    string ListeningOn,
    string McpEndpoint,
    bool HttpsEnabled,
    bool OAuthEnabled,
    string ActiveProfile,
    int ToolsTotal,
    int TasksRunning,
    int TasksPending,
    int ConnectionsActive,
    string? LastAuditAt,
    DeviceDto? Device,
    NetworkSummaryDto? Network,
    /// <summary>Where the OmniLink identity is kept: "dpapi", "sdk-encrypted", or "ephemeral" for a key that
    /// is made per run and not kept. Never two stores at once.</summary>
    string? IdentityStore = null,
    /// <summary>Whether a browser with the extension is attached right now. Carried here rather than behind its
    /// own route so the dashboard learns it from the call it already makes: one more request per tick was
    /// enough to push the admin API's rate limit over, and the confirmation card then showed a stale row
    /// (HTTP 429 in run 52798400542).</summary>
    bool BrowserConnected = false,
    /// <summary>The extension versions that have said hello recently.</summary>
    string[]? BrowserExtensions = null);

public sealed record DeviceDto(
    string Id,
    string Name,
    string Os,
    string OsVersion,
    string Architecture,
    string UserName,
    bool IsElevated,
    string FirstSeen,
    string LastSeen);

public sealed record ConnectionRowDto(
    string Ts,
    string? ClientId,
    string Kind,
    string? RemoteAddress,
    string Outcome,
    string Detail,
    string? ClientName = null)
{
    /// <summary>
    /// What a person can read: the client's name when the bridge knows it, and the identifier when it does not. A card
    /// that shows only an identifier makes the reader go and look it up, and a card that shows a name it invented is
    /// worse - so an unknown client keeps its identifier rather than being given a guess.
    /// </summary>
    public string ClientLabel => string.IsNullOrWhiteSpace(ClientName) ? (ClientId ?? "-") : ClientName!;
}

public sealed record PermissionRowDto(
    string ToolName,
    string Category,
    bool Allowed,
    bool RequiresElevation,
    string ProfileName);

public sealed record TaskRowDto(
    string Id,
    string State,
    string ToolName,
    int Attempts,
    int MaxAttempts,
    string CreatedAt,
    string UpdatedAt,
    string? Error);

public sealed record LogRowDto(
    string Ts,
    string Actor,
    string Action,
    string? ToolName,
    string Decision,
    string Detail);

public sealed record NetworkSummaryDto(
    string Classification,
    string? PublicIPv4,
    string? PublicIPv6,
    string? Gateway,
    string? AdapterSummary,
    bool UpnpAvailable,
    bool MappedPort,
    string? ReachabilityNote,
    string CheckedAt);

/// <summary>One file that arrived from a peer, as the dashboard shows it: what, how big, and from which device.</summary>
public sealed record FileTransferRowDto(string Ts, string Peer, string File, long Bytes, string Path);

/// <summary>One client, as the dashboard's card shows it.</summary>
public sealed record ClientRowDto(
    string Id,
    string Name,
    string Kind,
    string Access,
    bool Revoked,
    string? RevokedAt,
    string CreatedAt,
    string? LastSeenAt,
    int LiveTokens);

public sealed record ClientListDto(IReadOnlyList<ClientRowDto> Clients);

public sealed record ClientChangedDto(string Id, string Name, string? Access, bool Revoked, int? StoppedCalls, int? ClosedRequests);
