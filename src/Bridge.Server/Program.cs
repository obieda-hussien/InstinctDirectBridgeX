using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Domain;
using Bridge.Core.Logging;

var options = BridgeConfigLoader.Load();
BridgePaths.EnsureCreated(options.DataDirectory);
BridgeConfigLoader.WriteDefaultConfigIfMissing(options.DataDirectory);

using var loggerFactory = BridgeLogFactory.Create(options);
var logger = loggerFactory.CreateLogger("Bridge.Server");

using var db = new BridgeDatabase(BridgePaths.DatabasePath(options.DataDirectory));
var schemaVersion = db.Migrate(message => logger.LogInformation("{Migration}", message));
var device = DeviceIdentity.ResolveAndPersist(db, options);
logger.LogInformation("Device {Device}", device.Summary);
logger.LogInformation("Database schema v{Version} at {Path}", schemaVersion, db.DatabasePath);

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddProvider(new Bridge.Core.Logging.RollingFileLoggerProvider(
    BridgePaths.LogDirectory(options.DataDirectory), options.Logging.RetentionDays));
builder.Services.AddSingleton(options);
builder.Services.AddSingleton(db);
builder.Services.AddSingleton(device);

var app = builder.Build();
app.MapGet("/health", () => Results.Json(new { status = "ok", device = device.Name, schema = schemaVersion }));
app.Run();
