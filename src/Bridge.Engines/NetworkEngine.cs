using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using Bridge.Core.Configuration;

namespace Bridge.Engines;

public interface INetworkEngine
{
    Task<NetworkDiagnosticReport> RunDiagnosticsAsync(CancellationToken ct);
    Task<UpnpGatewayInfo?> DiscoverGatewayAsync(CancellationToken ct);
    Task<string?> GetGatewayExternalIpAsync(UpnpGatewayInfo gateway, CancellationToken ct);
    Task<UpnpMappingResult> AddPortMappingAsync(UpnpGatewayInfo gateway, UpnpMappingRequest request, CancellationToken ct);
    Task<bool> DeletePortMappingAsync(UpnpGatewayInfo gateway, int externalPort, string protocol, CancellationToken ct);
    Task<FirewallStatus> GetFirewallStatusAsync(CancellationToken ct);
    Task<string?> ProbePublicIPv4Async(CancellationToken ct);
}

/// <summary>
/// Answers "can the internet reach this machine, and if not why". Reads adapters and the default
/// gateway, probes for the outside address, asks the router over UPnP IGD what it thinks its WAN
/// address is, can create or remove a port mapping, and reports the firewall state.
/// </summary>
public sealed class NetworkEngine : INetworkEngine
{
    private static readonly IPAddress SsdpMulticast = IPAddress.Parse("239.255.255.250");
    private const int SsdpPort = 1900;

    private readonly NetworkOptions _options;
    private readonly ISystemEngine _system;

    public NetworkEngine(NetworkOptions options, ISystemEngine system)
    {
        _options = options;
        _system = system;
    }

    public async Task<NetworkDiagnosticReport> RunDiagnosticsAsync(CancellationToken ct)
    {
        var notes = new List<string>();
        var adapters = _system.GetNetworkAdapters();
        var activeAdapters = adapters
            .Where(a => a.Status.Equals("Up", StringComparison.OrdinalIgnoreCase) ||
                        a.UnicastAddresses.Any(ip => IPAddress.TryParse(ip, out var parsed) && !IPAddress.IsLoopback(parsed)))
            .ToList();

        var gateway = activeAdapters.SelectMany(a => a.Gateways)
            .Where(g => IPAddress.TryParse(g, out _))
            .Select(g => IPAddress.Parse(g))
            .FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork)?.ToString();

