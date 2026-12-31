using System.ComponentModel;
using System.Text.Json;
using Bridge.Core.Data;
using Bridge.Core.Logging;
using Bridge.Engines;
using Bridge.Mcp.Runtime;
using ModelContextProtocol.Server;

namespace Bridge.Mcp.Tools;

[McpServerToolType]
public sealed class NetworkTools
{
    private readonly INetworkEngine _network;
    private readonly BridgeDatabase _db;
    private readonly AuditJournal _audit;
    private readonly BridgeRuntime _runtime;

    public NetworkTools(INetworkEngine network, BridgeDatabase db, AuditJournal audit, BridgeRuntime runtime)
    {
        _network = network;
        _db = db;
        _audit = audit;
        _runtime = runtime;
    }

    [McpServerTool(Name = "network.diagnose"), Description("Full network diagnosis: adapters, default gateway, public IPv4/IPv6, UPnP gateway and its WAN address, firewall state, and a CGNAT/double-NAT classification with an explanation.")]
    public async Task<string> Diagnose(CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var report = await _network.RunDiagnosticsAsync(cancellationToken);
        Persist(report);
        return report;
    });

    [McpServerTool(Name = "network.public_ip"), Description("The public IPv4 address as seen from outside, probed over HTTPS.")]
    public async Task<string> PublicIp(CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var ip = await _network.ProbePublicIPv4Async(cancellationToken);
        return new { public_ipv4 = ip, reachable = ip is not null };
    });

    [McpServerTool(Name = "network.gateway"), Description("Discovers the UPnP internet gateway on the local network and reports its friendly name and control endpoint.")]
    public async Task<string> Gateway(CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var gateway = await _network.DiscoverGatewayAsync(cancellationToken);
        if (gateway is null) return new { upnp_available = false, detail = "no UPnP gateway answered the SSDP search" };
        var wan = await _network.GetGatewayExternalIpAsync(gateway, cancellationToken);
        return new { upnp_available = true, gateway, wan_ipv4 = wan };
    });

    [McpServerTool(Name = "network.port_map_add"), Description("Creates a UPnP port mapping on the router so an external port reaches this machine. Disabled unless AllowUpnpMapping is set in the bridge config; every mapping is audited.")]
    public async Task<string> PortMapAdd(
        [Description("External port on the router")] int external_port,
        [Description("Internal port on this machine")] int internal_port,
        [Description("tcp or udp")] string protocol = "tcp",
        [Description("Label shown in the router's mapping table")] string description = Bridge.Core.Runtime.BridgeIdentity.DisplayName,
        [Description("Lease in seconds; 0 means permanent")] int lease_seconds = 3600,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        if (!_runtime.Options.Network.AllowUpnpMapping)
            throw new BridgeToolException("network.upnp_disabled",
                "port mapping is disabled in the bridge config; set Network.AllowUpnpMapping to true on the machine first");

        var gateway = await _network.DiscoverGatewayAsync(cancellationToken);
        if (gateway is null) throw new BridgeToolException("network.no_gateway", "no UPnP gateway answered the SSDP search");

        var result = await _network.AddPortMappingAsync(gateway,
            new UpnpMappingRequest(external_port, internal_port, protocol, description, lease_seconds), cancellationToken);

        _audit.Record("mcp-client", "port_mapping", result.Created ? "accepted" : "denied",
            target: external_port + "/" + protocol, detail: result.Error ?? ("mapped to " + result.InternalClient + ":" + internal_port));
        return result;
    });

    [McpServerTool(Name = "network.port_map_remove"), Description("Removes a UPnP port mapping from the router.")]
    public async Task<string> PortMapRemove(
        [Description("External port to remove")] int external_port,
        [Description("tcp or udp")] string protocol = "tcp",
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        if (!_runtime.Options.Network.AllowUpnpMapping)
            throw new BridgeToolException("network.upnp_disabled",
                "port mapping is disabled in the bridge config; set Network.AllowUpnpMapping to true on the machine first");

        var gateway = await _network.DiscoverGatewayAsync(cancellationToken);
        if (gateway is null) throw new BridgeToolException("network.no_gateway", "no UPnP gateway answered the SSDP search");

        var removed = await _network.DeletePortMappingAsync(gateway, external_port, protocol, cancellationToken);
        _audit.Record("mcp-client", "port_mapping_removed", removed ? "accepted" : "failed",
            target: external_port + "/" + protocol, detail: removed ? "deleted" : "the router refused or had no such mapping");
        return new { removed, external_port, protocol };
    });

    [McpServerTool(Name = "network.firewall"), Description("Windows Defender Firewall state per profile. Reports clearly on other platforms instead of guessing.")]
    public async Task<string> Firewall(CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
        await _network.GetFirewallStatusAsync(cancellationToken));

    private void Persist(NetworkDiagnosticReport report)
    {
        try
        {
            using var conn = _db.Open();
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
        catch { /* the diagnosis itself succeeded; persistence is best effort */ }
    }
}
