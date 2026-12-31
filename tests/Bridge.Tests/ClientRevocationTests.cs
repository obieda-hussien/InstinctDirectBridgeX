using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Mcp;
using Bridge.Mcp.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// Revocation that actually stops the client: the calls it has inside a tool are cancelled, the requests it left waiting
/// for the owner are closed as revoked, and another client's call keeps running.
/// </summary>
public sealed class ClientRevocationTests
{
    [Fact]
    public void CancellingOneClientStopsThatClientAndNobodyElse()
    {
        var registry = new ClientCallRegistry();
        using var first = registry.Register("client-a", CancellationToken.None, out var firstToken);
        using var second = registry.Register("client-b", CancellationToken.None, out var secondToken);

        Assert.Equal(1, registry.Running("client-a"));
        Assert.Equal(1, registry.Running("client-b"));

        var stopped = registry.Cancel("client-a");
        Assert.Equal(1, stopped);
        Assert.True(firstToken.IsCancellationRequested);
        Assert.False(secondToken.IsCancellationRequested);
        // The cancelled call is still counted until it actually returns: a call that was told to stop and has not yet
        // unwound is still work on this machine, and a count that dropped it early would say the machine was idle when it
        // was not.
        Assert.Equal(1, registry.Running("client-a"));
        Assert.Equal(1, registry.Running("client-b"));
        first.Dispose();
        Assert.Equal(0, registry.Running("client-a"));
        Assert.Equal(1, registry.Running("client-b"));
    }

    [Fact]
    public void ACallWithNoClientIsNotCounted()
    {
        var registry = new ClientCallRegistry();
        using var registration = registry.Register(null, CancellationToken.None, out var token);
        Assert.False(token.IsCancellationRequested);
        Assert.Empty(registry.Snapshot());
        Assert.Equal(0, registry.Cancel(null));
    }

    [Fact]
    public void AFinishedCallIsForgotten()
    {
        var registry = new ClientCallRegistry();
        var registration = registry.Register("client-a", CancellationToken.None, out _);
        Assert.Equal(1, registry.Running("client-a"));
        registration.Dispose();
        Assert.Equal(0, registry.Running("client-a"));
        Assert.Equal(0, registry.Cancel("client-a"));
    }

    private sealed record Started(BridgeHostResult Built, HttpClient Http, string Origin, string Token, string ClientId);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<Started> StartAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        for (var attempt = 1; ; attempt++)
        {
            var options = BridgeOptions.CreateDefault();
            options.DataDirectory = directory;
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
            var code = JsonDocument.Parse(await (await http.SendAsync(admin)).Content.ReadAsStringAsync())
                .RootElement.GetProperty("code").GetString()!;

            var paired = await http.PostAsync(origin + "/pair", JsonContent.Create(new { code, client_name = "revoke-test" }));
            var token = JsonDocument.Parse(await paired.Content.ReadAsStringAsync())
                .RootElement.GetProperty("access_token").GetString()!;

            using var listed = new HttpRequestMessage(HttpMethod.Get, origin + "/admin/clients");
            listed.Headers.Add("X-Bridge-Admin-Token", built.AdminToken);
            var clients = JsonDocument.Parse(await (await http.SendAsync(listed)).Content.ReadAsStringAsync()).RootElement;
            var clientId = clients.GetProperty("clients").EnumerateArray()
                .First(c => c.GetProperty("name").GetString() == "revoke-test").GetProperty("id").GetString()!;
            return new Started(built, http, origin, token, clientId);
        }
    }

    [Fact]
    public async Task RevokingAClientClosesWhatItLeftWaitingAndSaysTheWriteDidNotFinish()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bridge-revoke-" + Guid.NewGuid().ToString("N")[..8]);
        var started = await StartAsync(directory);
        try
        {
            var target = Path.Combine(directory, "held-then-revoked.txt");
            var body = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"filesystem.write_text\","
                       + "\"arguments\":{\"path\":\"" + target.Replace("\\", "\\\\") + "\",\"content\":\"hello\"}}}";
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", started.Token);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            var held = await started.Http.SendAsync(request);
            Assert.Contains("owner confirmation required", await held.Content.ReadAsStringAsync());

            using var revoke = new HttpRequestMessage(HttpMethod.Post, started.Origin + "/admin/clients/" + started.ClientId + "/revoke");
            revoke.Headers.Add("X-Bridge-Admin-Token", started.Built.AdminToken);
            var revoked = await started.Http.SendAsync(revoke);
            Assert.True(revoked.IsSuccessStatusCode, await revoked.Content.ReadAsStringAsync());
            var answer = JsonDocument.Parse(await revoked.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(1, answer.GetProperty("closedRequests").GetInt32());

            using var waiting = new HttpRequestMessage(HttpMethod.Get, started.Origin + "/admin/confirmations");
            waiting.Headers.Add("X-Bridge-Admin-Token", started.Built.AdminToken);
            var payload = JsonDocument.Parse(await (await started.Http.SendAsync(waiting)).Content.ReadAsStringAsync()).RootElement;
            var closed = payload.GetProperty("waiting").EnumerateArray()
                .FirstOrDefault(c => c.GetProperty("client").GetString() == started.ClientId);
            // The request is either closed and visible with its state, or gone from the waiting list - both mean it is no
            // longer something the owner can answer for a client that no longer exists.
            if (closed.ValueKind == JsonValueKind.Object)
                Assert.Equal("revoked", closed.GetProperty("state").GetString());
            Assert.False(File.Exists(target), "a revoked client's write ran");
        }
        finally
        {
            await started.Built.App.StopAsync();
            try { Directory.Delete(directory, true); } catch (Exception) { }
        }
    }
}
