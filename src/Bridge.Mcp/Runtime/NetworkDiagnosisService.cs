using System.Text.Json;
using Bridge.Core.Data;
using Bridge.Core.Domain;
using Bridge.Engines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bridge.Mcp.Runtime;

/// <summary>
/// Runs one network diagnosis shortly after the host starts, so the dashboard's network section has
/// real values the first time a person looks at it. Before this, the section stayed empty until
/// somebody happened to call network.diagnose by hand, which reads like a broken panel.
/// </summary>
public sealed class NetworkDiagnosisService : BackgroundService
{
    private readonly IServiceProvider _services;
    private readonly ILogger<NetworkDiagnosisService> _logger;

    public NetworkDiagnosisService(IServiceProvider services, ILogger<NetworkDiagnosisService> logger)
    {
        _services = services;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Let the host finish starting: the first seconds belong to the listener, not to probes.
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            var network = _services.GetRequiredService<INetworkEngine>();
            var database = _services.GetRequiredService<BridgeDatabase>();
            var report = await network.RunDiagnosticsAsync(stoppingToken);
            Persist(database, report);
            _logger.LogInformation("network diagnosis at startup: {Classification}", report.Classification.Classification);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            _logger.LogWarning("the startup network diagnosis failed: {Message}", error.Message);
        }
    }

    private static void Persist(BridgeDatabase database, NetworkDiagnosticReport report)
    {
        try
        {
            using var conn = database.Open();
            Sql.Exec(conn, """
                INSERT INTO network_diagnostic (ts, summary, classification, details_json)
                VALUES ($ts, $summary, $class, $details)
                """,
                ("$ts", report.CheckedAt),
                ("$summary", report.Classification.Summary),
                ("$class", report.Classification.Classification.ToString()),
                ("$details", JsonSerializer.Serialize(new
                {
                    publicIpv4 = report.PublicIPv4,
                    publicIpv6 = report.PublicIPv6,
                    gateway = report.DefaultGateway,
                    gatewayWan = report.GatewayWanIPv4,
                    adapterSummary = report.Adapters.Count + " adapters, " + report.LocalIPv4.Count + " IPv4 addresses",
                    upnpAvailable = report.UpnpAvailable,
                    mappedPort = report.MappedPort,
                    explanation = report.Classification.Explanation,
                    confidence = report.Classification.Confidence
                })));
        }
        catch { /* persistence is best effort; the diagnosis itself still happened */ }
    }
}
