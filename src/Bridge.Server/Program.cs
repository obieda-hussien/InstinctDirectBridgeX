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
