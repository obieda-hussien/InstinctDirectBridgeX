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

// The browser's own face. Chrome starts this process when the extension connects, and speaks to it over
// stdin/stdout; nothing else may be written to stdout. It is checked before anything else is built, because a
// native host that starts a web server would be a web server Chrome holds open.
if (args.Contains("--native-host", StringComparer.OrdinalIgnoreCase))
{
    Environment.ExitCode = await Bridge.Server.NativeHostMode.RunAsync(args);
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
