using Microsoft.Extensions.Configuration;

namespace Bridge.Core.Configuration;

public static class BridgeConfigLoader
{
    /// <summary>
    /// Load order: defaults -> bridge.config.json (data dir) -> bridge.config.json (cwd) -> BRIDGE_* environment variables.
    /// </summary>
    public static BridgeOptions Load(string? dataDirectory = null, IDictionary<string, string?>? overrides = null)
    {
        var dataDir = string.IsNullOrWhiteSpace(dataDirectory) ? BridgePaths.DefaultDataDirectory() : dataDirectory!;

        var builder = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataDirectory"] = dataDir,
                ["DeviceName"] = Environment.MachineName
            });

        var dataConfig = BridgePaths.ConfigPath(dataDir);
        if (File.Exists(dataConfig)) builder.AddJsonFile(dataConfig, optional: true, reloadOnChange: false);
        var cwdConfig = Path.Combine(Directory.GetCurrentDirectory(), "bridge.config.json");
        if (File.Exists(cwdConfig) && !string.Equals(cwdConfig, dataConfig, StringComparison.OrdinalIgnoreCase))
            builder.AddJsonFile(cwdConfig, optional: true, reloadOnChange: false);

        builder.AddEnvironmentVariables("BRIDGE_");
        if (overrides is not null) builder.AddInMemoryCollection(overrides);

        var options = new BridgeOptions();
        builder.Build().Bind(options);
        if (string.IsNullOrWhiteSpace(options.DataDirectory)) options.DataDirectory = dataDir;
        return options;
    }

    public static string WriteDefaultConfigIfMissing(string dataDirectory)
    {
        var path = BridgePaths.ConfigPath(dataDirectory);
        if (File.Exists(path)) return path;
        var json = """
        {
          "DataDirectory": "",
          "DeviceName": "",
          "Server": {
            "BindAddress": "127.0.0.1",
            "Port": 8787,
            "RequireHttps": true,
            "McpPath": "/mcp",
            "AdminPath": "/admin",
            "RequestTimeoutSeconds": 300
          },
          "Mobile": {
            "Enabled": false,
            "TokenLifetimeDays": 30
          },
          "Security": {
            "DefaultProfile": "Standard",
            "RequireOAuth": true,
            "AllowPairingFallback": true,
            "PairingWindowSeconds": 300,
            "AccessTokenLifetimeSeconds": 3600
          },
          "Execution": {
            "DefaultTimeoutSeconds": 60,
            "MaxOutputBytes": 262144,
            "MaxConcurrentTasks": 4,
            "LeaseSeconds": 120,
            "MaxAttempts": 3
          },
          "Logging": { "Level": "Information", "WriteFiles": true, "RetentionDays": 14 },
          "Network": { "RunDiagnosticsOnStartup": false, "AllowUpnpMapping": false },
          "Tunnel": {
            "Enabled": false,
            "Provider": "ngrok",
            "PublicHostname": "<your-static-domain>.ngrok-free.dev"
          }
        }
        """;
        Directory.CreateDirectory(dataDirectory);
        File.WriteAllText(path, json);
        return path;
    }
}
