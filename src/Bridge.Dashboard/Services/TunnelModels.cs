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
    bool ReachableFromInternet);

public sealed record TunnelStartResultDto(bool Ok, string? PublicUrl, string? Error);
public sealed record TunnelStopResultDto(bool Ok, string? Error, bool Running, string? PublicUrl, string? Note);
