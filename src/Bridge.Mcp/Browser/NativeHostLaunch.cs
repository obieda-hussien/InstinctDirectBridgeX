namespace Bridge.Mcp.Browser;

/// <summary>
/// How the native host knows it is the native host.
///
/// Chrome and Edge start the executable named in the manifest with the calling extension's origin as the first
/// argument and nothing else: a native messaging manifest's `path` cannot carry switches. So a host that only
/// answers a `--native-host` flag is a host a browser can never start - it comes up as a server, finds the port
/// taken and exits, and the extension talks into a closed pipe while every screen says nothing is wrong. The
/// extension e2e found exactly that.
/// </summary>
public static class NativeHostLaunch
{
    public static bool IsBrowserLaunch(string[] args) =>
        args.Length > 0 && args[0].StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase);
}
