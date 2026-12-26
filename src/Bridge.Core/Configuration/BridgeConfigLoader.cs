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

    /// <summary>
    /// The first port at or after <paramref name="start"/> that nothing on this machine is listening on and
    /// that is not in <paramref name="avoid"/>.
    /// </summary>
    public static int FreePort(int start, IReadOnlyCollection<int> avoid)
    {
        for (var port = Math.Max(1, start); port < start + 200 && port <= 65535; port++)
        {
            if (avoid.Contains(port)) continue;
            try
            {
                using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();
                return port;
            }
            catch (System.Net.Sockets.SocketException)
            {
                // Something holds it. Next.
            }
        }
        return start;
    }

    /// <summary>
    /// Writes one value into the config file, leaving every other key exactly as it was. The owner never
    /// edits this file by hand, so a repair has to land here rather than in a sentence in a document.
    /// </summary>
    public static bool TryPersistTunnelOriginPort(string dataDirectory, int port)
    {
        try
        {
            var path = BridgePaths.ConfigPath(dataDirectory);
            if (!File.Exists(path)) WriteDefaultConfigIfMissing(dataDirectory);
            var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) as System.Text.Json.Nodes.JsonObject;
            if (root is null) return false;
            if (root["Tunnel"] is not System.Text.Json.Nodes.JsonObject tunnel)
            {
                tunnel = new System.Text.Json.Nodes.JsonObject();
                root["Tunnel"] = tunnel;
            }
            tunnel["OriginPort"] = port;
            File.WriteAllText(path, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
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
            "TokenLifetimeHours": 1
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
            "PublicHostname": ""
          }
        }
        """;
        Directory.CreateDirectory(dataDirectory);
        File.WriteAllText(path, json);
        return path;
    }
}