        var localIPv4 = activeAdapters.SelectMany(a => a.UnicastAddresses)
            .Where(ip => IPAddress.TryParse(ip, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
            .Distinct().ToList();

        var hasGlobalIPv6 = activeAdapters.SelectMany(a => a.UnicastAddresses)
            .Any(ip => IPAddress.TryParse(ip, out var parsed) && NetworkClassifier.IsGlobalIPv6(parsed));

        var publicIPv4 = await ProbePublicIPv4Async(ct).ConfigureAwait(false);
        if (publicIPv4 is null) notes.Add("IPv4 probe failed on every configured endpoint");

        string? publicIPv6 = null;
        if (hasGlobalIPv6)
        {
            publicIPv6 = await ProbeUrlAsync("https://api6.ipify.org", ct).ConfigureAwait(false);
            if (publicIPv6 is null) notes.Add("global IPv6 present but the IPv6 probe failed");
        }

        UpnpGatewayInfo? upnpGateway = null;
        string? gatewayWan = null;
        try
        {
            upnpGateway = await DiscoverGatewayAsync(ct).ConfigureAwait(false);
            if (upnpGateway is not null)
            {
                gatewayWan = await GetGatewayExternalIpAsync(upnpGateway, ct).ConfigureAwait(false);
                if (gatewayWan is null) notes.Add("the router answered UPnP but did not report a WAN address");
            }
            else notes.Add("no UPnP gateway answered the SSDP search");
        }
        catch (Exception ex)
        {
            notes.Add("UPnP probe failed: " + ex.GetType().Name);
        }

        var firewall = await GetFirewallStatusAsync(ct).ConfigureAwait(false);
        var classification = NetworkClassifier.Classify(gateway is not null, publicIPv4, gatewayWan, hasGlobalIPv6, notes);

        return new NetworkDiagnosticReport(
            CheckedAt: DateTimeOffset.UtcNow.ToString("O"),
            Adapters: adapters,
            DefaultGateway: gateway,
            PublicIPv4: publicIPv4,
            PublicIPv6: publicIPv6,
            LocalIPv4: localIPv4,
            HasGlobalIPv6: hasGlobalIPv6,
            Gateway: upnpGateway,
            GatewayWanIPv4: gatewayWan,
            UpnpAvailable: upnpGateway is not null,
            MappedPort: false,
            MappedExternalPort: null,
            Firewall: firewall,
            Classification: classification,
            ProbeNotes: notes);
    }

    public async Task<string?> ProbePublicIPv4Async(CancellationToken ct)
    {
        foreach (var url in _options.ReachabilityProbes)
        {
            var value = await ProbeUrlAsync(url, ct).ConfigureAwait(false);
            if (value is not null && IPAddress.TryParse(value, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
                return parsed.ToString();
        }
        return null;
    }

    private async Task<string?> ProbeUrlAsync(string url, CancellationToken ct)
    {
        try
        {
            using var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(_options.DiagnosticsTimeoutSeconds) };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(_options.DiagnosticsTimeoutSeconds) };
            var text = (await client.GetStringAsync(url, ct).ConfigureAwait(false)).Trim();
            var firstLine = text.Split('\n', '\r')[0].Trim();
            return firstLine.Length <= 64 ? firstLine : firstLine[..64];
        }
        catch
        {
            return null;
        }
    }

    public async Task<UpnpGatewayInfo?> DiscoverGatewayAsync(CancellationToken ct)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

        var request = string.Join("\r\n",
            "M-SEARCH * HTTP/1.1",
            "HOST: 239.255.255.250:1900",
            "MAN: \"ssdp:discover\"",
            "MX: 2",
            "ST: urn:schemas-upnp-org:device:InternetGatewayDevice:1",
            "", "");
        var payload = Encoding.ASCII.GetBytes(request);
        await udp.SendAsync(payload, new IPEndPoint(SsdpMulticast, SsdpPort), ct).ConfigureAwait(false);

        // SSDP answers arrive in milliseconds; waiting the full HTTP timeout here would make every
        // diagnosis feel slow, so the discovery window is capped separately.
        var deadline = DateTime.UtcNow.AddSeconds(Math.Clamp(Math.Min(_options.DiagnosticsTimeoutSeconds, 3), 1, 3));
        var locations = new List<string>();

        while (DateTime.UtcNow < deadline && locations.Count < 4)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(800));
            try
            {
                var response = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                var text = Encoding.ASCII.GetString(response.Buffer);
                foreach (var line in text.Split("\r\n"))
                {
                    if (!line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase)) continue;
                    var location = line["LOCATION:".Length..].Trim();
                    if (!locations.Contains(location)) locations.Add(location);
                }
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested) throw;
            }
        }

        foreach (var location in locations)
        {
            var gateway = await ReadDescriptionAsync(location, ct).ConfigureAwait(false);
            if (gateway is not null) return gateway;
        }
        return null;
    }

    private async Task<UpnpGatewayInfo?> ReadDescriptionAsync(string location, CancellationToken ct)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(_options.DiagnosticsTimeoutSeconds) };
            var xml = await client.GetStringAsync(location, ct).ConfigureAwait(false);
            var document = XDocument.Parse(xml);
            XNamespace ns = document.Root?.Name.Namespace ?? XNamespace.None;

            var device = document.Descendants(ns + "device").FirstOrDefault();
            var friendly = device?.Element(ns + "friendlyName")?.Value ?? "UPnP gateway";
            var model = device?.Element(ns + "modelName")?.Value;
            var manufacturer = device?.Element(ns + "manufacturer")?.Value;

            var service = document.Descendants(ns + "service").FirstOrDefault(s =>
                (s.Element(ns + "serviceType")?.Value ?? "").Contains("WANIPConnection", StringComparison.OrdinalIgnoreCase) ||
                (s.Element(ns + "serviceType")?.Value ?? "").Contains("WANPPPConnection", StringComparison.OrdinalIgnoreCase));

            if (service is null) return null;
            var serviceType = service.Element(ns + "serviceType")?.Value ?? "";
            var controlPath = service.Element(ns + "controlURL")?.Value ?? "";
            if (string.IsNullOrWhiteSpace(controlPath)) return null;

            var baseUri = new Uri(location);
            var controlUri = new Uri(baseUri, controlPath).ToString();
            return new UpnpGatewayInfo(location, friendly, serviceType, controlUri, model, manufacturer);
        }
        catch
        {
            return null;
        }
    }

    public async Task<string?> GetGatewayExternalIpAsync(UpnpGatewayInfo gateway, CancellationToken ct)
    {
        var body = "<u:GetExternalIPAddress xmlns:u=\"" + gateway.ServiceType + "\" />";
        var response = await SoapAsync(gateway, "GetExternalIPAddress", body, ct).ConfigureAwait(false);
        if (response is null) return null;
        var document = XDocument.Parse(response);
        return document.Descendants().FirstOrDefault(e => e.Name.LocalName == "NewExternalIPAddress")?.Value;
    }

    public async Task<UpnpMappingResult> AddPortMappingAsync(UpnpGatewayInfo gateway, UpnpMappingRequest request, CancellationToken ct)
    {
        var internalClient = _system.GetNetworkAdapters()
            .SelectMany(a => a.UnicastAddresses)
            .Select(ip => IPAddress.TryParse(ip, out var parsed) ? parsed : null)
            .Where(ip => ip is not null && ip.AddressFamily == AddressFamily.InterNetwork && NetworkClassifier.IsPrivate(ip))
            .Select(ip => ip!.ToString())
            .FirstOrDefault() ?? "";

        if (string.IsNullOrWhiteSpace(internalClient))
            return new UpnpMappingResult(false, "", "", request.ExternalPort, request.InternalPort, request.Protocol,
                "no private IPv4 address on this machine to map to");

        var body = "<u:AddPortMapping xmlns:u=\"" + gateway.ServiceType + "\">" +
                   "<NewRemoteHost></NewRemoteHost>" +
                   "<NewExternalPort>" + request.ExternalPort + "</NewExternalPort>" +
                   "<NewProtocol>" + request.Protocol.ToUpperInvariant() + "</NewProtocol>" +
                   "<NewInternalPort>" + request.InternalPort + "</NewInternalPort>" +
                   "<NewInternalClient>" + internalClient + "</NewInternalClient>" +
                   "<NewEnabled>1</NewEnabled>" +
                   "<NewPortMappingDescription>" + SecuritySafe(request.Description) + "</NewPortMappingDescription>" +
                   "<NewLeaseDuration>" + request.LeaseSeconds + "</NewLeaseDuration>" +
                   "</u:AddPortMapping>";

        var response = await SoapAsync(gateway, "AddPortMapping", body, ct).ConfigureAwait(false);
        var external = await GetGatewayExternalIpAsync(gateway, ct).ConfigureAwait(false) ?? "";

        return response is null
            ? new UpnpMappingResult(false, external, internalClient, request.ExternalPort, request.InternalPort, request.Protocol,
                "the router refused AddPortMapping (UPnP may be disabled or the port may already be mapped)")
            : new UpnpMappingResult(true, external, internalClient, request.ExternalPort, request.InternalPort, request.Protocol, null);
    }

    public async Task<bool> DeletePortMappingAsync(UpnpGatewayInfo gateway, int externalPort, string protocol, CancellationToken ct)
    {
        var body = "<u:DeletePortMapping xmlns:u=\"" + gateway.ServiceType + "\">" +
                   "<NewRemoteHost></NewRemoteHost>" +
                   "<NewExternalPort>" + externalPort + "</NewExternalPort>" +
                   "<NewProtocol>" + protocol.ToUpperInvariant() + "</NewProtocol>" +
                   "</u:DeletePortMapping>";
        var response = await SoapAsync(gateway, "DeletePortMapping", body, ct).ConfigureAwait(false);
        return response is not null;
    }

    private static string SecuritySafe(string value)
        => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private async Task<string?> SoapAsync(UpnpGatewayInfo gateway, string action, string bodyXml, CancellationToken ct)
    {
        var envelope = "<?xml version=\"1.0\"?>" +
                       "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
                       "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                       "<s:Body>" + bodyXml + "</s:Body></s:Envelope>";

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(_options.DiagnosticsTimeoutSeconds) };
            using var content = new StringContent(envelope, Encoding.UTF8, "text/xml");
            content.Headers.Add("SOAPAction", "\"" + gateway.ServiceType + "#" + action + "\"");
            using var response = await client.PostAsync(gateway.ControlUrl, content, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? text : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<FirewallStatus> GetFirewallStatusAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return new FirewallStatus("non-windows", "not checked", "The bridge only inspects Windows Defender Firewall profiles.");

        try
        {
            var psi = new ProcessStartInfo("netsh", "advfirewall show allprofiles state")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process is null) return new FirewallStatus("windows", "unknown", "netsh did not start");

            var output = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);

            var states = output.Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.StartsWith("State", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var summary = states.Count > 0 ? string.Join(" | ", states) : output.Trim();
            var anyOn = output.Contains("ON", StringComparison.OrdinalIgnoreCase);
            return new FirewallStatus("windows", anyOn ? "some profiles on" : "off", summary.Length > 600 ? summary[..600] : summary);
        }
        catch (Exception ex)
        {
            return new FirewallStatus("windows", "unknown", ex.Message);
        }
    }
}
