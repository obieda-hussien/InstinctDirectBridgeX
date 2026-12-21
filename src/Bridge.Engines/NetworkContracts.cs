using System.Net;
using System.Net.Sockets;

namespace Bridge.Engines;

public enum NetworkClassification
{
    Unknown,
    Offline,
    PrivateOnly,
    Cgnat,
    DoubleNat,
    PublicDirect
}

public sealed record NetworkClassificationResult(
    NetworkClassification Classification,
    string Summary,
    string Explanation,
    string Confidence);

public sealed record UpnpGatewayInfo(
    string Location,
    string FriendlyName,
    string ServiceType,
    string ControlUrl,
    string? ModelName,
    string? Manufacturer);

public sealed record UpnpMappingRequest(
    int ExternalPort,
    int InternalPort,
    string Protocol,
    string Description,
    int LeaseSeconds);

public sealed record UpnpMappingResult(
    bool Created,
    string ExternalIp,
    string InternalClient,
    int ExternalPort,
    int InternalPort,
    string Protocol,
    string? Error);

public sealed record FirewallStatus(string Platform, string State, string Detail);

public sealed record NetworkDiagnosticReport(
    string CheckedAt,
    IReadOnlyList<NetworkAdapterDto> Adapters,
    string? DefaultGateway,
    string? PublicIPv4,
    string? PublicIPv6,
    IReadOnlyList<string> LocalIPv4,
    bool HasGlobalIPv6,
    UpnpGatewayInfo? Gateway,
    string? GatewayWanIPv4,
    bool UpnpAvailable,
    bool MappedPort,
    int? MappedExternalPort,
    FirewallStatus Firewall,
    NetworkClassificationResult Classification,
    IReadOnlyList<string> ProbeNotes);

/// <summary>
/// Turns raw observations into the one answer that matters: can something on the internet reach
/// this machine? Pure logic, so it is unit-testable without a network.
/// </summary>
public static class NetworkClassifier
{
    public static NetworkClassificationResult Classify(
        bool hasDefaultGateway,
        string? publicIPv4,
        string? gatewayWanIPv4,
        bool hasGlobalIPv6,
        IReadOnlyList<string> probeNotes)
    {
        var notes = probeNotes.Count == 0 ? "" : " Probes: " + string.Join("; ", probeNotes);

        if (!hasDefaultGateway && publicIPv4 is null)
            return new NetworkClassificationResult(NetworkClassification.Offline, "offline",
                "No default gateway and no public address could be reached." + notes, "high");

        if (publicIPv4 is null)
            return new NetworkClassificationResult(NetworkClassification.PrivateOnly, "private network only",
                "A gateway exists but no public IPv4 probe succeeded, so the outside address is unknown." + notes, "low");

        if (!IPAddress.TryParse(publicIPv4, out var publicAddress))
            return new NetworkClassificationResult(NetworkClassification.Unknown, "unknown",
                "The probe returned something that is not an IP address: " + publicIPv4, "low");

        if (IsCgnat(publicAddress))
            return new NetworkClassificationResult(NetworkClassification.Cgnat, "carrier-grade NAT",
                "The public address " + publicIPv4 + " is inside 100.64.0.0/10, which carriers use for shared address space. " +
                "Inbound connections cannot reach this machine without the carrier opening a port." + notes, "high");

        if (IsPrivate(publicAddress))
            return new NetworkClassificationResult(NetworkClassification.PrivateOnly, "private address only",
                "The probe reported a private address (" + publicIPv4 + "), which means the probe was answered locally or the egress is behind a captive proxy." + notes, "medium");

        if (!string.IsNullOrWhiteSpace(gatewayWanIPv4) && IPAddress.TryParse(gatewayWanIPv4, out var wanAddress))
        {
            if (IsPrivate(wanAddress) || IsCgnat(wanAddress))
                return new NetworkClassificationResult(NetworkClassification.DoubleNat, "double NAT",
                    "The router's own WAN address (" + gatewayWanIPv4 + ") is private or shared, while the internet sees " +
                    publicIPv4 + ". Two layers of NAT are in play, so a port must be forwarded on both." + notes, "high");

            if (wanAddress.Equals(publicAddress))
                return new NetworkClassificationResult(NetworkClassification.PublicDirect, "public address on the router",
                    "The router holds the public address " + publicIPv4 + " directly. One port forward is enough." + notes, "high");

            return new NetworkClassificationResult(NetworkClassification.DoubleNat, "layered NAT",
                "The router reports WAN address " + gatewayWanIPv4 + " but the internet sees " + publicIPv4 +
                ", so at least one extra NAT layer sits between this machine and the internet." + notes, "medium");
        }

        var ipv6Note = hasGlobalIPv6 ? " A global IPv6 address exists, which may allow direct inbound access even behind IPv4 NAT." : "";
        return new NetworkClassificationResult(NetworkClassification.Unknown, "single NAT or unknown",
            "The internet sees " + publicIPv4 + " but the router did not answer UPnP, so its WAN address could not be read. " +
            "Single NAT is likely." + ipv6Note + notes, "low");
    }

    public static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return address.IsIPv6LinkLocal;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10
               || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
               || (bytes[0] == 192 && bytes[1] == 168)
               || bytes[0] == 127
               || (bytes[0] == 169 && bytes[1] == 254);
    }

    public static bool IsCgnat(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127;
    }

    public static bool IsGlobalIPv6(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        return !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal && !IPAddress.IsLoopback(address)
               && !address.ToString().StartsWith("fd", StringComparison.OrdinalIgnoreCase)
               && !address.ToString().StartsWith("fc", StringComparison.OrdinalIgnoreCase);
    }
}
