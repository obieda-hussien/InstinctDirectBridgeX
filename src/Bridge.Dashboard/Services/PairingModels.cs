namespace Bridge.Dashboard.Services;

public sealed record PairingCodeDto(string Code, string ExpiresAt, string? Note);
public sealed record ProfileStateDto(string Active, string[] Available, string? Description);
public sealed record ProfileChangeDto(string? Name);

/// <summary>The read-only page a phone can open: whether it is on, and the link that opens it.</summary>
public sealed record MobileStatusDto(bool Enabled, int LifetimeDays, string? ExpiresAt, string? Url,
    string? PairingCode = null, string? PairingExpiresAt = null, List<MobileSessionDto>? Sessions = null);

/// <summary>One phone that paired. The token is not in here and never will be.</summary>
public sealed record MobileSessionDto(string Id, string Label, string? CreatedAt, string? LastUsedAt, string? ExpiresAt);
