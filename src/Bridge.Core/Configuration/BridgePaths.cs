namespace Bridge.Core.Configuration;

/// <summary>Resolves the on-disk locations the bridge uses. Windows: %LOCALAPPDATA%\InstinctBridgeX, Linux: ~/.local/share/instinct-bridge.</summary>
public static class BridgePaths
{
    public const string ProductName = "InstinctBridgeX";

    public static string DefaultDataDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local))
                local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local");
            return Path.Combine(local, ProductName);
        }
        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (!string.IsNullOrWhiteSpace(xdg)) return Path.Combine(xdg, "instinct-bridge");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "instinct-bridge");
    }

    public static string DatabasePath(string dataDirectory) => Path.Combine(dataDirectory, "bridge.db");
    public static string ConfigPath(string dataDirectory) => Path.Combine(dataDirectory, "bridge.config.json");
    public static string LogDirectory(string dataDirectory) => Path.Combine(dataDirectory, "logs");
    public static string ArtifactDirectory(string dataDirectory) => Path.Combine(dataDirectory, "artifacts");
    public static string CertificateDirectory(string dataDirectory) => Path.Combine(dataDirectory, "certs");
    public static string TaskSpoolDirectory(string dataDirectory) => Path.Combine(dataDirectory, "tasks");

    public static void EnsureCreated(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        Directory.CreateDirectory(LogDirectory(dataDirectory));
        Directory.CreateDirectory(ArtifactDirectory(dataDirectory));
        Directory.CreateDirectory(CertificateDirectory(dataDirectory));
        Directory.CreateDirectory(TaskSpoolDirectory(dataDirectory));
    }
}
