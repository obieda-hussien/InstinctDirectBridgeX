using System.Net;
using System.Net.Sockets;
using Bridge.Core.Configuration;
using Bridge.Mcp;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// Booting the whole host over a data directory that an older version left behind, and asking the admin API
/// for the status. This is the upgrade path, not a fresh install: a config with the phone page already on, a
/// plaintext OmniLink identity from 1.7.0, pins without tiers, and a paired phone's session files.
///
/// The point is that /admin answers. A release that cannot be reached after an upgrade is worse than one that
/// does not install.
/// </summary>
public class UpgradeBootTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "upgrade-" + Guid.NewGuid().ToString("N"));

    public UpgradeBootTests() => Directory.CreateDirectory(_directory);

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
    public async Task The_admin_api_answers_over_a_data_directory_from_an_older_version()
    {
        // What 1.7.0 left behind.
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
            "{\"peerId\":\"bridge-old\",\"role\":\"DESKTOP\",\"privateKeyPkcs8Hex\":\"abcdef\",\"publicKeyX509Hex\":\"1234\"}");
        File.WriteAllText(Path.Combine(omni, "pinned-fingerprints.txt"),
            "9f2c1b7e4d8a3c6f0e5b2a9d7c4f1e8b3a6d0c9f2b5e8a1d4c7f0b3e6a9d2c5f\n");

        var (built, options, port) = await StartHostAsync(_directory);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);
            var response = await http.GetAsync("http://127.0.0.1:" + port + "/admin/status");
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("version", body, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }
}
