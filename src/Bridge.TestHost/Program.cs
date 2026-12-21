using Bridge.Core.Configuration;

var dataDirectory = args.FirstOrDefault(a => a.StartsWith("--data="))?.Substring("--data=".Length)
                    ?? Path.Combine(Path.GetTempPath(), "bridge-testhost-" + Guid.NewGuid().ToString("N")[..8]);
BridgePaths.EnsureCreated(dataDirectory);
var options = BridgeConfigLoader.Load(dataDirectory);

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(options);
var app = builder.Build();
app.MapGet("/health", () => Results.Json(new { status = "ok", data = dataDirectory }));
app.Run();
