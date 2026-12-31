using Bridge.Core.Configuration;

namespace Bridge.Mcp.Runtime;

/// <summary>
/// The last public address this machine had, kept as a breadcrumb.
///
/// The tunnel itself is the core's now: it holds the client, the guard and the health watch. This is the one piece of the
/// old service worth keeping in the host, because the window shows it when nothing is running - "the address it had last
/// time" is what makes a reconnect a decision rather than a guess - and it describes the machine rather than the tunnel.
/// </summary>
public static class TunnelMemory
{
    private static string File(BridgeOptions options) => Path.Combine(options.DataDirectory, "tunnel", "last-url.txt");

    /// <summary>Remembers an address a start reported. A missing breadcrumb is never a reason to fail a start.</summary>
    public static void Remember(BridgeOptions options, string url)
    {
        try
        {
            var path = File(options);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, url);
        }
        catch { /* the next start writes it again */ }
    }

    /// <summary>The last address, or null when there has never been one.</summary>
    public static string? LastKnownAddress(BridgeOptions options)
    {
        try
        {
            var path = File(options);
            return System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path).Trim() : null;
        }
        catch { return null; }
    }
}
