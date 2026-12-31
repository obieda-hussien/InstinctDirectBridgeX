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
/// The bridge's own machine gets one client that does not need a browser round trip every month. The token goes into a
/// file only this account can read, never into the response, and the client only works from loopback.
/// </summary>
public sealed class LocalClientTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "bridge-local-client-" + Guid.NewGuid().ToString("N")[..8]);

    public LocalClientTests() => Directory.CreateDirectory(_directory);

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

    [Fact]
    public async Task TheLocalClientIsIssuedIntoAFileAndNeverIntoTheAnswer()
    {
        BridgeHostResult? built = null;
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
            built = BridgeHost.Build(Array.Empty<string>(), options: options);
            try
            {
                await built.App.StartAsync();
                break;
            }
            catch (IOException) when (attempt < 8)
            {
                await built.App.DisposeAsync();
            }
        }

        try
        {
            var baseUri = new Uri("http://127.0.0.1:" + new Uri(built.App.Urls.First()).Port);
            using var http = new HttpClient { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(120) };

            using var issue = new HttpRequestMessage(HttpMethod.Post, "/admin/clients/local");
            issue.Headers.Add("X-Bridge-Admin-Token", built.AdminToken);
            var issued = await http.SendAsync(issue);
            var body = await issued.Content.ReadAsStringAsync();
            Assert.True(issued.IsSuccessStatusCode, body);

            var answer = JsonDocument.Parse(body).RootElement;
            Assert.Equal("local", answer.GetProperty("kind").GetString());
            var file = answer.GetProperty("file").GetString()!;
            Assert.True(File.Exists(file), "the local client's token file was not written");

            var contents = File.ReadAllText(file);
            Assert.Contains("access_token", contents);
            var token = JsonDocument.Parse(contents).RootElement.GetProperty("access_token").GetString()!;
            // The token is in the file and not in the answer: a response body is the part that ends up in a log.
            Assert.DoesNotContain(token, body);
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(file);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            }

            // And it works, from this machine, on the tool surface.
            var call = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"filesystem.read_text\","
                       + "\"arguments\":{\"path\":\"" + Path.Combine(_directory, "nothing.txt").Replace("\\", "\\\\") + "\"}}}";
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StringContent(call, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            var answered = await http.SendAsync(request);
            Assert.NotEqual(HttpStatusCode.Unauthorized, answered.StatusCode);

            // A second call does not make a second local client.
            using var again = new HttpRequestMessage(HttpMethod.Post, "/admin/clients/local");
            again.Headers.Add("X-Bridge-Admin-Token", built.AdminToken);
            var second = JsonDocument.Parse(await (await http.SendAsync(again)).Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(answer.GetProperty("id").GetString(), second.GetProperty("id").GetString());
        }
        finally
        {
            await built!.App.StopAsync();
        }
    }
}
