using System.IO;
using Bridge.Desktop;
using Bridge.Engines;
using Bridge.Mcp;

// The admin token, printed for the user who owns this data directory. It exists because the token is no
// longer readable on disk on Windows (DPAPI), and the local scripts that drive the admin API still need it.
// It prints to stdout and exits; nothing is started and nothing is written.
if (args.Contains("--print-admin-token"))
{
    var data = args.FirstOrDefault(a => a.StartsWith("--data=", StringComparison.OrdinalIgnoreCase))?[7..]
        ?? Bridge.Core.Configuration.BridgePaths.DefaultDataDirectory();
    Console.WriteLine(Bridge.Mcp.BridgeHost.EnsureAdminToken(data));
    return;
}

// Registering the browser half, done from the installer because it is the only moment the extension and the
// executable are both in their final place. No web server is built for this: it writes one manifest and three
// registry values and exits, which is why it cannot half-start a bridge.
if (args.Contains("--register-browser-host", StringComparer.OrdinalIgnoreCase)
    || args.Contains("--unregister-browser-host", StringComparer.OrdinalIgnoreCase))
{
    var install = AppContext.BaseDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar);
    var exe = System.IO.Path.Combine(install, OperatingSystem.IsWindows() ? "InstinctBridgeX.exe" : "InstinctBridgeX");
    var unregister = args.Contains("--unregister-browser-host", StringComparer.OrdinalIgnoreCase);
    var touched = unregister
        ? Bridge.Mcp.Browser.BrowserHostRegistration.Unregister(install)
        : Bridge.Mcp.Browser.BrowserHostRegistration.Register(install, exe);
    foreach (var item in touched) Console.WriteLine((unregister ? "removed " : "wrote ") + item);
    return;
}

// The browser's own face. Chrome starts this process when the extension connects, and speaks to it over
// stdin/stdout; nothing else may be written to stdout. It is checked before anything else is built, because a
// native host that starts a web server would be a web server Chrome holds open.
// Two ways in: a person or a script says so, or a browser started this process itself. The second is the one
// that matters - a native messaging manifest cannot pass switches, so the origin Chrome hands us is the only
// signal that this run is the browser's host and not a server.
if (args.Contains("--native-host", StringComparer.OrdinalIgnoreCase) || Bridge.Mcp.Browser.NativeHostLaunch.IsBrowserLaunch(args))
{
    Environment.ExitCode = await Bridge.Server.NativeHostMode.RunAsync(args);
    return;
}

// The command line door: a person or a script on this machine, using the same registry as everybody else. It is
// checked before the host is built because none of these modes start a server.
if (Bridge.Server.CliMode.Wants(args))
{
    Environment.ExitCode = await Bridge.Server.CliMode.RunAsync(args);
    return;
}

// The Windows host: mounts the shared bridge host and injects the Windows-only desktop engine.
// Phase 3 adds the desktop engine registration here.
var result = BridgeHost.Build(args, services =>
{
    services.AddSingleton<SessionMonitor>();
    services.AddSingleton<IDesktopEngine>(sp => new DesktopEngine(
        sp.GetRequiredService<Bridge.Core.Configuration.BridgeOptions>(),
        sp.GetRequiredService<SessionMonitor>()));
    services.AddSingleton<IApplicationsEngine, ApplicationsEngine>();
    services.AddSingleton<IElevationService, ElevationService>();
});
await result.App.RunAsync();
