using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Domain;
using Bridge.Core.Logging;
using Bridge.Core.Security;
using Bridge.Engines;
using Bridge.Mcp.Admin;
using Bridge.Mcp.Runtime;
using Bridge.Mcp.Security;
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
        var runtime = new BridgeRuntime(options, device, schemaVersion);

        logger.LogInformation("Device {Device}", device.Summary);
        logger.LogInformation("Database schema v{Schema} at {Path}", schemaVersion, db.DatabasePath);

        var builder = WebApplication.CreateBuilder(FilterArgs(args));
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });
        builder.Logging.AddProvider(new RollingFileLoggerProvider(BridgePaths.LogDirectory(options.DataDirectory), options.Logging.RetentionDays));

        var scheme = options.Server.RequireHttps ? "https" : "http";
        var bind = string.IsNullOrWhiteSpace(options.Server.BindAddress) ? "127.0.0.1" : options.Server.BindAddress;
        var listenUrl = $"{scheme}://{bind}:{options.Server.Port}";
        builder.WebHost.UseUrls(listenUrl);

        if (options.Server.RequireHttps)
        {
            var certificate = CertificateStore.Ensure(BridgePaths.CertificateDirectory(options.DataDirectory));
            builder.WebHost.ConfigureKestrel(kestrel =>
                kestrel.ConfigureHttpsDefaults(https => https.ServerCertificate = certificate));
            logger.LogInformation("TLS certificate thumbprint {Thumbprint}", certificate.Thumbprint);
        }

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
        builder.Services.AddSingleton<TaskStore>();
        // One diagnosis shortly after start, so the dashboard's network panel is not blank.
        builder.Services.AddHostedService<NetworkDiagnosisService>();
        builder.Services.AddSingleton<IToolInvoker, ToolInvoker>();
        builder.Services.AddSingleton<TaskRunner>();
        builder.Services.AddSingleton<ToolAuthorizer>();
        builder.Services.AddSingleton(sp => new OAuthService(db, options.Security));

        configurePlatformEngines?.Invoke(builder.Services);

        builder.Services.AddMcpServer()
            .WithHttpTransport()
            .WithToolsFromAssembly();

        var app = builder.Build();

        var adminToken = EnsureAdminToken(options.DataDirectory);
        runtime.ListeningOn = listenUrl;
        runtime.McpEndpoint = listenUrl + options.Server.McpPath;
        runtime.ToolsTotal = CountRegisteredTools();
        runtime.ActiveProfile = PermissionSeeder.Seed(db, options.Security.DefaultProfile, LoadProfileOverride(db) ?? options.Security.DefaultProfile);

        logger.LogInformation("MCP endpoint {Endpoint} with {ToolCount} tools", runtime.McpEndpoint, runtime.ToolsTotal);
        logger.LogInformation("Admin API {Endpoint} (dashboard token in {TokenFile})",
            listenUrl + options.Server.AdminPath, Path.Combine(options.DataDirectory, "dashboard.token"));

        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments(options.Server.McpPath))
            {
                runtime.EnterMcpRequest();
                try
                {
                    var sessionId = context.Request.Headers["Mcp-Session-Id"].ToString();
                    if (!string.IsNullOrEmpty(sessionId) && runtime.RegisterSession(sessionId))
                        RecordConnection(db, sessionId, context);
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
        var oauth = app.Services.GetRequiredService<OAuthService>();
        app.Use(async (context, next) => await BearerAuth.InvokeAsync(context, next, options, oauth, audit, runtime));
        app.Use(async (context, next) => await ToolGuard.InvokeAsync(context, next, authorizer, audit, runtime));

        app.MapGet("/health", () => Results.Json(new
        {
            status = "ok",
            device = device.Name,
            schema = schemaVersion,
            tools = runtime.ToolsTotal
        }));

        // Anything left Running by a previous process is reconciled before we accept traffic.
        var recovered = app.Services.GetRequiredService<TaskRunner>().RecoverOnStartup();
        if (recovered.Count > 0)
            logger.LogWarning("reconciled {Count} interrupted tasks at startup", recovered.Count);

        app.MapMcp(options.Server.McpPath);

        app.MapOAuth(options, db, audit);

        if (options.Server.EnableDashboardApi)
            app.MapBridgeAdmin(options, adminToken, db, runtime, audit);

        return new BridgeHostResult
        {
            App = app,
            Options = options,
            Database = db,
            Runtime = runtime,
            Audit = audit,
            AdminToken = adminToken,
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

    private static string EnsureAdminToken(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, "dashboard.token");
        if (File.Exists(path))
        {
            var existing = File.ReadAllText(path).Trim();
            if (existing.Length >= 32) return existing;
        }
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(path, token);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }
        return token;
    }

    private static int CountRegisteredTools()
    {
        var attribute = typeof(McpServerToolAttribute);
        return typeof(BridgeHost).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods())
            .Count(method => method.GetCustomAttributes(attribute, inherit: false).Length > 0);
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
