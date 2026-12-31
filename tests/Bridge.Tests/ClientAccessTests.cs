using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Mcp;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// What a client may do, over the real door: a client narrowed to read-only writes nothing and is told why in words,
/// and a client revoked on this machine stops working while every other client keeps working.
/// </summary>
public sealed class ClientAccessTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "bridge-client-access-" + Guid.NewGuid().ToString("N")[..8]);

    public ClientAccessTests() => Directory.CreateDirectory(_directory);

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

    private sealed record Started(BridgeHostResult Built, HttpClient Http, string Origin, string Token, string ClientId);

    private async Task<Started> StartAsync()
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

            using var admin = new HttpRequestMessage(HttpMethod.Post, origin + "/admin/pairing");
            admin.Headers.Add("X-Bridge-Admin-Token", built.AdminToken);
            admin.Content = JsonContent.Create(new { });
            var minted = await http.SendAsync(admin);
            var code = JsonDocument.Parse(await minted.Content.ReadAsStringAsync())
                .RootElement.GetProperty("code").GetString()!;

            var paired = await http.PostAsync(origin + "/pair", JsonContent.Create(new { code, client_name = "access-test" }));
            var tokens = JsonDocument.Parse(await paired.Content.ReadAsStringAsync()).RootElement;
            var token = tokens.GetProperty("access_token").GetString()!;

            using var listed = new HttpRequestMessage(HttpMethod.Get, origin + "/admin/clients");
            listed.Headers.Add("X-Bridge-Admin-Token", built.AdminToken);
            var clients = JsonDocument.Parse(await (await http.SendAsync(listed)).Content.ReadAsStringAsync()).RootElement;
            var clientId = clients.GetProperty("clients").EnumerateArray()
                .First(c => c.GetProperty("name").GetString() == "access-test")
                .GetProperty("id").GetString()!;
            return new Started(built, http, origin, token, clientId);
        }
    }

    private async Task<HttpResponseMessage> CallAsync(Started started, string tool, string argumentsJson)
    {
        var body = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"" + tool
            + "\",\"arguments\":" + argumentsJson + "}}";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", started.Token);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        return await started.Http.SendAsync(request);
    }

    [Fact]
    public async Task AReadOnlyClientIsRefusedAWriteInWordsAndStillReads()
    {
        var started = await StartAsync();
        try
        {
            using var narrow = new HttpRequestMessage(HttpMethod.Post, started.Origin + "/admin/clients/" + started.ClientId + "/access");
            narrow.Headers.Add("X-Bridge-Admin-Token", started.Built.AdminToken);
            narrow.Content = JsonContent.Create(new { access = "read-only" });
            var narrowed = await started.Http.SendAsync(narrow);
            Assert.True(narrowed.IsSuccessStatusCode, await narrowed.Content.ReadAsStringAsync());

            var target = Path.Combine(_directory, "written-by-a-read-only-client.txt");
            var write = await CallAsync(started, "filesystem.write_text",
                "{\"path\":\"" + target.Replace("\\", "\\\\") + "\",\"content\":\"hello\"}");
            var writeBody = await write.Content.ReadAsStringAsync();
            Assert.Contains("may read but not write", writeBody);
            Assert.Contains("access-test", writeBody);
            Assert.False(File.Exists(target), "a read-only client wrote a file");

            var read = await CallAsync(started, "filesystem.read_text",
                "{\"path\":\"" + Path.Combine(_directory, "nothing.txt").Replace("\\", "\\\\") + "\"}");
            var readBody = await read.Content.ReadAsStringAsync();
            Assert.DoesNotContain("may read but not write", readBody);
        }
        finally { await started.Built.App.StopAsync(); }
    }

    [Fact]
    public async Task RevokingOneClientStopsItsTokenAndTheCardSaysWhichClient()
    {
        var started = await StartAsync();
        try
        {
            using var revoke = new HttpRequestMessage(HttpMethod.Post, started.Origin + "/admin/clients/" + started.ClientId + "/revoke");
            revoke.Headers.Add("X-Bridge-Admin-Token", started.Built.AdminToken);
            var revoked = await started.Http.SendAsync(revoke);
            Assert.True(revoked.IsSuccessStatusCode, await revoked.Content.ReadAsStringAsync());

            var after = await CallAsync(started, "filesystem.read_text",
                "{\"path\":\"" + Path.Combine(_directory, "nothing.txt").Replace("\\", "\\\\") + "\"}");
            var body = await after.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
            Assert.Contains("invalid_token", body);
            // The sentence says what happened and what to do, and names the client so the person knows which one.
            Assert.Contains("was revoked on this machine", body);
            Assert.Contains("access-test", body);
            Assert.Contains("Nothing was run", body);
        }
        finally { await started.Built.App.StopAsync(); }
    }

    [Fact]
    public async Task AConnectionRowCarriesTheClientsNameNotJustItsIdentifier()
    {
        var started = await StartAsync();
        try
        {
            // One call, so there is a connection to read back.
            await CallAsync(started, "filesystem.read_text",
                "{\"path\":\"" + Path.Combine(_directory, "nothing.txt").Replace("\\", "\\\\") + "\"}");

            using var rows = new HttpRequestMessage(HttpMethod.Get, started.Origin + "/admin/connections?limit=20");
            rows.Headers.Add("X-Bridge-Admin-Token", started.Built.AdminToken);
            var payload = JsonDocument.Parse(await (await started.Http.SendAsync(rows)).Content.ReadAsStringAsync()).RootElement;
            var mine = payload.EnumerateArray()
                .FirstOrDefault(r => r.GetProperty("clientId").GetString() == started.ClientId);
            Assert.Equal(JsonValueKind.Object, mine.ValueKind);
            Assert.Equal("access-test", mine.GetProperty("clientName").GetString());
            Assert.Equal("access-test", mine.GetProperty("clientLabel").GetString());
        }
        finally { await started.Built.App.StopAsync(); }
    }

    [Fact]
    public async Task AWaitingRequestNamesTheClientItCameFrom()
    {
        var started = await StartAsync();
        try
        {
            var target = Path.Combine(_directory, "held-for-the-owner.txt");
            var write = await CallAsync(started, "filesystem.write_text",
                "{\"path\":\"" + target.Replace("\\", "\\\\") + "\",\"content\":\"hello\"}");
            var writeBody = await write.Content.ReadAsStringAsync();
            Assert.Contains("owner confirmation required", writeBody);

            using var waiting = new HttpRequestMessage(HttpMethod.Get, started.Origin + "/admin/confirmations");
            waiting.Headers.Add("X-Bridge-Admin-Token", started.Built.AdminToken);
            var payload = JsonDocument.Parse(await (await started.Http.SendAsync(waiting)).Content.ReadAsStringAsync()).RootElement;
            var card = payload.GetProperty("waiting").EnumerateArray().First();
            Assert.Equal("access-test", card.GetProperty("clientName").GetString());
            Assert.Equal("remote", card.GetProperty("clientKind").GetString());
        }
        finally { await started.Built.App.StopAsync(); }
    }
}
