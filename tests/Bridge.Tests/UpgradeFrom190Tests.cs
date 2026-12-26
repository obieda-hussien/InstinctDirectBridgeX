using System.Net;
using System.Net.Sockets;
using Bridge.Core.Configuration;
using Bridge.Core.Security;
using Bridge.Mcp;
using Bridge.Mcp.Omni;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The upgrade the owner runs next: 1.9.0 to 1.10.0 over a live data directory.
///
/// 1.9.0 left a tier beside every pin, a grants file, and - for anyone who has used it - files in the inbox.
/// None of those may move: a grant that disappears is a permission the owner has to give again, and a file in
/// the inbox is his, not the installer's.
/// </summary>
public class UpgradeFrom190Tests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "upgrade190-" + Guid.NewGuid().ToString("N"));
    private const string Fingerprint = "9f2c1b7e4d8a3c6f0e5b2a9d7c4f1e8b3a6d0c9f2b5e8a1d4c7f0b3e6a9d2c5f";

    public UpgradeFrom190Tests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<(BridgeHostResult Built, int Port)> StartHostAsync(string directory)
    {
        for (var attempt = 1; ; attempt++)
        {
            var options = BridgeOptions.CreateDefault();
            options.DataDirectory = directory;
            options.Server.Port = FreePort();
            options.Tunnel.OriginPort = FreePort();
            // And the phone page's local-network listener has a fixed default of its own (8788): two hosts
            // booting at once fight over it exactly as they did over the origin port.
            options.Mobile.LanPort = FreePort();
            options.Server.RequireHttps = false;
            options.Server.EnableDashboardApi = false;
            options.Mobile.Enabled = true;

            var built = BridgeHost.Build(Array.Empty<string>(), options: options);
            try
            {
                await built.App.StartAsync();
                return (built, options.Server.Port);
            }
            catch (IOException) when (attempt < 8)
            {
                await built.App.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task An_upgrade_from_190_answers_and_keeps_the_grant_the_pin_and_the_inbox()
    {
        // What 1.9.0 left behind.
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
            "{\"peerId\":\"bridge-190\",\"role\":\"DESKTOP\",\"privateKeyPkcs8Hex\":\"abcdef\",\"publicKeyX509Hex\":\"1234\"}");
        File.WriteAllText(OmniPeerStore.PinsPath(omni), Fingerprint + "\ttrusted_partner\n");
        GrantStore.Add(_directory, "files.write", Path.Combine(_directory, "inbox"), 60, DateTimeOffset.UtcNow, out var grantError);
        Assert.Equal("", grantError);

        var inbox = Path.Combine(_directory, "inbox");
        Directory.CreateDirectory(inbox);
        var arrived = Path.Combine(inbox, "earlier.pdf");
        File.WriteAllText(arrived, "a file that arrived before the upgrade");

        var (built, port) = await StartHostAsync(_directory);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);
            var response = await http.GetAsync("http://127.0.0.1:" + port + "/admin/status");
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("identityStore", body, StringComparison.OrdinalIgnoreCase);

            // The grant survived, at the target it was made for.
            var grant = Assert.Single(GrantStore.ReadAll(_directory));
            Assert.Equal("files.write", grant.Tool);

            // The pin survived, at its tier.
            var peer = Assert.Single(OmniPeerStore.PinnedPeers(omni));
            Assert.Equal(OmniPeerTier.TrustedPartner, peer.Tier);

            // And the file that arrived before the upgrade is still exactly where it was.
            Assert.Equal("a file that arrived before the upgrade", File.ReadAllText(arrived));
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }
}
