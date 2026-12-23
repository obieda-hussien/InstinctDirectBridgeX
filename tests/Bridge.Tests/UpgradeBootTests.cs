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

        var options = BridgeOptions.CreateDefault();
        options.DataDirectory = _directory;
        options.Server.Port = FreePort();
        options.Server.RequireHttps = false;
        options.Server.EnableDashboardApi = false;
        options.Mobile.Enabled = true;

        var built = BridgeHost.Build(Array.Empty<string>(), options: options);
        await built.App.StartAsync();
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);
            var response = await http.GetAsync("http://127.0.0.1:" + options.Server.Port + "/admin/status");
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
