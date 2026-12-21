using System.Diagnostics;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Core.Security;

namespace Bridge.Mcp.Runtime.Tunnels;

/// <summary>
/// One tunnel client, behind one interface, so the provider can be swapped without touching the
/// kill switch, the rate limits, the origin port or the dashboard.
///
/// Adding a provider means implementing four things: where the client binary is, what to write into a
/// private config, how to build the command line, and how to recognise its public address in its own
/// output. Nothing else in the product knows which provider is in use.
/// </summary>
public interface ITunnelProvider
{
    /// <summary>Stable id, also the value of Tunnel:Provider in the config file.</summary>
    string Name { get; }

    /// <summary>The executable to run, or null when it cannot be found.</summary>
    string? ResolveClient();

    /// <summary>Whether the provider has what it needs to start: a credential, a config, a binary.</summary>
    bool IsConfigured { get; }

    /// <summary>What to tell the user when IsConfigured is false. Plain words, no secret in it.</summary>
    string ConfigurationHint { get; }

    /// <summary>Writes the provider's private config file and returns the path, or null when it needs none.</summary>
    string? WriteConfig(string configDirectory);

    /// <summary>The process to start. The origin is the loopback URL of the tunnel-origin listener.</summary>
    ProcessStartInfo BuildStartInfo(string client, string originUrl, string? configPath);

    /// <summary>The public address in a line of the client's output, or null when the line has none.</summary>
    string? ParsePublicUrl(string line);
}

/// <summary>
/// ngrok. The reason it is the default: a free account's reserved dev domain does not change when the
/// agent restarts, so the client is configured once and the address survives restarts, and its edge
/// passes Server-Sent Events through, which the MCP transport requires.
/// </summary>
public sealed class NgrokProvider : ITunnelProvider
{
    private readonly BridgeOptions _options;
    private readonly string _secretPath;

    public NgrokProvider(BridgeOptions options)
    {
        _options = options;
        _secretPath = Path.Combine(options.DataDirectory, "secrets", "ngrok.authtoken");
    }

    public string Name => "ngrok";

    public bool IsConfigured => SecretStore.Exists(_secretPath);

    public string ConfigurationHint =>
        "No ngrok authtoken is stored. Paste one from your ngrok account (dashboard.ngrok.com, Your Authtoken) " +
        "into the Internet Access tab. Without it the tunnel cannot start.";

    public string? ResolveClient()
    {
        if (!string.IsNullOrWhiteSpace(_options.Tunnel.ClientPath) && File.Exists(_options.Tunnel.ClientPath))
            return _options.Tunnel.ClientPath;

        foreach (var name in new[] { "ngrok.exe", "ngrok" })
        {
            var local = Path.Combine(AppContext.BaseDirectory, name);
            if (File.Exists(local)) return local;

            var inPath = SearchPath(name);
            if (inPath is not null) return inPath;
        }

        var managed = NgrokAgentInstaller.TargetPath(_options.DataDirectory);
        if (File.Exists(managed)) return managed;

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            var conventional = Path.Combine(localAppData, "ngrok", "ngrok.exe");
            if (File.Exists(conventional)) return conventional;
        }
        return null;
    }

    private static string? SearchPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim(), name);
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* a malformed PATH entry is not a reason to fail */ }
        }
        return null;
    }

    /// <summary>
    /// A private config of our own rather than the user's global one: their machine may already run
    /// ngrok for something else, and pointing this at their file would both break that and spread this
    /// token around. Written 0600, and the token never reaches the command line where every process on
    /// the machine could read it.
    /// </summary>
    public string? WriteConfig(string configDirectory)
    {
        var token = SecretStore.Read(_secretPath);
        if (string.IsNullOrWhiteSpace(token)) return null;

        Directory.CreateDirectory(configDirectory);
        var path = Path.Combine(configDirectory, "ngrok.yml");
        File.WriteAllText(path, "version: 3\nagent:\n  authtoken: \"" + token.Replace("\"", "") + "\"\n");
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }
        return path;
    }

    public ProcessStartInfo BuildStartInfo(string client, string originUrl, string? configPath)
    {
        // --upstream-tls-verify with our own CA is the point: the hop from ngrok's agent to the bridge
        // is verified against the bridge's certificate, not accepted blindly. ngrok does not verify the
        // upstream by default, so this flag is what stops the origin being the weak link.
        var arguments =
            "http " + originUrl +
            " --log stdout --log-format json --log-level info" +
            " --upstream-tls-verify --upstream-tls-verify-cas \"" +
            CertificateStore.EnsurePem(BridgePaths.CertificateDirectory(_options.DataDirectory),
                CertificateStore.Ensure(BridgePaths.CertificateDirectory(_options.DataDirectory))) + "\"";

        // A reserved dev domain is fixed for the account, so the address can be pinned instead of
        // discovered. Passing it explicitly also means a second session on the same account cannot
        // quietly take the name.
        if (!string.IsNullOrWhiteSpace(_options.Tunnel.PublicHostname))
            arguments += " --url https://" + _options.Tunnel.PublicHostname.Trim().TrimEnd('/');

        if (!string.IsNullOrWhiteSpace(configPath)) arguments += " --config \"" + configPath + "\"";
        if (!string.IsNullOrWhiteSpace(_options.Tunnel.ExtraArguments)) arguments += " " + _options.Tunnel.ExtraArguments;

        return new ProcessStartInfo(client, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
    }

    /// <summary>
    /// ngrok logs JSON lines; the public address appears as a "url" field of an "started tunnel"
    /// event. Both the structured field and a plain https URL are accepted, because the agent's log
    /// format has changed across versions and a missed line must not look like a failed start.
    /// </summary>
    public string? ParsePublicUrl(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;

        var marker = line.IndexOf("\"url\"", StringComparison.OrdinalIgnoreCase);
        if (marker >= 0)
        {
            var start = line.IndexOf("https://", marker, StringComparison.OrdinalIgnoreCase);
            if (start >= 0) return TrimUrl(line, start);
        }

        if (!line.Contains("\"msg\"", StringComparison.OrdinalIgnoreCase) &&
            !line.Contains("started tunnel", StringComparison.OrdinalIgnoreCase) &&
            !line.Contains("url=", StringComparison.OrdinalIgnoreCase))
            return null;

        var index = line.IndexOf("https://", StringComparison.OrdinalIgnoreCase);
        return index >= 0 ? TrimUrl(line, index) : null;
    }

    private static string TrimUrl(string line, int start)
    {
        var end = start;
        while (end < line.Length && !char.IsWhiteSpace(line[end]) && line[end] != '"' && line[end] != '\\' && line[end] != ',')
            end++;
        var url = line[start..end].TrimEnd('.', ';');
        return url.Length > "https://".Length ? url : null!;
    }

    /// <summary>Reads the "err" field of an ngrok error line, so a rejected token is reported as such.</summary>
    public static string? ParseError(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            foreach (var field in new[] { "err", "error" })
                if (document.RootElement.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String)
                    return value.GetString();
        }
        catch { /* not JSON */ }

        if (line.Contains("ERR_NGROK", StringComparison.OrdinalIgnoreCase)) return line.Trim();
        return null;
    }
}
