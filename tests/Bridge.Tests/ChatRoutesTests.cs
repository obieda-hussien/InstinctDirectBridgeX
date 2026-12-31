using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Mcp;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The conversation over the admin route the dashboard uses, and on the page the phone opens. Both read the same
/// table, so what one door writes the others must see - that is the whole reason the store is in the bridge.
/// </summary>
public class ChatRoutesTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "chatroute-" + Guid.NewGuid().ToString("N"));

    public ChatRoutesTests() => Directory.CreateDirectory(_directory);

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
    public async Task A_message_written_on_the_dashboard_route_is_on_the_phone_page()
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

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);
            var baseUrl = "http://127.0.0.1:" + port;

            var posted = await http.PostAsJsonAsync(baseUrl + "/admin/chat",
                new { text = "the agent should see this", author = "owner" });
            Assert.Equal(HttpStatusCode.OK, posted.StatusCode);

            var read = await http.GetAsync(baseUrl + "/admin/chat");
            var body = await read.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);
            var messages = document.RootElement.GetProperty("messages").EnumerateArray().ToList();
            Assert.Contains(messages, m => m.GetProperty("text").GetString() == "the agent should see this");
            Assert.Contains(messages, m => m.GetProperty("author").GetString() == "owner");

            // And the same line reaches the phone's page, which is the point of storing it here.
            var view = Bridge.Mcp.Public.MobilePage.Build(
                built.Options, built.Database, built.Runtime, built.Audit,
                new Bridge.Mcp.Omni.OmniSidecarHost(built.Options,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<Bridge.Mcp.Omni.OmniSidecarHost>.Instance),
                new Bridge.Mcp.Runtime.TunnelState(), new Bridge.Mcp.Security.ConfirmationGate(built.Database));
            var html = Bridge.Mcp.Public.MobilePage.Render(view);
            Assert.Contains("the agent should see this", html);
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }

    [Fact]
    public async Task An_empty_message_is_refused_by_the_route()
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

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);
            var refused = await http.PostAsJsonAsync("http://127.0.0.1:" + port + "/admin/chat", new { text = "   " });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_thread_is_an_address_the_route_honours()
    {
        // The window shows one conversation at a time and posts into the one it is showing, so the route has to do
        // two things: return only that thread's messages, and say which thread each one belongs to. A window that
        // guessed would post a message into the wrong room and nobody would notice until the agent answered it.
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

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);
            var baseUrl = "http://127.0.0.1:" + port;

            Assert.Equal(HttpStatusCode.OK, (await http.PostAsJsonAsync(baseUrl + "/admin/chat",
                new { text = "the deploy went out", author = "owner", thread = "deploys" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.PostAsJsonAsync(baseUrl + "/admin/chat",
                new { text = "just chatting", author = "owner" })).StatusCode);

            var read = await http.GetAsync(baseUrl + "/admin/chat?thread=deploys");
            using var document = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
            var messages = document.RootElement.GetProperty("messages").EnumerateArray().ToList();
            Assert.Single(messages);
            Assert.Equal("the deploy went out", messages[0].GetProperty("text").GetString());
            Assert.Equal("deploys", messages[0].GetProperty("thread").GetString());

            var threads = document.RootElement.GetProperty("threads").EnumerateArray().ToList();
            Assert.Contains(threads, t => t.GetProperty("thread").GetString() == "deploys");
            Assert.Contains(threads, t => t.GetProperty("thread").GetString() == "main");
            Assert.All(threads, t => Assert.True(t.GetProperty("messages").GetInt32() >= 1));
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_file_posted_with_a_message_comes_back_from_the_route()
    {
        // The dashboard shows an attachment as a chip and opens it by id. Both halves are checked here: the message
        // knows what came with it, and the bytes come back when asked for by that id.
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

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);
            var baseUrl = "http://127.0.0.1:" + port;

            var log = Path.Combine(_directory, "probe.log");
            await File.WriteAllTextAsync(log, "the build passed");

            var posted = await http.PostAsJsonAsync(baseUrl + "/admin/chat",
                new { text = "the log", author = "owner", thread = "deploys", file = log });
            Assert.Equal(HttpStatusCode.OK, posted.StatusCode);

            var read = await http.GetAsync(baseUrl + "/admin/chat?thread=deploys");
            using var document = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
            var message = document.RootElement.GetProperty("messages").EnumerateArray().Single();
            var attachments = message.GetProperty("attachments").EnumerateArray().ToList();
            Assert.Single(attachments);
            Assert.Equal("probe.log", attachments[0].GetProperty("name").GetString());

            var id = attachments[0].GetProperty("id").GetString();
            var bytes = await http.GetAsync(baseUrl + "/admin/chat/file/" + id);
            Assert.Equal(HttpStatusCode.OK, bytes.StatusCode);
            Assert.Equal("the build passed", await bytes.Content.ReadAsStringAsync());
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }
}
