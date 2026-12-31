using System.Net;
using System.Net.Sockets;
using Bridge.Core.Configuration;
using Bridge.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The setup document a client reads before it has a token, checked against the server that serves it.
///
/// A document that describes an interface the bridge does not have is worse than no document: the agent
/// follows it, fails, and reports a broken bridge. So this fetches the real document from a running host,
/// then asks the same host for every path the document names and compares the answer with what the document
/// says the answer will be.
/// </summary>
public class InstallDocumentTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "install-md-" + Guid.NewGuid().ToString("N"));

    public InstallDocumentTests() => Directory.CreateDirectory(_directory);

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

    private static async Task<(BridgeHostResult Built, BridgeOptions Options, int Port)> StartHostAsync(string directory)
    {
        for (var attempt = 1; ; attempt++)
        {
            var options = BridgeOptions.CreateDefault();
            options.DataDirectory = directory;
            options.Server.Port = FreePort();
            options.Tunnel.OriginPort = FreePort();
            options.Mobile.LanPort = FreePort();
            options.Server.RequireHttps = false;
            options.Server.EnableDashboardApi = true;
            options.Mobile.Enabled = true;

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
    public async Task The_document_is_served_and_every_path_it_names_answers_as_it_says()
    {
        var (built, options, port) = await StartHostAsync(_directory);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            var origin = "http://127.0.0.1:" + port;

            var document = await http.GetAsync(origin + "/install.md");
            var text = await document.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, document.StatusCode);
            Assert.Equal("text/markdown", document.Content.Headers.ContentType?.MediaType);

            // It states the address it is actually on, and the three paths a client has to know.
            Assert.Contains("origin: " + origin, text);
            Assert.Contains("/mcp", text);
            Assert.Contains("/m", text);
            Assert.Contains("/install.md", text);

            // The pairing code it describes is the one the server mints, through the same endpoint the
            // dashboard's button calls: 18 lowercase hex, one use, and a plaintext copy on disk for the
            // phone page to show.
            using var admin = new HttpRequestMessage(HttpMethod.Post, origin + "/admin/pairing");
            admin.Headers.Add("X-Bridge-Admin-Token", built.AdminToken);
            admin.Content = System.Net.Http.Json.JsonContent.Create(new { });
            var minted = await http.SendAsync(admin);
            Assert.Equal(HttpStatusCode.OK, minted.StatusCode);
            using var mintedJson = System.Text.Json.JsonDocument.Parse(await minted.Content.ReadAsStringAsync());
            var pairingCode = mintedJson.RootElement.GetProperty("code").GetString()!;
            Assert.Equal(18, pairingCode.Length);
            Assert.Matches("^[0-9a-f]{18}$", pairingCode);

            // The plaintext copy the phone page shows: same code, and gone the moment it is redeemed.
            var shown = Bridge.Core.Security.ClientPairingCodeStore.Read(_directory, DateTimeOffset.UtcNow);
            Assert.NotNull(shown);
            Assert.Equal(pairingCode, shown!.Code);

            // /health, as the document says, is a plain answer and needs no token.
            var health = await http.GetAsync(origin + "/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            Assert.Contains("\"ok\"", await health.Content.ReadAsStringAsync());

            // /mcp without a token is a 401, and the document says so.
            var mcp = await http.PostAsync(origin + "/mcp",
                System.Net.Http.Json.JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "initialize" }));
            Assert.Equal(HttpStatusCode.Unauthorized, mcp.StatusCode);

            // A code that was never minted is a 400 with the exact error the document names.
            var badPair = await http.PostAsync(origin + "/pair",
                System.Net.Http.Json.JsonContent.Create(new { code = "000000000000000000" }));
            Assert.Equal(HttpStatusCode.BadRequest, badPair.StatusCode);
            var badBody = await badPair.Content.ReadAsStringAsync();
            Assert.Contains("invalid_pairing_code", badBody);
            Assert.Contains("invalid_pairing_code", text);

            // A real code pairs once, and the second attempt says it was already used - the two rows the
            // document spends the most words on.
            var goodPair = await http.PostAsync(origin + "/pair",
                System.Net.Http.Json.JsonContent.Create(new { code = pairingCode, client_name = "install-md-test" }));
            Assert.Equal(HttpStatusCode.OK, goodPair.StatusCode);
            var tokens = await goodPair.Content.ReadAsStringAsync();
            Assert.Contains("access_token", tokens);
            Assert.Contains("refresh_token", tokens);
            Assert.Contains("client_id", tokens);

            // Redeemed once: the plaintext copy is gone, so the page cannot show a dead code.
            Assert.Null(Bridge.Core.Security.ClientPairingCodeStore.Read(_directory, DateTimeOffset.UtcNow));

            var reused = await http.PostAsync(origin + "/pair",
                System.Net.Http.Json.JsonContent.Create(new { code = pairingCode, client_name = "install-md-test" }));
            Assert.Equal(HttpStatusCode.BadRequest, reused.StatusCode);
            Assert.Contains("pairing_code_already_used", await reused.Content.ReadAsStringAsync());
            Assert.Contains("pairing_code_already_used", text);

            // The phone page is a separate door: it needs its own code, and says so with a 401.
            var page = await http.GetAsync(origin + "/m");
            Assert.Equal(HttpStatusCode.Unauthorized, page.StatusCode);
            var pageBody = await page.Content.ReadAsStringAsync();
            Assert.Contains("Open the pairing code", pageBody);
            Assert.Contains("open the pairing code the dashboard showed you", text);

            // And the state behind it, which the document's 409 row is about.
            var state = await http.GetAsync(origin + "/m/state.json");
            Assert.Equal(HttpStatusCode.Unauthorized, state.StatusCode);

            // The port the tunnel client knocks on. Every path an agent needs has to answer there, because
            // that is the surface the internet reaches: a 404 here is a 404 from outside, whatever the
            // loopback port does.
            var originPort = "http://127.0.0.1:" + options.Tunnel.OriginPort;
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(originPort + "/install.md")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(originPort + "/health")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await http.PostAsync(originPort + "/mcp",
                    System.Net.Http.Json.JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "initialize" }))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest,
                (await http.PostAsync(originPort + "/pair",
                    System.Net.Http.Json.JsonContent.Create(new { code = "000000000000000000" }))).StatusCode);

            // The origin port refuses the admin API, which is the document's "404 on /admin" row.
            var adminOnOrigin = await http.GetAsync(originPort + "/admin/mobile");
            Assert.Equal(HttpStatusCode.NotFound, adminOnOrigin.StatusCode);
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }

    [Fact]
    public async Task Two_doors_on_one_port_are_repaired_at_startup_and_written_to_the_config()
    {
        // The failure this prevents is silent and looks like a tunnel fault: both doors are loopback on the
        // same port, the route gate is chosen by port, and every agent-facing path answers 404 from outside
        // while the phone page keeps working. The owner never edits the config file, so the repair lands
        // there and the bridge starts - a bridge that will not start is worse than one on another port.
        var options = BridgeOptions.CreateDefault();
        options.DataDirectory = _directory;
        options.Server.Port = FreePort();
        options.Tunnel.OriginPort = FreePort();
        options.Mobile.LanPort = options.Tunnel.OriginPort;
        var shared = options.Mobile.LanPort;

        var built = BridgeHost.Build(Array.Empty<string>(), options: options);
        try
        {
            await built.App.StartAsync();
            Assert.NotEqual(shared, options.Tunnel.OriginPort);
            Assert.NotEqual(options.Mobile.LanPort, options.Tunnel.OriginPort);
            Assert.True(options.Tunnel.OriginPort >= 8790);

            // And the next start reads the same value instead of repairing again.
            var written = await File.ReadAllTextAsync(Bridge.Core.Configuration.BridgePaths.ConfigPath(_directory));
            Assert.Contains("\"OriginPort\"", written);
            Assert.Contains(options.Tunnel.OriginPort.ToString(), written);

            // The origin-port surface itself is proved by the test above, which runs against the configured
            // port rather than one this test had to pick while other classes were binding their own.
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }

    [Fact]
    public void The_plain_text_summary_carries_the_header_the_four_questions_and_no_secret()
    {
        // What an agent can actually read when a free tunnel answers the long document with its own HTML.
        var summary = Bridge.Mcp.Public.InstallDocument.Summary("https://example.test", new Bridge.Mcp.Runtime.TunnelState());

        Assert.Contains(Bridge.Core.Runtime.BridgeIdentity.DisplayName, summary.Split('\n')[0]);   // the name, from the constant
        Assert.Contains("ngrok-skip-browser-warning", summary);
        Assert.Contains("https://example.test/mcp", summary);
        Assert.Contains("Can you do these four things", summary);
        Assert.Contains("never say you are connected", summary.Replace("Never", "never"));
        // Nothing a public reader should not have: no token, no code, no path, no count.
        Assert.DoesNotContain("access_token=", summary);
        Assert.DoesNotContain("dashboard.token", summary);
        Assert.DoesNotContain("C:\\", summary);
        // Short enough to be the fallback, and the long document is still named.
        Assert.True(summary.Length < 2600, "the summary is " + summary.Length + " characters");
        Assert.Contains("/install.md", summary);
    }

    [Fact]
    public void The_document_tells_an_agent_how_often_to_look_at_the_queue()
    {
        // The same instruction the paste-ready prompt carries, where an agent that follows this document
        // instead of the prompt will read it. Five minutes, and only when there is no push.
        var document = Bridge.Mcp.Public.InstallDocument.Build("https://example.test", new Bridge.Mcp.Runtime.TunnelState());
        Assert.Contains("commands.list", document);
        Assert.Contains("every 5", document);
        Assert.Contains("commands.claim", document);
        Assert.Contains("commands.complete", document);
    }

    [Fact]
    public async Task A_request_on_the_local_network_is_told_the_local_address()
    {
        // The document is served on the phone's own door too, and the address it states there has to be the
        // one the reader is actually on: an agent on this network told to configure itself against a public
        // tunnel address it does not need is a client that cannot connect.
        var (built, options, _) = await StartHostAsync(_directory);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            // Loopback on the local-network port is how the page is exercised on a build machine; the
            // listener answers it because loopback counts as this machine's own network.
            var response = await http.GetAsync("http://127.0.0.1:" + options.Mobile.LanPort + "/install.md");
            var text = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("origin: http://127.0.0.1:" + options.Mobile.LanPort, text);
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }
}
