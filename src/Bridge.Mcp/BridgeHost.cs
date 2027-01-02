using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Security.Cryptography;
using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Domain;
using Bridge.Core.Logging;
using Bridge.Core.Security;
using Bridge.Engines;
using Bridge.Mcp.Admin;
using Bridge.Mcp.Public;
using Bridge.Mcp.Runtime;
using Bridge.Mcp.Omni;
using Bridge.Mcp.Security;
using Bridge.Mcp.Tools;
using ModelContextProtocol.Server;

namespace Bridge.Mcp;

public sealed class BridgeHostResult
{
    public required WebApplication App { get; init; }
    public required BridgeOptions Options { get; init; }
    public required BridgeDatabase Database { get; init; }
    public required BridgeRuntime Runtime { get; init; }
    public required AuditJournal Audit { get; init; }
    public required string AdminToken { get; init; }

    /// <summary>The Rust core the host started, so its lifetime is the host's and a test can stop it.</summary>
    public Bridge.Mcp.Core.CoreProcess? Core { get; init; }

    /// <summary>The token ring, so a rotation is visible to the routes without restarting the host.</summary>
    public AdminTokenRing? Tokens { get; init; }
    public required int SchemaVersion { get; init; }
}

/// <summary>
/// Builds the whole bridge host: configuration, database, engines, the MCP endpoint over Streamable HTTP
/// and the local admin API the dashboard reads. Windows-only engines are injected by the caller so the
/// same host can be mounted by a Linux test harness.
/// </summary>
public static class BridgeHost
{
    public static BridgeHostResult Build(string[] args, Action<IServiceCollection>? configurePlatformEngines = null, BridgeOptions? options = null)
    {
        options ??= BridgeConfigLoader.Load();
        BridgePaths.EnsureCreated(options.DataDirectory);
        BridgeConfigLoader.WriteDefaultConfigIfMissing(options.DataDirectory);

        var db = new BridgeDatabase(BridgePaths.DatabasePath(options.DataDirectory));
        var loggerFactory = BridgeLogFactory.Create(options);
        var logger = loggerFactory.CreateLogger("Bridge.Host");

        var schemaVersion = db.Migrate(message => logger.LogInformation("{Migration}", message));
        var device = DeviceIdentity.ResolveAndPersist(db, options);
        var audit = new AuditJournal(db, loggerFactory.CreateLogger<AuditJournal>());
        // The tunnel is the core's now, and nothing here opens one. But the Execution Log has always carried the reason
        // when a machine that was exposed last time comes back closed - silence about that is what makes an owner wonder
        // whether the tunnel is on. The row says the same thing it always did; only the thing that would have opened it
        // has moved.
        if (options.Tunnel.Enabled || Bridge.Mcp.Runtime.TunnelAutoConnect.Read(options.DataDirectory))
        {
            logger.LogWarning("tunnel: not opened at startup. It was on last time; press Connect to open it again.");
            audit.Record("host", "tunnel", "not-started",
                detail: "the tunnel was on last time and was not reopened automatically; it needs a press");
        }
        // The chain key is what turns the journal from a checksum into evidence: an attacker with the database
        // can recompute hashes, and cannot sign a new head without this.
        audit.SignWith(AuditChainKey(options.DataDirectory));
        var runtime = new BridgeRuntime(options, device, schemaVersion);

        // The Rust core, started before the container is built so the tools can be handed its door. A door the config
        // already names is used as given; otherwise the host starts a core when there is a binary beside it, and says
        // what happened when there is not.
        // The dashboard's token, created here rather than later because the core is started with it: one owner of the
        // secret, and the core never has to open the store it lives in.
        var adminToken = EnsureAdminToken(options.DataDirectory);
        var coreProcess = options.Core.IsConfigured
            ? Bridge.Mcp.Core.CoreProcess.External(options.Core, logger)
            : Bridge.Mcp.Core.CoreProcess.Start(options, loggerFactory.CreateLogger("Bridge.Core.Process"), adminToken);
        options.Core = coreProcess.Options;
        if (!coreProcess.IsRunning) logger.LogWarning("The conversation is not being served: {Reason}", coreProcess.NotStarted);
        var coreDoor = Bridge.Mcp.Core.CoreDoor.From(options);

        logger.LogInformation("Device {Device}", device.Summary);
        logger.LogInformation("Database schema v{Schema} at {Path}", schemaVersion, db.DatabasePath);

        var builder = WebApplication.CreateBuilder(FilterArgs(args));
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });
        builder.Logging.AddProvider(new RollingFileLoggerProvider(BridgePaths.LogDirectory(options.DataDirectory), options.Logging.RetentionDays));
        // The framework logs every request and every JSON write at Information, which buried the bridge's own
        // rows under one line per poll from the phone page. Its noise goes to Warning; the bridge's own
        // categories keep whatever level the config asks for.
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
        builder.Logging.AddFilter("System", LogLevel.Warning);

        // Two doors that share a port are one door, and the wrong one. The route gates are chosen by port,
        // so a collision silently hands tunnel traffic to the phone page's gate: /pair, /mcp, /health and
        // /install.md all answer 404 from outside while the phone page keeps working, which looks like a
        // tunnel fault and is not.
        if (options.Mobile.LanPort > 0
            && (options.Mobile.LanPort == options.Tunnel.OriginPort || options.Mobile.LanPort == options.Server.Port))
        {
            // A repair, not a refusal: the owner never edits this file, and a bridge that will not start is
            // worse than one that starts on a different port. The value is written to the config so the
            // tunnel keeps pointing at the same place on the next start.
            var previous = options.Tunnel.OriginPort;
            var moved = BridgeConfigLoader.FreePort(8790,
                new[] { options.Server.Port, options.Mobile.LanPort, options.Tunnel.OriginPort });
            options.Tunnel.OriginPort = moved;
            var written = BridgeConfigLoader.TryPersistTunnelOriginPort(options.DataDirectory, moved);
            logger.LogWarning(
                "Tunnel:OriginPort was {Previous}, the same port as {Other}. Moved it to {Moved}{Written}: the "
                + "tunnel's origin and the phone page's local-network door are told apart by port, and sharing "
                + "one served the tunnel's routes to the phone page's gate, which answered 404 for /pair, /mcp "
                + "and /install.md from outside.",
                previous, options.Mobile.LanPort == previous ? "Mobile:LanPort" : "Server:Port", moved,
                written ? " and wrote it to bridge.config.json" : " (the config file could not be written; set it there)");
        }

        var scheme = options.Server.RequireHttps ? "https" : "http";
        var bind = string.IsNullOrWhiteSpace(options.Server.BindAddress) ? "127.0.0.1" : options.Server.BindAddress;
        var listenUrl = $"{scheme}://{bind}:{options.Server.Port}";

        // The certificate names the address a phone on this network opens, so the warning it shows once is
        // "this machine signed this itself" rather than "this certificate is for another name".
        var lanAddresses = options.Mobile.LanEnabled
            ? Bridge.Mcp.Security.LanNetwork.Candidates().Select(c => c.Address).ToList()
            : null;
        var certificate = options.Server.RequireHttps
            ? CertificateStore.Ensure(BridgePaths.CertificateDirectory(options.DataDirectory), null, lanAddresses)
            : null;
        if (certificate is not null)
            logger.LogInformation("TLS certificate thumbprint {Thumbprint}", certificate.Thumbprint);

        if (IPAddress.TryParse(bind, out var bindAddress))
        {
            // Three listeners, deliberately, each with one job. The main one serves the dashboard's admin
            // API and is loopback only. The second exists solely as the tunnel's origin. The third is the
            // phone's own door on the local network - the path that needs no public address and no third
            // party - and it serves nothing but the phone page. Both restricted listeners refuse
            // everything else in middleware below, so neither can carry anyone to the dashboard surface.
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                // The one body limit, set where it is actually enforced: a request over this never reaches the
                // application, so nothing has to decide what to do with a body it cannot read. The setting was
                // declared in ServerOptions and read by nobody, which is the worst kind of security setting -
                // it looks like a limit and does nothing. A route that legitimately takes more (the phone's
                // own file upload) raises it for itself, by name, where the reason is visible.
                kestrel.Limits.MaxRequestBodySize = options.Server.MaxRequestBodyBytes;

                void Listen(IPAddress address, int port)
                {
                    kestrel.Listen(address, port, listen =>
                    {
                        if (certificate is not null) listen.UseHttps(certificate);
                    });
                }

                Listen(bindAddress, options.Server.Port);
                if (IPAddress.IsLoopback(bindAddress))
                    Listen(IPAddress.Loopback, options.Tunnel.OriginPort);

                // Plain http on purpose: a phone has no way to trust a certificate this machine signed for
                // an address that changes with DHCP, and a browser warning on every visit is not a path
                // anyone keeps using. The page seals its contents to the phone's own key, the session is
                // short-lived, and this listener only ever answers the phone page - but the connection is
                // not encrypted, so it is offered on the owner's own network and said plainly.
                //
                // The listener exists whether or not the page is on, so turning the page on does not need
                // the bridge restarted; while it is off every request on this port answers 404, exactly as
                // the page's own path does on the loopback listener.
                if (options.Mobile.LanEnabled && options.Mobile.LanPort > 0 && options.Mobile.LanPort != options.Server.Port)
                {
                    kestrel.Listen(IPAddress.Any, options.Mobile.LanPort, listen =>
                    {
                        // https, not http, and for a reason that has nothing to do with the tunnel: a browser
                        // only offers WebCrypto, service workers and a secure cookie on a secure origin, and
                        // a plain-http page on 192.168.x.y is not one. The phone page is built on all three,
                        // so the honest options were a certificate the phone has to be told to trust once, or
                        // a second page written for an origin without crypto. This is the one that keeps one
                        // code path and the sealed envelope intact.
                        if (certificate is not null) listen.UseHttps(certificate);
                    });
                }
            });
        }
        else
        {
            builder.WebHost.UseUrls(listenUrl);
        }

        // The doorbell: a phone that asked to be woken hears about a request that starts waiting. A poller,
        // so nothing inside the gate had to change to support it.
        builder.Services.AddHostedService<Bridge.Mcp.Omni.PushNotifier>();

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton(device);
        builder.Services.AddSingleton(runtime);
        builder.Services.AddSingleton(audit);

        builder.Services.AddSingleton<IShellEngine>(_ => new ShellEngine(options.Execution));
        builder.Services.AddSingleton<IFileSystemEngine>(_ => new FileSystemEngine(options.Execution));
        builder.Services.AddSingleton<IProcessEngine>(_ => new ProcessEngine(options.Execution));
        builder.Services.AddSingleton<ISystemEngine, SystemEngine>();
        builder.Services.AddSingleton<INetworkEngine>(sp => new NetworkEngine(options.Network, sp.GetRequiredService<ISystemEngine>()));
        builder.Services.AddSingleton(options.Execution);
        builder.Services.AddSingleton(options.Security);
        builder.Services.AddSingleton(options.Network);
        // Where a task's writes go, decided once for the installation: the core when it came up, this host when there is
        // no core at all. Registered always, because the store takes it in its constructor and a parameter the container
        // cannot resolve is a bridge that will not start.
        builder.Services.AddSingleton<Bridge.Core.Data.ITaskWrites>(new Bridge.Mcp.Core.CoreTasks(coreDoor));
        builder.Services.AddSingleton<TaskStore>();
        builder.Services.AddSingleton<TunnelState>();
        // No TunnelService and no TunnelSupervisor: the tunnel is the core's now - it holds the client, the kill-on-close
        // guard and the health watch. The host keeps TunnelState as the cached view the window and the phone page read,
        // and it is refreshed from the core's answer on every poll.
        // The OmniLink peer. A hosted service, so a sidecar that cannot start leaves the bridge running
        // and shows up as a state in the dashboard instead of an exception here.
        builder.Services.AddSingleton<OmniSidecarHost>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<OmniSidecarHost>());
        builder.Services.AddSingleton(new RateLimiter());
        builder.Services.AddSingleton(options.RateLimits);
        // One diagnosis shortly after start, so the dashboard's network panel is not blank.
        builder.Services.AddHostedService<NetworkDiagnosisService>();
        builder.Services.AddSingleton<IToolInvoker, ToolInvoker>();
        builder.Services.AddSingleton<TaskRunner>();
        builder.Services.AddSingleton<ToolAuthorizer>();
        // The browser's side: state the dashboard reads, and the pipe the native host answers on.
        builder.Services.AddSingleton<Bridge.Mcp.Browser.BrowserController>();
        builder.Services.AddSingleton<Bridge.Mcp.Browser.BrowserCommandChannel>();
        builder.Services.AddSingleton<Bridge.Mcp.Tools.IBrowserChannel>(sp =>
            new Bridge.Mcp.Browser.BrowserChannelAdapter(sp.GetRequiredService<Bridge.Mcp.Browser.BrowserCommandChannel>()));
        // One explicit switch for administrator operations, read on every call so a change takes effect
        // without a restart.
        builder.Services.AddSingleton<ElevationGate>();
        builder.Services.AddSingleton<ConfirmationGate>();
        builder.Services.AddSingleton<Bridge.Mcp.BridgeHost.ConnectionRecorder>();
        // What is running right now, by client, so a revocation stops that client and only that client.
        builder.Services.AddSingleton<Bridge.Mcp.Security.ClientCallRegistry>();
        // The core's OAuth door, one instance: every write to the OAuth tables goes through it when the core is running.
        builder.Services.AddSingleton(new Bridge.Mcp.Core.CoreOauth(coreDoor));
        builder.Services.AddSingleton(sp => new OAuthService(db, options.Security));

        configurePlatformEngines?.Invoke(builder.Services);

        // The resource classes return their tool twin's own output, so the tool has to be resolvable
        // from the container rather than only through the MCP tool dispatcher.
        builder.Services.AddTransient<BridgeTools>();

        builder.Services.AddSingleton(coreDoor);
        builder.Services.AddMcpServer()
            // Stateful sessions, deliberately. The SDK's default is stateless since the 2026-07-28
            // protocol revision, and in stateless mode the transport refuses to push anything the client
            // did not ask for - an InvalidOperationException rather than a dropped notification. A task
            // that finishes after its request ended is exactly that case, so tasks.start_async could
            // never notify anyone. This bridge is one process on one machine, so session affinity costs
            // nothing here, and a client that keeps its Mcp-Session-Id gets the GET stream that makes a
            // notification deliverable.
            .WithHttpTransport(transport =>
            {
                transport.Stateless = false;
                // The bound on session state, stated rather than inherited. Idle sessions are dropped
                // after 30 minutes without a request (the SDK default is 2 hours) and at most 64 are
                // tracked at once (the default is 10,000, which on a machine that stays up for days is
                // a bound in name only). A session that is dropped costs a client one re-initialize;
                // an unbounded dictionary costs the owner memory for as long as the machine is on.
                transport.IdleTimeout = TimeSpan.FromMinutes(30);
                transport.MaxIdleSessionCount = 64;
            })
            .WithToolsFromAssembly()
            .WithResourcesFromAssembly()
            .WithPromptsFromAssembly();

        var app = builder.Build();
        // The core goes when the host goes: a child that outlives its parent is a process the owner did not start and
        // cannot see, holding a port and a database open.
        app.Lifetime.ApplicationStopping.Register(coreProcess.Dispose);

        runtime.ListeningOn = listenUrl;
        runtime.McpEndpoint = listenUrl + options.Server.McpPath;
        runtime.ToolsTotal = CountRegisteredTools();
        runtime.ActiveProfile = PermissionSeeder.Seed(db, options.Security.DefaultProfile, LoadProfileOverride(db) ?? options.Security.DefaultProfile);

        logger.LogInformation("MCP endpoint {Endpoint} with {ToolCount} tools", runtime.McpEndpoint, runtime.ToolsTotal);
        logger.LogInformation("Admin API {Endpoint} (dashboard token in {TokenFile})",
            listenUrl + options.Server.AdminPath, Path.Combine(options.DataDirectory, "dashboard.token"));

        // Anything arriving on the tunnel-origin port is, by definition, reachable from the internet.
        // Five routes are mounted there: the MCP endpoint, the single-use pairing code (which only the
        // dashboard can issue, so a person on the machine is always in the loop), a bare health check,
        // the token endpoint - which on this port accepts the refresh_token grant only, so a client
        // that has paired can renew itself without the owner at the keyboard - and the setup document at
        // /install.md, which carries no secret, no machine identity and no tool count, so an agent that
        // has never seen this machine can read the whole setup before it has a token. The two
        // /.well-known documents are here because the 401 from /mcp advertises the resource-metadata URL:
        // a client told where to look and answered 404 there is a client that cannot renew itself, which
        // is the whole point of the refresh grant. Both documents are static, derived from the request's
        // own origin, and carry no secret. The
        // authorization-code exchange and the consent page stay loopback-only: the consent page has no
        // owner session behind it, and a consent page any POST can approve is not a gate. The admin API
        // answers 404 here.
        app.Use(async (context, next) =>
        {
            if (IPAddress.IsLoopback(context.Connection.LocalIpAddress ?? IPAddress.Loopback) &&
                context.Connection.LocalPort == options.Tunnel.OriginPort)
            {
                // The list lives in TunnelOriginAllowList, where a test can see it: a route added there
                // without a test update is a route nobody decided to publish.
                if (!Bridge.Mcp.Security.TunnelOriginAllowList.Allows(options, context.Request.Path))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
            }

            // The phone's door on the local network answers the phone page and nothing else, and only to
            // a client on this machine's own network. Both halves matter: the port is reachable from the
            // WiFi, so the route list is what keeps the admin API and the MCP endpoint off it, and the
            // subnet check is what keeps it off a network this machine happens to be joined to as a guest.
            if (context.Connection.LocalPort == options.Mobile.LanPort && options.Mobile.LanPort > 0)
            {
                if (!Bridge.Mcp.Security.LanNetwork.OnThisNetwork(
                        context.Connection.LocalIpAddress, context.Connection.RemoteIpAddress)
                    || !Bridge.Mcp.Security.LanNetwork.AllowsLanRoute(options, context.Request.Path))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
            }

            await next(context);
        });

        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments(options.Server.McpPath))
            {
                runtime.EnterMcpRequest();
                try
                {
                    var sessionId = context.Request.Headers["Mcp-Session-Id"].ToString();
                    // The session is counted here; who it belongs to is recorded once the bearer check has run, because
                    // at this point in the pipeline nobody knows which client this is yet.
                    if (!string.IsNullOrEmpty(sessionId))
                        runtime.RegisterSession(sessionId);
                    await next(context);
                }
                finally
                {
                    runtime.ExitMcpRequest();
                }
            }
            else
            {
                await next(context);
            }
        });

        var authorizer = app.Services.GetRequiredService<ToolAuthorizer>();
        var elevation = app.Services.GetRequiredService<ElevationGate>();
        var confirmation = app.Services.GetRequiredService<ConfirmationGate>();
        var oauth = app.Services.GetRequiredService<OAuthService>();
        // Rate limiting runs before authentication: a flood should never reach the token check.
        app.UseMiddleware<Bridge.Mcp.Security.RateLimitMiddleware>();
        app.Use(async (context, next) => await BearerAuth.InvokeAsync(context, next, options, oauth, audit, runtime));
        app.Use(async (context, next) => await ToolGuard.InvokeAsync(context, next, authorizer, audit, runtime, elevation, confirmation));

        // The browser pipe starts with the bridge and stops with it. It is the only surface the extension has,
        // and it exists whether or not a browser is open: the native host connects when Chrome starts one.
        var browser = app.Services.GetRequiredService<Bridge.Mcp.Browser.BrowserController>();
        var browserPipe = new Bridge.Mcp.Browser.BrowserHostServer(browser);
        browserPipe.Start();
        // The other direction: the bridge speaks first here, so a tool can open a tab without waiting for the
        // extension to poll. It is the same lifetime as the bridge, for the same reason.
        var browserCommands = app.Services.GetRequiredService<Bridge.Mcp.Browser.BrowserCommandChannel>();
        browserCommands.Start();
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            browserCommands.DisposeAsync().AsTask().GetAwaiter().GetResult();
            browserPipe.DisposeAsync().AsTask().GetAwaiter().GetResult();
        });

        // The core's exit is the moment the machine stops being reachable: the tunnel client is the core's child and dies
        // with it. Subscribed here, before anything serves, so a core that dies in the first second is covered too.
        coreProcess.Exited += code => app.Services.GetRequiredService<TunnelState>().MarkCoreGone(code);

        // Status only. This route answers on the tunnel origin too, and a machine name, a schema version
        // and a tool count are free reconnaissance for anyone who finds the address.
        app.MapGet("/health", () => Results.Json(new { status = "ok" }));

        // The one-prompt path: a public document that states this bridge's own origin and the exact
        // configuration for each client, so an agent that can fetch a URL can set itself up. Same
        // disclosure rule as /health - it says nothing about the machine beyond how to reach it.
        app.MapInstallDocument(options, app.Services.GetRequiredService<TunnelState>());

        // The read-only page a phone can open. Mapped whether it is on or off, and gated per request: an
        // off page answers 404 exactly like a path that was never mapped, but turning it on is a switch
        // rather than a restart. No token is minted at startup any more: a phone pairs with a one-time
        // code and gets its own session, so there is one source of truth for who may open this page and
        // one place that says when it stops.
        logger.LogInformation("Mobile page {Path} is {State}", Bridge.Mcp.Public.MobilePage.Path,
            options.Mobile.Enabled ? "on (pairing code only, one session per phone)" : "off");
        app.MapMobilePage(options, db, runtime, audit,
            app.Services.GetRequiredService<OmniSidecarHost>(),
            app.Services.GetRequiredService<TunnelState>(),
            app.Services.GetRequiredService<ConfirmationGate>(),
            app.Services.GetRequiredService<TaskRunner>(),
            app.Services.GetRequiredService<Bridge.Mcp.Browser.BrowserController>(),
            coreDoor);

        // Anything left Running by a previous process is reconciled before we accept traffic.
        var recovered = app.Services.GetRequiredService<TaskRunner>().RecoverOnStartup();
        if (recovered.Count > 0)
            logger.LogWarning("reconciled {Count} interrupted tasks at startup", recovered.Count);

        app.MapMcp(options.Server.McpPath);

        app.MapOAuth(options, db, audit, app.Services.GetService<Bridge.Mcp.Core.CoreOauth>());

        if (options.Server.EnableDashboardApi)
        {
            // Two shapes of one door: {tool, arguments} for a client that just wants to call something, and the
            // OpenAI function-calling pair for a client that reads definitions first. Same token, same dispatch,
            // same gate, same journal.
            app.MapToolCall(options);
            app.MapOpenAiTools(options);
        }
        var tokenRing = new AdminTokenRing(options.DataDirectory);
        // The tunnel's own state lives in the core now; this is the host's end of those routes, and the one place that
        // knows how to tell the core a rotated token.
        var coreAdmin = new Bridge.Mcp.Core.CoreAdmin(options, tokenRing);
        // Startup is allowed to block for this one call: it is a single request to a process this host just started, and a
        // core that does not take the token is a warning worth having before the first dashboard poll rather than after it.
        var tokenTaken = !coreAdmin.IsConfigured
                         || coreAdmin.PushAdminTokenAsync(tokenRing.Current).GetAwaiter().GetResult();
        if (!tokenTaken)
            logger.LogWarning("The core did not take the admin token; the tunnel routes will answer 401 until it is restarted.");
        if (coreDoor.IsConfigured) logger.LogInformation("Chat writes go through the Rust core at {Url}", options.Core.Url);
        app.MapBridgeAdmin(options, tokenRing, db, runtime, audit, coreDoor, coreAdmin);

        return new BridgeHostResult
        {
            Core = coreProcess,
            App = app,
            Options = options,
            Database = db,
            Runtime = runtime,
            Audit = audit,
            AdminToken = adminToken,
            Tokens = tokenRing,
            SchemaVersion = schemaVersion
        };
    }

    /// <summary>A profile chosen in the dashboard wins over the config file on every restart.</summary>
    private static string? LoadProfileOverride(BridgeDatabase db)
    {
        try
        {
            using var conn = db.Open();
            var value = Sql.ScalarString(conn, "SELECT value FROM settings WHERE key = 'permission.profile';");
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch { return null; }
    }

    private static string[] FilterArgs(string[] args)
        => args.Where(a => !a.StartsWith("--data=", StringComparison.OrdinalIgnoreCase)).ToArray();

    /// <summary>
    /// The token the dashboard uses on the local admin API, kept the way a credential is kept.
    ///
    /// It used to be a plain hex file: anything running as this user could read it and drive the whole admin
    /// API with it. It now goes through <see cref="SecretStore"/> - DPAPI bound to this Windows account, and
    /// AES-GCM under a 0600 key file where DPAPI does not exist - in the same path, so nothing else moves.
    ///
    /// A file written by an older build is plain text. That token is adopted and rewritten protected rather
    /// than replaced: the dashboard already holds it, and rotating it would look like a random logout.
    /// </summary>
    public static string EnsureAdminToken(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, "dashboard.token");

        // Windows: the file holds a DPAPI blob, and nothing on disk is the token itself.
        if (OperatingSystem.IsWindows())
        {
            var stored = SecretStore.Read(path);
            if (!string.IsNullOrWhiteSpace(stored) && stored.Trim().Length >= 32) return stored.Trim();

            var previous = ReadPlainToken(path);
            if (previous is not null)
            {
                SecretStore.Write(path, previous);
                return previous;
            }

            var fresh = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            SecretStore.Write(path, fresh);
            return fresh;
        }

        // Everywhere else the file stays a 0600 token, which is what the local tooling reads (the e2e script
        // takes it with cat). Protecting it there would need the tools to ask the product for it, and that is
        // a separate change with its own cost - not one to smuggle in behind a Windows-vault decision.
        if (File.Exists(path))
        {
            var existing = File.ReadAllText(path).Trim();
            if (existing.Length >= 32) return existing;
        }
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(path, token);
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        return token;
    }

    /// <summary>
    /// The journal's signing key: 32 bytes, made once, kept protected like any other secret.
    /// </summary>
    internal static byte[] AuditChainKey(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, "secrets", "audit.key");
        var stored = SecretStore.Read(path);
        if (!string.IsNullOrWhiteSpace(stored))
        {
            try { return Convert.FromHexString(stored.Trim()); } catch { /* fall through and make a new one */ }
        }
        var fresh = RandomNumberGenerator.GetBytes(32);
        SecretStore.Write(path, Convert.ToHexString(fresh));
        return fresh;
    }

    /// <summary>The token as an older build wrote it, or null when the file is absent, protected, or unusable.</summary>
    internal static string? ReadPlainToken(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path).Trim();
            // Hex, 32 bytes or more, and nothing else: a DPAPI blob or an AES payload is not valid UTF-8 text
            // of that shape, so this cannot mistake an encrypted file for a plain one.
            if (text.Length < 32 || text.Length % 2 != 0) return null;
            foreach (var c in text)
                if (!Uri.IsHexDigit(c)) return null;
            return text;
        }
        catch
        {
            return null;
        }
    }

    private static int CountRegisteredTools()
    {
        var attribute = typeof(McpServerToolAttribute);
        return typeof(BridgeHost).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods())
            .Count(method => method.GetCustomAttributes(attribute, inherit: false).Length > 0);
    }

    /// <summary>
    /// Writes the "who connected" row, once per session, at the point in the pipeline where the client is known.
    ///
    /// The connection row used to be written by the session middleware, before the bearer check, so its client column
    /// held the MCP session id - an identifier nobody can place, on the one card that is supposed to answer "who is
    /// talking to my machine". The row is written from the bearer check now, keyed by the session, and the session id
    /// travels in the detail.
    /// </summary>
    public sealed class ConnectionRecorder
    {
        private readonly BridgeDatabase _db;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _seen = new(StringComparer.Ordinal);

        public ConnectionRecorder(BridgeDatabase db) => _db = db;

        public void Record(string? sessionId, string? clientId, HttpContext context)
        {
            var key = string.IsNullOrWhiteSpace(sessionId) ? "" : sessionId!;
            if (key.Length > 0 && !_seen.TryAdd(key, 0)) return;
            try
            {
                var remote = context.Connection.RemoteIpAddress?.ToString();
                var agent = context.Request.Headers.UserAgent.ToString();
                using var conn = _db.Open();
                Sql.Exec(conn, """
                    INSERT INTO connection_event (ts, client_id, kind, remote_address, user_agent, outcome, detail)
                    VALUES ($ts, $client, 'mcp_session', $remote, $agent, 'accepted', $detail)
                    """,
                    ("$ts", DateTimeOffset.UtcNow.ToString("O")),
                    ("$client", clientId),
                    ("$remote", remote),
                    ("$agent", string.IsNullOrWhiteSpace(agent) ? null : agent),
                    ("$detail", key.Length == 0 ? "streamable http session" : "streamable http session " + key));
            }
            catch { /* connection logging must never break a request */ }
        }
    }

    private static void RecordConnection(BridgeDatabase db, string sessionId, HttpContext context)
    {
        try
        {
            var remote = context.Connection.RemoteIpAddress?.ToString();
            var agent = context.Request.Headers.UserAgent.ToString();
            using var conn = db.Open();
            Sql.Exec(conn, """
                INSERT INTO connection_event (ts, client_id, kind, remote_address, user_agent, outcome, detail)
                VALUES ($ts, $client, 'mcp_session', $remote, $agent, 'accepted', $detail)
                """,
                ("$ts", DateTimeOffset.UtcNow.ToString("O")),
                ("$client", sessionId),
                ("$remote", remote),
                ("$agent", string.IsNullOrWhiteSpace(agent) ? null : agent),
                ("$detail", "streamable http session"));
        }
        catch { /* connection logging must never break a request */ }
    }
}
