namespace Bridge.Dashboard.Services;

public sealed record TunnelStatusDto(
    bool Running,
    string? PublicUrl,
    string? StartedAt,
    string? LastError,
    bool EnabledInConfig,
    int OriginPort,
    bool ClientFound,
    string? CertificateThumbprint,
    bool ReachableFromInternet,
    string? Provider = null,
    bool TokenConfigured = false,
    string? ConfigurationHint = null,
    string? ConfiguredHostname = null,
    string? LastKnownAddress = null,
    string? AgentVersion = null,
    bool CrashGuardActive = true,
    bool AddressAnswering = true,
    string? AgentPath = null,
    bool AutoConnect = false);

public sealed record TunnelTokenResultDto(bool Configured, string? Provider);

/// <summary>The reserved domain the account owns. Not a secret: it is the address published to the internet.</summary>
public sealed record TunnelHostnameResultDto(bool Configured, string? Hostname, string? Error);
public sealed record AgentDownloadResultDto(bool Ok, string? Path, string? Error);

public sealed record TunnelStartResultDto(bool Ok, string? PublicUrl, string? Error);
public sealed record TunnelStopResultDto(bool Ok, string? Error, bool Running, string? PublicUrl, string? Note);

public sealed record AutoConnectDto(bool AutoConnect);

public sealed record StartupDto(bool Enabled, bool Supported);
