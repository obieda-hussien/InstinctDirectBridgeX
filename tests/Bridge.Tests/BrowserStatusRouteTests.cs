using System.Net;
using System.Net.Http;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Mcp;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The dashboard's browser card reads one route. What has to hold is that the route answers with the truth when
/// nothing is attached - a card that cannot tell "no browser" from "not built yet" sends the owner looking for a
/// problem that is not there - and that it names the folder to pick, because the browser is the one part an
/// installer cannot do for him.
/// </summary>
public class BrowserStatusRouteTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "browserroute-" + Guid.NewGuid().ToString("N"));

    public BrowserStatusRouteTests() => Directory.CreateDirectory(_directory);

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
    public async Task With_no_browser_attached_the_route_says_so_and_names_the_folder()
    {
        BridgeHostResult built;
        BridgeOptions options;
        var port = FreePort();
        for (var attempt = 1; ; attempt++)
        {
            options = BridgeOptions.CreateDefault();
            options.DataDirectory = _directory;
            options.Server.Port = port;
            options.Tunnel.OriginPort = FreePort();
            options.Mobile.LanPort = FreePort();
            options.Server.RequireHttps = false;
            options.Server.EnableDashboardApi = false;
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

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);
            var response = await http.GetAsync("http://127.0.0.1:" + port + "/admin/browser/status");
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            Assert.False(root.GetProperty("connected").GetBoolean());
            Assert.Equal(0, root.GetProperty("extensions").GetArrayLength());
            Assert.EndsWith("com.instinct.bridge.json", root.GetProperty("manifestPath").GetString());
            Assert.EndsWith("browser-extension", root.GetProperty("extensionPath").GetString()!
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }

    [Fact]
    public async Task Without_the_token_the_route_answers_nothing()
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
            options.Server.EnableDashboardApi = false;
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

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var response = await http.GetAsync("http://127.0.0.1:" + port + "/admin/browser/status");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }
}
