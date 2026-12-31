namespace Bridge.Core.Configuration;

/// <summary>Root configuration for the bridge host. Bound from bridge.config.json + BRIDGE_* env vars.</summary>
public sealed class BridgeOptions
{
    public string DataDirectory { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public ServerOptions Server { get; set; } = new();
    public SecurityOptions Security { get; set; } = new();
    public ExecutionOptions Execution { get; set; } = new();
    public LoggingOptions Logging { get; set; } = new();
    public NetworkOptions Network { get; set; } = new();
    public TunnelOptions Tunnel { get; set; } = new();
    public RateLimitOptions RateLimits { get; set; } = new();
    public MobileOptions Mobile { get; set; } = new();
    public CoreOptions Core { get; set; } = new();

    public static BridgeOptions CreateDefault() => new();
}

/// <summary>
/// The read-only page a phone can open. Off by default, and while it is off its path is not mounted at
/// all: it is the only route on the tunnel origin meant for a browser, so publishing it is the owner's
/// decision and not something an update does quietly.
/// </summary>
public sealed class MobileOptions
{
    public bool Enabled { get; set; } = false;
    /// <summary>
    /// How long a paired phone stays signed in, counted from its last rotation. Twelve hours, not thirty
    /// days: a phone is a device that gets lost, and a stolen session should stop working the same day.
    /// A phone that is used rotates its token and the clock starts again, so the owner never notices.
    /// </summary>
    public int TokenLifetimeHours { get; set; } = 1;

    /// <summary>
    /// The port the phone page answers on across the local network.
    ///
    /// This is the primary path: a phone on the same WiFi talks to this machine directly, with no public
    /// address in the middle. It is a second listener with its own route list - the phone page and nothing
    /// else - and it answers only clients on this machine's own subnet. The tunnel stays the way to reach
    /// the page from outside, and it is the optional one.
    /// </summary>
    public int LanPort { get; set; } = 8788;

    /// <summary>
    /// Whether the local-network listener is opened at all. On by default because it is the path that
    /// needs nothing else: no account, no provider, no exposure to the internet. It still answers 404 for
    /// everything while the page itself is off, so the two switches are separate on purpose.
    /// </summary>
    public bool LanEnabled { get; set; } = true;
}

public sealed class ServerOptions
{
    /// <summary>Loopback only by default. The bridge is never bound to 0.0.0.0 without explicit config.</summary>
    public string BindAddress { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 8787;
    public bool RequireHttps { get; set; } = true;
    public string McpPath { get; set; } = "/mcp";
    public string AdminPath { get; set; } = "/admin";
    public int MaxRequestBodyBytes { get; set; } = 8 * 1024 * 1024;
    public int RequestTimeoutSeconds { get; set; } = 300;
    public bool EnableDashboardApi { get; set; } = true;
}

public sealed class SecurityOptions
{
    /// <summary>Standard | Elevated | OwnerFullTrust</summary>
    public string DefaultProfile { get; set; } = "Standard";
    public bool RequireOAuth { get; set; } = true;
    public bool AllowPairingFallback { get; set; } = true;
    public int PairingWindowSeconds { get; set; } = 300;
    public int AccessTokenLifetimeSeconds { get; set; } = 3600;
    public int RefreshTokenLifetimeSeconds { get; set; } = 2592000;
    public bool AuditEveryToolCall { get; set; } = true;

