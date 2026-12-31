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

// Starting with Windows: the owner's switch, from a command line, so an agent can turn it on deliberately
// instead of editing the registry itself. Off until someone asks for it, exactly like the dashboard's toggle -
// starting the bridge never starts the tunnel, so this cannot expose the machine on its own.
if (args.Contains("--register-startup", StringComparer.OrdinalIgnoreCase)
    || args.Contains("--unregister-startup", StringComparer.OrdinalIgnoreCase)
    || args.Contains("--startup-status", StringComparer.OrdinalIgnoreCase))
{
    if (!Bridge.Core.Domain.StartupRegistration.IsSupported)
    {
        Console.Error.WriteLine("a start-up entry is a Windows thing, and this build has none on this platform");
        Environment.ExitCode = 1;
        return;
    }
    if (args.Contains("--startup-status", StringComparer.OrdinalIgnoreCase))
    {
        Console.WriteLine(Bridge.Core.Domain.StartupRegistration.IsEnabled() ? "enabled" : "disabled");
        return;
    }
    var started = args.Contains("--register-startup", StringComparer.OrdinalIgnoreCase)
        ? Bridge.Core.Domain.StartupRegistration.Enable(
            System.IO.Path.Combine(AppContext.BaseDirectory, "InstinctBridgeX.exe"))
        : Bridge.Core.Domain.StartupRegistration.Disable();
    Console.WriteLine((started ? "wrote " : "could not write ")
        + Bridge.Core.Domain.StartupRegistration.ValueName + " in HKCU "
        + Bridge.Core.Domain.StartupRegistration.RunKeyPath);
    if (!started) Environment.ExitCode = 1;
    return;
}

// Registering the browser half, done from the installer because it is the only moment the extension and the
// executable are both in their final place. No web server is built for this: it writes one manifest and three
// registry values and exits, which is why it cannot half-start a bridge.
if (args.Contains("--register-browser-host", StringComparer.OrdinalIgnoreCase)
    || args.Contains("--unregister-browser-host", StringComparer.OrdinalIgnoreCase)
    || args.Contains("--browser-host-check", StringComparer.OrdinalIgnoreCase))
{
    var install = AppContext.BaseDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar);
    var exe = System.IO.Path.Combine(install, OperatingSystem.IsWindows() ? "InstinctBridgeX.exe" : "InstinctBridgeX");

    // The question a grey browser card raises, answered in one command: what will a browser actually find? It
    // names the manifest, the executable, the allowed origin and every registry key with its current value, and
    // it exits non-zero when a browser cannot start the host - so it is as useful to a script as to a person.
    if (args.Contains("--browser-host-check", StringComparer.OrdinalIgnoreCase))
    {
        var report = Bridge.Mcp.Browser.BrowserHostRegistration.Inspect(install);
        foreach (var line in report.Lines) Console.WriteLine(line);
        if (!report.Healthy) Console.WriteLine("result     a browser cannot start the host from here");
        Environment.ExitCode = report.Healthy ? 0 : 1;
        return;
    }

    if (args.Contains("--unregister-browser-host", StringComparer.OrdinalIgnoreCase))
    {
        foreach (var item in Bridge.Mcp.Browser.BrowserHostRegistration.Unregister(install))
            Console.WriteLine("removed " + item);
        return;
    }

    var registration = Bridge.Mcp.Browser.BrowserHostRegistration.Register(install, exe);
    Console.WriteLine("wrote " + registration.Manifest);
    foreach (var item in registration.Written) Console.WriteLine("wrote " + item);
    foreach (var item in registration.Failed) Console.WriteLine("could not write " + item);
    Console.WriteLine("wrote " + registration.Receipt);
    // A machine with no browser on it still gets its keys written, because the registry does not need the browser
    // to exist. So no key at all is not "nothing to do here", it is a registration that failed - and the
    // installer turns this exit code into a failed install that says so.
    if (registration.Written.Count == 0)
    {
        Console.Error.WriteLine("no browser key could be written, so no browser can start the host ("
            + registration.Failed.Count + " keys refused)");
        Environment.ExitCode = 1;
    }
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
