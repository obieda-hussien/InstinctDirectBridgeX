using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Bridge.Core.Configuration;
using Bridge.Mcp;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The body-size hole in front of every tool.
///
/// The gate that authorizes tools is the only thing between a paired client and this machine, and it works by
/// reading the request body. It used to read bodies up to two megabytes and quietly pass anything larger to
/// the transport - so a three-megabyte tools/call ran with no profile check, no confirmation and no journal
/// row. These tests are the two directions of the fix: a body the server accepts must be parsed and gated, and
/// a body over the limit must be refused without ever reaching a tool.
/// </summary>
public sealed class ToolGuardBodyTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "bridge-guard-" + Guid.NewGuid().ToString("N")[..8]);

    public ToolGuardBodyTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, true); } catch (Exception) { }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task<(BridgeHostResult Built, HttpClient Http, string Origin, string Token)> StartAsync()
    {
        for (var attempt = 1; ; attempt++)
        {
            var options = BridgeOptions.CreateDefault();
            options.DataDirectory = _directory;
            options.Server.Port = FreePort();
            options.Tunnel.OriginPort = FreePort();
            options.Mobile.LanPort = FreePort();
            options.Server.RequireHttps = false;
            options.Server.EnableDashboardApi = false;
            options.Mobile.Enabled = false;

            var built = BridgeHost.Build(Array.Empty<string>(), options: options);
            try
            {
                await built.App.StartAsync();
            }
            catch (IOException) when (attempt < 8)
            {
                await built.App.DisposeAsync();
                continue;
            }

            var origin = "http://127.0.0.1:" + options.Server.Port;
            var http = new HttpClient { BaseAddress = new Uri(origin), Timeout = TimeSpan.FromSeconds(120) };

            // A real pairing, because the guard sits behind the same bearer check every client does: a test
            // that skipped it would be testing a door nobody can reach.
            using var admin = new HttpRequestMessage(HttpMethod.Post, origin + "/admin/pairing");
            admin.Headers.Add("X-Bridge-Admin-Token", built.AdminToken);
            admin.Content = JsonContent.Create(new { });
            var minted = await http.SendAsync(admin);
            var code = System.Text.Json.JsonDocument.Parse(await minted.Content.ReadAsStringAsync())
                .RootElement.GetProperty("code").GetString()!;

            var paired = await http.PostAsync(origin + "/pair", JsonContent.Create(new { code, client_name = "guard-test" }));
            var tokens = System.Text.Json.JsonDocument.Parse(await paired.Content.ReadAsStringAsync()).RootElement;
            var token = tokens.GetProperty("access_token").GetString()!;
            return (built, http, origin, token);
        }
    }

    private static StringContent Call(string tool, string argumentsJson, int padding)
    {
        // The padding is what makes the body large, and it sits inside a JSON string so the body stays valid
        // JSON-RPC: the old hole was not malformed JSON, it was a perfectly good call that happened to be big.
        var body = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"" + tool
            + "\",\"arguments\":" + argumentsJson.TrimEnd('}') + ",\"padding\":\"" + new string('x', padding)
            + "\"}}}";
        return new StringContent(body, Encoding.UTF8, "application/json");
    }

    [Fact]
    public async Task ALargeCallThatNeedsConfirmationIsSeenAndHeldInsteadOfRunning()
    {
        var (built, http, _, token) = await StartAsync();
        try
        {
            var target = Path.Combine(_directory, "written-by-a-large-call.txt");
            var call = Call("filesystem.write_text",
                "{\"path\":\"" + target.Replace("\\", "\\\\") + "\",\"content\":\"hello\"}", 3 * 1024 * 1024);
            call.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = call };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");

            var response = await http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            // Three megabytes is a body the server accepts, so the gate has to read it - and reading it means
            // the write is held for the owner rather than executed. This is the call that used to run.
            Assert.NotEqual(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
            Assert.Contains("owner confirmation required", body);
            Assert.False(File.Exists(target), "the large call wrote the file without asking");
        }
        finally { await built.App.StopAsync(); }
    }

    [Fact]
    public async Task ABodyOverTheLimitIsRefusedAndNothingRuns()
    {
        var (built, http, _, token) = await StartAsync();
        try
        {
            var target = Path.Combine(_directory, "written-by-an-oversized-call.txt");
            var call = Call("filesystem.write_text",
                "{\"path\":\"" + target.Replace("\\", "\\\\") + "\",\"content\":\"hello\"}", 9 * 1024 * 1024);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = call };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request);
            }
            catch (HttpRequestException)
            {
                // Kestrel can close the connection on a body it refuses instead of answering; either way the
                // call never reached a tool, which is what this asserts below.
                Assert.False(File.Exists(target), "the oversized call wrote the file");
                return;
            }

            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode is HttpStatusCode.RequestEntityTooLarge
                    or HttpStatusCode.BadRequest or HttpStatusCode.RequestTimeout,
                "an oversized body was answered with " + (int)response.StatusCode + ": " + body[..Math.Min(200, body.Length)]);
            Assert.DoesNotContain("owner confirmation required", body);
            Assert.False(File.Exists(target), "the oversized call wrote the file");
        }
        finally { await built.App.StopAsync(); }
    }

    [Fact]
    public async Task ARequestWithNoToolCallStillReachesTheTransport()
    {
        var (built, http, _, token) = await StartAsync();
        try
        {
            // initialize carries no tool call, so it is not a refusal: it goes on and the transport answers it.
            // The fix is not "refuse everything that is not a tools/call" - it is "never pass what was not read".
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "initialize" })
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");

            var response = await http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("the request was refused", body);
            Assert.True(response.IsSuccessStatusCode, "initialize answered " + (int)response.StatusCode + ": " + body[..Math.Min(200, body.Length)]);
        }
        finally { await built.App.StopAsync(); }
    }

    [Fact]
    public async Task ABodyThatIsNotJsonRpcIsRefusedRatherThanForwarded()
    {
        var (built, http, _, token) = await StartAsync();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StringContent("{\"not\":\"a request\"}", Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");

            var response = await http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains("the request was refused", body);
            Assert.Contains("not a JSON-RPC request", body);
        }
        finally { await built.App.StopAsync(); }
    }
}
