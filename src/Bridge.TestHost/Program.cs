using Bridge.Core.Configuration;
using Bridge.Mcp;

// Cross-platform harness: mounts the same bridge host so MCP, authorization, tasks and network
// logic can be exercised on Linux. Windows-only engines are absent, exactly as intended.
string? Arg(string name) => args.FirstOrDefault(a => a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))?[(name.Length + 1)..];

var dataDirectory = Arg("--data") ?? Path.Combine(Path.GetTempPath(), "bridge-testhost-" + Guid.NewGuid().ToString("N")[..8]);
var port = Arg("--port") ?? "8799";
var https = string.Equals(Arg("--https"), "true", StringComparison.OrdinalIgnoreCase);

var overrides = new Dictionary<string, string?>
{
    ["DataDirectory"] = dataDirectory,
    ["Server:Port"] = port,
    ["Server:BindAddress"] = "127.0.0.1",
    ["Server:RequireHttps"] = https ? "true" : "false",
    // Each harness instance needs its own tunnel-origin port, or two hosts on one machine collide.
    ["Tunnel:OriginPort"] = Arg("--origin-port") ?? (int.Parse(port) + 1).ToString(),
    // And its own port for the phone's local-network listener, for the same reason: two harnesses on one
    // machine would otherwise fight over the default one and the second would not start.
    ["Mobile:LanPort"] = Arg("--lan-port") ?? (int.Parse(port) + 2).ToString(),
    ["Logging:WriteFiles"] = "false",
    ["Logging:Level"] = "Warning"
};
// Only when asked: the harness has to be able to exercise both origin paths - a reserved hostname from
// config, and the fallback to the request's own host - without changing the default every other test sees.
if (Arg("--public-hostname") is { } publicHostname) overrides["Tunnel:PublicHostname"] = publicHostname;

var options = BridgeConfigLoader.Load(dataDirectory, overrides);

var result = BridgeHost.Build(args, configurePlatformEngines: null, options);
await result.App.RunAsync();
