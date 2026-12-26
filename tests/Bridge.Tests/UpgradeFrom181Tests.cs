using System.Net;
using System.Net.Sockets;
using Bridge.Core.Configuration;
using Bridge.Core.Security;
using Bridge.Mcp;
using Bridge.Mcp.Omni;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The upgrade the owner actually runs: 1.8.1 to 1.9.0 over a live data directory.
///
/// 1.8.1 left a different shape than 1.7.0 did - the phone page was on, the pin file already carried a tier,
/// and a phone had agreed to be woken, so <c>push-subscriptions.json</c> exists. Pairing changed in 1.9.0,
/// and the thing that must not happen is a pairing or a notification subscription disappearing because the
/// file format moved underneath it.
///
/// The assertion that matters most is still the plain one: /admin answers. Everything else here is what the
/// upgrade is supposed to keep.
/// </summary>
public class UpgradeFrom181Tests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "upgrade181-" + Guid.NewGuid().ToString("N"));
    private const string Fingerprint = "9f2c1b7e4d8a3c6f0e5b2a9d7c4f1e8b3a6d0c9f2b5e8a1d4c7f0b3e6a9d2c5f";

    public UpgradeFrom181Tests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>
    /// A free loopback port, and the host started on it.
    ///
    /// Picking a port by binding to 0 and closing is a race: xUnit runs test classes in parallel, and another
    /// class can take the port in the moment between the close and our own bind. The CI run that first caught
    /// this failed with "address already in use" - so the port is picked and the host is started in the same
    /// step, and a lost race retries on a new port instead of failing the build.
    /// </summary>
    private static async Task<(BridgeHostResult Built, BridgeOptions Options, int Port)> StartHostAsync(string directory, Action<BridgeOptions>? tweak = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            var options = BridgeOptions.CreateDefault();
            options.DataDirectory = directory;
            options.Server.Port = FreePort();
            // The tunnel-origin listener has its own fixed default (8788). Two tests booting a host at the same
            // time fight over it, and the loser fails on a port that has nothing to do with what it is testing.
            options.Tunnel.OriginPort = FreePort();
            // And the phone page's local-network listener has a fixed default of its own (8788): two hosts
            // booting at once fight over it exactly as they did over the origin port.
            options.Mobile.LanPort = FreePort();
            options.Server.RequireHttps = false;
            options.Server.EnableDashboardApi = false;
            options.Mobile.Enabled = true;
            tweak?.Invoke(options);

            var built = BridgeHost.Build(Array.Empty<string>(), options: options);
            try
            {
                await built.App.StartAsync();
                return (built, options, options.Server.Port);
            }
            catch (IOException) when (attempt < 8)
            {
                await built.App.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task An_upgrade_from_181_answers_and_keeps_the_pairing_and_the_subscription()
    {
        // What 1.8.1 left behind: phone page on, identity on disk, a pin that already carries its tier,
        // a phone that agreed to be woken, and the loopback certificate's thumbprint.
        File.WriteAllText(Path.Combine(_directory, "bridge.config.json"), """
        {
          "DataDirectory": "",
          "Server": { "BindAddress": "127.0.0.1", "Port": 8787, "RequireHttps": false },
          "Mobile": { "Enabled": true, "TokenLifetimeHours": 12 }
        }
        """);
        var omni = Path.Combine(_directory, "omni");
        Directory.CreateDirectory(omni);
        File.WriteAllText(Path.Combine(omni, "identity.json"),
            "{\"peerId\":\"bridge-181\",\"role\":\"DESKTOP\",\"privateKeyPkcs8Hex\":\"abcdef\",\"publicKeyX509Hex\":\"1234\"}");
        File.WriteAllText(OmniPeerStore.PinsPath(omni), Fingerprint + "\tpaired\n");

        // Written the way 1.8.1 wrote it, not through Add: an upgrade reads this file, it does not create it.
        File.WriteAllText(PushSubscriptionStore.PathFor(_directory), """
        [{"Id":"push-1a2b3c4d5e6f","DeviceId":"device-181","Endpoint":"https://fcm.googleapis.com/fcm/send/abc123","P256dh":"BNcRdreALRFXTkOOUHK1EtK2wtaz5Ry4YfYCA_0QTpQtUbVlUls0VJXg7A8u-Ts1XbjhazAkj7I99e8QcYP7DkM","Auth":"tBHItJI5svbpez7KI4CCXg","CreatedAt":"2026-12-20T18:00:00+00:00"}]
        """);

        var certs = Path.Combine(_directory, "certs");
        Directory.CreateDirectory(certs);
        File.WriteAllText(Path.Combine(certs, "bridge-thumbprint.txt"), "AABBCCDDEEFF00112233445566778899AABBCCDD");

        var (built, _, port) = await StartHostAsync(_directory);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);
            var response = await http.GetAsync("http://127.0.0.1:" + port + "/admin/status");
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("version", body, StringComparison.OrdinalIgnoreCase);

            // The pairing survived the format change, with the tier it was approved at.
            var peer = Assert.Single(OmniPeerStore.PinnedPeers(omni));
            Assert.Equal(Fingerprint, peer.Fingerprint);
            Assert.Equal(OmniPeerTier.Paired, peer.Tier);

            // And the phone that agreed to be woken is still on the list.
            var subscription = Assert.Single(PushSubscriptionStore.ReadAll(_directory));
            Assert.Equal("device-181", subscription.DeviceId);
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }
}
