using Bridge.Desktop;
using Bridge.Engines;
using Bridge.Mcp;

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
