using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Bridge.Core.Configuration;
using Microsoft.AspNetCore.Http;

namespace Bridge.Mcp.Security;

/// <summary>
/// The address a phone on the same WiFi opens, and the gate that keeps it to that network.
///
/// The tunnel is not the only way to reach this machine and it should not be the default one: a phone on
/// the owner's own network can talk to the laptop directly, with no public address, no third party in the
/// path and nothing that can rewrite a subresource. That path needs two facts - which address the phone
/// should open, and how to tell a phone on this network from anything else that reaches the port - and
/// both live here, where a test can read them.
/// </summary>
public static class LanNetwork
{
    /// <summary>
    /// The address to put in front of a phone, or null when this machine has none.
    ///
    /// Private ranges only, and a real interface with a gateway first: an adapter that is up but has no
    /// route anywhere (a Hyper-V switch, a disconnected VPN) has an address that no phone can reach, and
    /// showing it would send the owner to a page that never answers.
    /// </summary>
    public static IPAddress? Address()
    {
        IPAddress? fallback = null;
        foreach (var candidate in Candidates())
        {
            if (candidate.HasGateway) return candidate.Address;
            fallback ??= candidate.Address;
        }
        return fallback;
    }

    /// <summary>Every private IPv4 this machine holds, the one with a default route first.</summary>
    public static IReadOnlyList<(IPAddress Address, bool HasGateway)> Candidates()
    {
        var found = new List<(IPAddress Address, bool HasGateway)>();
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up) continue;
                if (adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var properties = adapter.GetIPProperties();
                var hasGateway = properties.GatewayAddresses.Any(g =>
                    g.Address is not null && !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.None));

                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (!IsPrivate(unicast.Address)) continue;
                    found.Add((unicast.Address, hasGateway));
                }
            }
        }
        catch (NetworkInformationException)
        {
            // A machine that will not answer this question has no LAN path to offer, which is a state the
            // dashboard can say out loud rather than a reason to fail.
        }
        return found.OrderByDescending(c => c.HasGateway).ToList();
    }

    /// <summary>
    /// The address to open on the phone: the LAN address and the port the phone page listens on there.
    /// </summary>
    public static string? Url(BridgeOptions options)
    {
        var address = Address();
        if (address is null) return null;
        // The scheme follows the certificate: a phone needs a secure origin for the page's own crypto, and a
        // bridge with no certificate (RequireHttps off) can only offer http.
        var scheme = options.Server.RequireHttps ? "https" : "http";
        return scheme + "://" + address + ":" + options.Mobile.LanPort;
    }

    /// <summary>The same address, at the page itself.</summary>
    public static string? PageUrl(BridgeOptions options) => Url(options) is { } url ? url + "/m" : null;

    /// <summary>
    /// The routes the local-network port answers: the phone page, and the bare root so the address a person
    /// is given opens something instead of a 404. Everything else - the admin API, the MCP endpoint, the
    /// pairing endpoints a client uses, the setup document - is not on this port at all.
    /// </summary>
    public static bool AllowsLanRoute(BridgeOptions options, PathString path)
    {
        var value = path.Value ?? "";
        if (value is "" or "/") return true;
        // The setup document: an agent on this network reads it and configures itself against this address,
        // which is the whole point of serving it here as well as on the tunnel. It carries no secret.
        if (path.StartsWithSegments(Bridge.Mcp.Public.InstallDocument.Path, StringComparison.OrdinalIgnoreCase)) return true;
        // Segment-aware on purpose: a plain string prefix would let "/mcp" through, and the MCP endpoint is
        // the last thing that should answer on a port the WiFi can reach.
        return path.StartsWithSegments(Bridge.Mcp.Public.MobilePage.Path, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>RFC1918 plus the CGNAT range Tailscale and some ISPs use: never a public address.</summary>
    public static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] switch
        {
            10 => true,
            172 => bytes[1] >= 16 && bytes[1] <= 31,
            192 => bytes[1] == 168,
            100 => bytes[1] >= 64 && bytes[1] <= 127,
            _ => false
        };
    }

    /// <summary>
    /// Whether a request that reached <paramref name="local"/> from <paramref name="remote"/> came from
    /// this machine's own network. Loopback always counts: it is the machine talking to itself, which is
    /// how the page is exercised on a build machine.
    /// </summary>
    public static bool OnThisNetwork(IPAddress? local, IPAddress? remote)
    {
        if (local is null || remote is null) return false;
        if (IPAddress.IsLoopback(local) || IPAddress.IsLoopback(remote)) return true;
        if (!IsPrivate(local)) return false;
        if (remote.AddressFamily != AddressFamily.InterNetwork) return false;

        var mask = MaskFor(local);
        if (mask is null) return false;

        var localBytes = local.GetAddressBytes();
        var remoteBytes = remote.GetAddressBytes();
        var maskBytes = mask.GetAddressBytes();
        for (var index = 0; index < 4; index++)
        {
            if ((localBytes[index] & maskBytes[index]) != (remoteBytes[index] & maskBytes[index])) return false;
        }
        return true;
    }

    private static IPAddress? MaskFor(IPAddress local)
    {
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (!unicast.Address.Equals(local)) continue;
                    var mask = unicast.IPv4Mask;
                    if (mask is not null && !mask.Equals(IPAddress.Any)) return mask;
                }
            }
        }
        catch (NetworkInformationException)
        {
            return null;
        }
        return null;
    }
}
