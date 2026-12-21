namespace Bridge.Engines;

/// <summary>Raised by an engine when a tool call cannot be honoured. Tools turn this into a structured error result.</summary>
public sealed class BridgeToolException : Exception
{
    public string Code { get; }
    public BridgeToolException(string code, string message) : base(message) => Code = code;
}

public sealed record ShellRequest(
    string Command,
    string? Shell = null,
    string? WorkingDirectory = null,
    int? TimeoutSeconds = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    int? MaxOutputBytes = null);

public sealed record ShellResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    long DurationMs,
    bool TimedOut,
    bool Truncated,
    string Shell,
    string WorkingDirectory);

public sealed record FileEntryInfo(
    string Path,
    string Name,
    bool IsDirectory,
    long Size,
    string LastWriteUtc,
    string? Attributes);

public sealed record FileStatInfo(
    string Path,
    bool Exists,
    bool IsDirectory,
    long Size,
    string? CreatedUtc,
    string? LastWriteUtc,
    string? Sha256,
    bool IsReadOnly);

public sealed record FileReadResult(string Path, string Content, long BytesRead, bool Truncated, string Encoding);

public sealed record ProcessInfoDto(
    int Pid,
    string Name,
    long WorkingSetBytes,
    string? StartTimeUtc,
    int? SessionId,
    string? MainWindowTitle,
    string? Path);

public sealed record DriveInfoDto(
    string Name,
    string? Label,
    string Format,
    long TotalBytes,
    long FreeBytes,
    string DriveType);

public sealed record SystemInfoDto(
    string MachineName,
    string OsDescription,
    string OsVersion,
    string Architecture,
    string UserName,
    bool IsElevated,
    int ProcessorCount,
    long TotalMemoryBytes,
    long AvailableMemoryBytes,
    long UptimeSeconds,
    string DotNetVersion,
    string LocalTime,
    string TimeZone,
    string CurrentDirectory,
    string TempPath);

public sealed record ServiceInfoDto(string Name, string DisplayName, string Status, string StartType);

public sealed record NetworkAdapterDto(
    string Name,
    string Description,
    string Status,
    string InterfaceType,
    string? MacAddress,
    long SpeedBitsPerSecond,
    string[] UnicastAddresses,
    string[] Gateways,
    bool DhcpEnabled);

/// <summary>
/// Elevated execution, implemented on Windows by the desktop project through the UAC helper.
/// Absent on hosts that cannot elevate; tools then report elevation_unavailable.
/// </summary>
public interface IElevationService
{
    bool IsAvailable { get; }
    Task<Bridge.Core.Security.ElevatedResponse> PingAsync(CancellationToken ct);
    Task<ShellResult> RunShellAsync(ShellRequest request, CancellationToken ct);
    Task<int> StartProcessAsync(string fileName, string? arguments, string? workingDirectory, CancellationToken ct);
    Task SetMachineEnvironmentAsync(string name, string? value, CancellationToken ct);
}
