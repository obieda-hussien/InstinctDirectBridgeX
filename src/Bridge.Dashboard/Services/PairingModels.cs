namespace Bridge.Dashboard.Services;

public sealed record PairingCodeDto(string Code, string ExpiresAt, string? Note);
public sealed record ProfileStateDto(string Active, string[] Available, string? Description);
public sealed record ProfileChangeDto(string? Name);
