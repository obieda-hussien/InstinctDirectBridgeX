namespace Bridge.Dashboard.Services;

public sealed record PairingCodeDto(string Code, string ExpiresAt, string? Note);
public sealed record ProfileStateDto(string Active, string[] Available, string? Description);
public sealed record ProfileChangeDto(string? Name);

/// <summary>The read-only page a phone can open: whether it is on, and the link that opens it.</summary>
public sealed record MobileStatusDto(bool Enabled, int LifetimeDays, string? ExpiresAt, string? Url,
    string? PairingCode = null, string? PairingExpiresAt = null, List<MobileSessionDto>? Sessions = null,
    // The address to open on the phone, decided by the bridge: the local network first, the tunnel only as
    // the way in from outside. Every one of these is a real address the bridge is answering on.
    string? Origin = null, string? PageUrl = null, string? LanOrigin = null, string? LanPageUrl = null,
    int LanPort = 0, bool LanEnabled = false, string? TunnelOrigin = null,
    // Instructions the phone queued that the agent has not answered yet, and when the oldest arrived.
    int CommandsWaiting = 0, string? OldestCommandAt = null);

/// <summary>One phone that paired. The token is not in here and never will be.</summary>
public sealed record MobileSessionDto(string Id, string Label, string? CreatedAt, string? LastUsedAt, string? ExpiresAt);