    /// <summary>
    /// Whether the OpenAI function-calling door may be reached through the tunnel.
    ///
    /// Off, and it stays off until the owner says otherwise: publishing it widens what the internet can reach,
    /// and a default that is safe is the only default worth having. It is a setting rather than a code path so
    /// that the day he says yes, it is one line in the config and the test that already exists flips with it.
    /// </summary>
    public bool PublishOpenAiDoor { get; set; } = false;
    /// <summary>Tools that may never run under Standard profile even if authorized.</summary>
    public string[] ElevatedOnlyTools { get; set; } =
    {
        "shell.execute_elevated", "system.set_env_machine", "system.install_msi",
        "process.start_elevated", "filesystem.write_protected", "desktop.input_system"
    };
}

/// <summary>
/// The outbound tunnel. Off until the user turns it on from the dashboard: nothing leaves the machine
/// unless someone asks for it, and the dashboard says so while it is up.
/// </summary>
public sealed class TunnelOptions
{
    /// <summary>Which tunnel client to run: "ngrok" (default) or "tailscale".</summary>
    public string Provider { get; set; } = "ngrok";
    /// <summary>
    /// The reserved hostname to publish on, when the provider has one. Empty means "whatever the
    /// provider assigns". A free ngrok account's dev domain is fixed, so setting it makes the public
    /// address the same on every start.
    ///
    /// Empty is the default, and it has to stay empty: this value ships inside the installer, so a
    /// hostname here is the address every person who installs this build would advertise, and it was
    /// one developer's own tunnel. Whoever wants a fixed address sets their own.
    /// </summary>
    public string PublicHostname { get; set; } = "";
    /// <summary>Whether the tunnel starts automatically with the host. Off by default.</summary>
    public bool Enabled { get; set; } = false;
    /// <summary>Path to the tunnel client. Empty means the copy next to the host.</summary>
    public string ClientPath { get; set; } = "";
    /// <summary>Extra arguments for the tunnel client, for a named tunnel instead of a quick one.</summary>
    public string ExtraArguments { get; set; } = "";
    /// <summary>How long to wait for a public URL before calling the attempt failed.</summary>
    public int StartTimeoutSeconds { get; set; } = 45;
    /// <summary>How often to check the public address while the tunnel is up. Each check is one request
    /// against the provider's monthly quota, so this is minutes, not seconds.</summary>
    public int HealthCheckMinutes { get; set; } = 10;
    /// <summary>
    /// The extra loopback port the tunnel client points at. It serves the MCP and OAuth endpoints only;
    /// the admin API the dashboard uses is not mounted on it, so exposing the tunnel cannot expose the
    /// dashboard surface.
    ///
    /// It must not be <see cref="MobileOptions.LanPort"/>. The two doors look identical to a request -
    /// same loopback address, same port - and the route gates are chosen by port, so an accidental match
    /// hands tunnel traffic to the phone page's gate and every agent-facing path answers 404 from outside.
    /// That is exactly what 1.15.0 shipped, and it is why the default is 8790 and why the host refuses to
    /// start when the two are equal.
    /// </summary>
    public int OriginPort { get; set; } = 8790;

    /// <summary>
    /// How long a tunnel stays open before it closes itself, in hours. Four by default, and 0 means never.
    ///
    /// A public address is easy to leave open by accident: connect it to check something from a phone, close
    /// the laptop, and the machine is still on the internet next morning. A cap that closes it by itself
    /// turns "forgot to turn it off" into "it turned itself off", and the dashboard and the phone page both
    /// show the time it will close.
    /// </summary>
    public int AutoCloseHours { get; set; } = 4;
}

/// <summary>
/// Limits for the endpoints that become reachable from the internet when the tunnel is up. See
/// RateLimiter for the reasoning behind each number.
/// </summary>
public sealed class RateLimitOptions
{
    public int PairPerMinute { get; set; } = 5;
    public int PairLockoutAfterFailures { get; set; } = 10;
    public int PairLockoutMinutes { get; set; } = 15;
    public int RegisterPerMinute { get; set; } = 10;
    public int AuthorizePerMinute { get; set; } = 20;
    public int TokenPerMinute { get; set; } = 20;
    public int TokenLockoutAfterFailures { get; set; } = 30;
    public int TokenLockoutMinutes { get; set; } = 5;
    public int AdminPerMinute { get; set; } = 300;
    public int McpPerMinute { get; set; } = 240;
    /// <summary>The phone page: it polls while open, and its approve route does a signature check per call.</summary>
    /// <summary>
    /// Requests a minute a single phone may make. The page polls every five seconds, so a live page is
    /// about twelve; 600 is fifty pages' worth and still bounds a flood. It was 120, which one install
    /// plus a reload could reach, and a first visit answered 429.
    /// </summary>
    public int MobilePerMinute { get; set; } = 600;
}

public sealed class ExecutionOptions
{
    public int DefaultTimeoutSeconds { get; set; } = 60;
    public int MaxOutputBytes { get; set; } = 262144;
    public int MaxConcurrentTasks { get; set; } = 4;
    public int LeaseSeconds { get; set; } = 120;
    public int MaxAttempts { get; set; } = 3;
    public string ShellWindows { get; set; } = "cmd.exe";
    public string ShellPosix { get; set; } = "/bin/sh";
    public string[] FilesystemReadRoots { get; set; } = Array.Empty<string>();
    public string[] FilesystemWriteRoots { get; set; } = Array.Empty<string>();
    public bool AllowDriveWideFilesystem { get; set; } = true;
}

public sealed class LoggingOptions
{
    public string Level { get; set; } = "Information";
    public bool WriteFiles { get; set; } = true;
    public int RetentionDays { get; set; } = 14;
    public int ExecutionLogTail { get; set; } = 500;
}

public sealed class NetworkOptions
{
    public bool RunDiagnosticsOnStartup { get; set; } = false;
    public string[] ReachabilityProbes { get; set; } = { "https://api.ipify.org", "https://ifconfig.me/ip" };
    public int DiagnosticsTimeoutSeconds { get; set; } = 8;
    public bool AllowUpnpMapping { get; set; } = false;
    public int UpnpLeaseSeconds { get; set; } = 3600;
}

