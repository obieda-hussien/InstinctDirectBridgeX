using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Mcp;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The dashboard's confirmation card, exercised over the same routes it uses: ask for a write, see it refused,
/// answer it, and the same write then runs. The WPF probe presses the button; this checks that what the button
/// calls does what the screen promises, so a red dashboard run can be told apart from a broken gate.
/// </summary>
public class ConfirmationApproveRouteTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "confirmroute-" + Guid.NewGuid().ToString("N"));

    public ConfirmationApproveRouteTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task A_write_is_refused_then_runs_once_the_owner_approves_it_over_the_admin_route()
    {
        BridgeHostResult built;
        var port = FreePort();
        for (var attempt = 1; ; attempt++)
        {
            var options = BridgeOptions.CreateDefault();
            options.DataDirectory = _directory;
            options.Server.Port = port;
            options.Tunnel.OriginPort = FreePort();
            options.Mobile.LanPort = FreePort();
            options.Server.RequireHttps = false;
            // /tools/call is the plain HTTP door, and it is mapped only when the dashboard API is on - which
            // is the configuration the extension e2e and the owner's install both run.
            options.Server.EnableDashboardApi = true;
            options.Mobile.Enabled = false;
            built = BridgeHost.Build(Array.Empty<string>(), options: options);
            try
            {
                await built.App.StartAsync();
                break;
            }
            catch (IOException) when (attempt < 6)
            {
                await built.App.DisposeAsync();
                port = FreePort();
            }
        }

        var target = Path.Combine(_directory, "smoke", "confirmation-route.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);
            var baseUrl = "http://127.0.0.1:" + port;

            // The write the probe asks for, through the plain HTTP door an agent uses.
            var pairing = await http.PostAsync(baseUrl + "/admin/pairing", null);
            Assert.True(pairing.IsSuccessStatusCode, "pairing code: " + pairing.StatusCode + " " + await pairing.Content.ReadAsStringAsync());
            using var pairingDocument = JsonDocument.Parse(await pairing.Content.ReadAsStringAsync());
            var code = pairingDocument.RootElement.GetProperty("code").GetString();
            var paired = await http.PostAsJsonAsync(baseUrl + "/pair",
                new { code, client_name = "confirmation route test" });
            using var tokenDocument = JsonDocument.Parse(await paired.Content.ReadAsStringAsync());
            var token = tokenDocument.RootElement.GetProperty("access_token").GetString();

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);
            var write = new { tool = "filesystem.write_text", arguments = new { path = target, content = "route\n" } };

            var refused = await client.PostAsJsonAsync(baseUrl + "/tools/call", write);
            var refusedBody = await refused.Content.ReadAsStringAsync();
            Assert.True(refusedBody.Contains("owner confirmation required"),
                "the write was not refused with a confirmation: " + refused.StatusCode + " " + refusedBody);
            Assert.False(File.Exists(target));

            var waiting = await http.GetAsync(baseUrl + "/admin/confirmations");
            using var waitingDocument = JsonDocument.Parse(await waiting.Content.ReadAsStringAsync());
            var entry = waitingDocument.RootElement.GetProperty("waiting").EnumerateArray()
                .First(w => w.GetProperty("tool").GetString() == "filesystem.write_text");
            var id = entry.GetProperty("id").GetString();
            Assert.Contains("confirmation-route.txt", entry.GetProperty("target").GetString());

            var answer = await http.PostAsJsonAsync(baseUrl + "/admin/confirmations/" + id, new { decision = "approve" });
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);

            // The same call, now approved, runs - and it runs because the owner said yes, not because the
            // refusal was retried.
            var ran = await client.PostAsJsonAsync(baseUrl + "/tools/call", write);
            var ranBody = await ran.Content.ReadAsStringAsync();
            Assert.True(File.Exists(target), "the approved write did not run: " + ranBody);

            var left = await http.GetAsync(baseUrl + "/admin/confirmations");
            using var leftDocument = JsonDocument.Parse(await left.Content.ReadAsStringAsync());
            Assert.Empty(leftDocument.RootElement.GetProperty("waiting").EnumerateArray()
                .Where(w => w.GetProperty("tool").GetString() == "filesystem.write_text"));
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }
}
