using System.Diagnostics;
using Bridge.Core.Configuration;

namespace Bridge.Mcp.Runtime.Tunnels;

/// <summary>
/// The one place a provider is chosen. Swapping it is a config value, not a rewrite: the kill switch,
/// the origin port, the rate limits and the dashboard all talk to ITunnelProvider.
/// </summary>
public static class TunnelProviderFactory
{
    public const string Ngrok = "ngrok";
    public const string Tailscale = "tailscale";

    public static ITunnelProvider Create(BridgeOptions options) => options.Tunnel.Provider?.Trim().ToLowerInvariant() switch
    {
        Tailscale => new TailscaleProvider(options),
        _ => new NgrokProvider(options)
    };
}

/// <summary>
/// Tailscale Funnel, kept as the swap-in if ngrok's free limits ever bite: same shape, stable
/// `machine.tailnet.ts.net` name, and its relay is a TCP proxy so it carries Server-Sent Events.
///
/// Not exercised in this build: there is no tailnet on the build machine. It exists so the next
/// provider is a file, not a redesign.
/// </summary>
public sealed class TailscaleProvider : ITunnelProvider
{
    private readonly BridgeOptions _options;
    public TailscaleProvider(BridgeOptions options) => _options = options;

    public string Name => "tailscale";

    public bool IsConfigured => true;

    public string ConfigurationHint =>
        "Tailscale Funnel needs the Tailscale client installed and signed in, with HTTPS certificates enabled for the tailnet.";

    public string? ResolveClient()
    {
        if (!string.IsNullOrWhiteSpace(_options.Tunnel.ClientPath) && File.Exists(_options.Tunnel.ClientPath))
            return _options.Tunnel.ClientPath;

        foreach (var candidate in new[]
                 {
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         "Tailscale", "tailscale.exe"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                         "Tailscale", "tailscale.exe")
                 })
            if (File.Exists(candidate)) return candidate;

        return "tailscale.exe";
    }

    public string? WriteConfig(string configDirectory) => null;

    public ProcessStartInfo BuildStartInfo(string client, string originUrl, string? configPath)
    {
        // Funnel only listens on 443, 8443 or 10000, so it targets the origin port directly.
        var arguments = "funnel --bg " + _options.Tunnel.OriginPort;
        if (!string.IsNullOrWhiteSpace(_options.Tunnel.ExtraArguments)) arguments += " " + _options.Tunnel.ExtraArguments;
        return new ProcessStartInfo(client, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
    }

    public string? ParsePublicUrl(string line)
    {
        var index = line.IndexOf("https://", StringComparison.OrdinalIgnoreCase);
        if (index < 0 || !line.Contains(".ts.net", StringComparison.OrdinalIgnoreCase)) return null;
        var end = index;
        while (end < line.Length && !char.IsWhiteSpace(line[end]) && line[end] != '"') end++;
        return line[index..end].TrimEnd('/', '.');
    }
}
