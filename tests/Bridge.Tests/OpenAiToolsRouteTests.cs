using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Mcp;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The OpenAI door, over a booted host: a client reads the definitions, then calls one. The promise is parity -
/// the same registry, the same refusal for the same reason - so these tests check the shape a client validates
/// and that a call through this door lands on the same gate as every other door.
/// </summary>
public class OpenAiToolsRouteTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openaitools-" + Guid.NewGuid().ToString("N"));

    public OpenAiToolsRouteTests() => Directory.CreateDirectory(_directory);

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

    private sealed record Host(BridgeHostResult Built, int Port) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Built.App.StopAsync();
            await Built.App.DisposeAsync();
        }
    }

    private async Task<Host> StartAsync()
    {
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
            var built = BridgeHost.Build(Array.Empty<string>(), options: options);
            try
            {
                await built.App.StartAsync();
                return new Host(built, port);
            }
            catch (IOException) when (attempt < 6)
            {
                await built.App.DisposeAsync();
                port = FreePort();
            }
        }
    }

    /// <summary>Pairs a client the way any client does, and returns the bearer token.</summary>
    private static async Task<string> PairAsync(HttpClient admin, string baseUrl)
    {
        var pairing = await admin.PostAsync(baseUrl + "/admin/pairing", null);
        using var document = JsonDocument.Parse(await pairing.Content.ReadAsStringAsync());
        var code = document.RootElement.GetProperty("code").GetString();
        var paired = await admin.PostAsJsonAsync(baseUrl + "/pair", new { code, client_name = "openai tools test" });
        using var token = JsonDocument.Parse(await paired.Content.ReadAsStringAsync());
        return token.RootElement.GetProperty("access_token").GetString()!;
    }

    [Fact]
    public async Task The_definitions_are_functions_with_the_registrys_own_schemas()
    {
        await using var host = await StartAsync();
        var baseUrl = "http://127.0.0.1:" + host.Port;
        using var admin = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        admin.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", host.Built.AdminToken);
        var token = await PairAsync(admin, baseUrl);

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        var response = await client.GetAsync(baseUrl + "/v1/tools");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        var tools = document.RootElement.GetProperty("tools").EnumerateArray().ToList();
        Assert.NotEmpty(tools);

        // Every entry is the shape a function-calling client validates, and the name is the registry's own.
        foreach (var tool in tools)
        {
            Assert.Equal("function", tool.GetProperty("type").GetString());
            var function = tool.GetProperty("function");
            Assert.False(string.IsNullOrWhiteSpace(function.GetProperty("name").GetString()));
            Assert.Equal("object", function.GetProperty("parameters").GetProperty("type").GetString());
        }

        var names = tools.Select(t => t.GetProperty("function").GetProperty("name").GetString()).ToList();
        Assert.Contains("bridge.status", names);
        Assert.Contains("browser.open", names);
        Assert.Contains("filesystem.write_text", names);
    }

    [Fact]
    public async Task A_call_in_the_openai_shape_runs_the_tool_and_a_refusal_reads_the_same()
    {
        await using var host = await StartAsync();
        var baseUrl = "http://127.0.0.1:" + host.Port;
        using var admin = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        admin.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", host.Built.AdminToken);
        var token = await PairAsync(admin, baseUrl);

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);

        var ran = await client.PostAsJsonAsync(baseUrl + "/v1/tools/call",
            new { name = "bridge.status", arguments = new { } });
        var ranBody = await ran.Content.ReadAsStringAsync();
        Assert.True(ran.IsSuccessStatusCode, ranBody);
        Assert.Contains("\"ok\":true", ranBody);

        // The journal says which door the call came through: four doors onto one registry, and an incident asks
        // first which one was used.
        var log = await admin.GetAsync(baseUrl + "/admin/log?limit=50");
        var logBody = await log.Content.ReadAsStringAsync();
        Assert.Contains("door openai", logBody);

        // The same refusal the other door gives, in the same words: one gate, two spellings.
        var target = Path.Combine(_directory, "openai-door.txt");
        var refused = await client.PostAsJsonAsync(baseUrl + "/v1/tools/call",
            new { name = "filesystem.write_text", arguments = new { path = target, content = "x" } });
        var refusedBody = await refused.Content.ReadAsStringAsync();
        Assert.Contains("owner confirmation required", refusedBody);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task Without_a_paired_token_the_definitions_are_not_served()
    {
        await using var host = await StartAsync();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var response = await client.GetAsync("http://127.0.0.1:" + host.Port + "/v1/tools");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
