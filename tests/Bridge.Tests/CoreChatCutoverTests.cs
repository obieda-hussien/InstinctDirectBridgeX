using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Mcp;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The cutover: when the core is running, it owns the conversation and the host asks it to write.
///
/// The point of these tests is the two things that are easy to get wrong. A write that went through the core must not
/// also land in the host's own table - two writers is the failure mode this whole change exists to remove. And a core
/// that cannot answer must come back as a sentence the person can act on, not as a message that silently vanished.
/// </summary>
public class CoreChatCutoverTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "corecutover-" + Guid.NewGuid().ToString("N"));

    public CoreChatCutoverTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    private static int FreePort() => StubCore.FreePort();

    private async Task<(BridgeHostResult Built, int Port)> StartHost(CoreOptions core)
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
            options.Core = core;
            var built = BridgeHost.Build(Array.Empty<string>(), options: options);
            try
            {
                await built.App.StartAsync();
                return (built, port);
            }
            catch (IOException) when (attempt < 6)
            {
                await built.App.DisposeAsync();
                port = FreePort();
            }
        }
    }

    [Fact]
    public async Task A_message_written_on_the_dashboard_goes_through_the_core_and_not_into_the_hosts_own_table()
    {
        using var core = new StubCore("{\"ok\":true,\"data\":{\"id\":\"msg-from-core\",\"thread\":\"main\",\"at\":\"2026-12-31T05:00:00.0000000+00:00\"}}");
        var (built, port) = await StartHost(new CoreOptions { Enabled = true, Url = core.Url, Token = "the-token", TimeoutSeconds = 5 });
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);
            var posted = await http.PostAsJsonAsync("http://127.0.0.1:" + port + "/admin/chat",
                new { text = "written through the core", author = "owner" });
            Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
            var body = await posted.Content.ReadAsStringAsync();
            Assert.Contains("msg-from-core", body);

            Assert.Equal("chat.post", core.Tool);
            Assert.Equal("the-token", core.Token);
            Assert.Contains("written through the core", core.Body);
            // The arguments go beside the tool's name, which is the body the core's call route reads.
            Assert.Contains("\"tool\":\"chat.post\"", core.Body!.Replace(" ", ""));

            // The host's own table is untouched: one writer, and it is the core.
            var messages = ChatStore.Read(built.Database, null, 50);
            Assert.DoesNotContain(messages, m => m.Body == "written through the core");
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_core_that_refuses_says_so_in_a_sentence_and_nothing_is_written()
    {
        using var core = new StubCore("{\"ok\":false,\"error\":\"waiting for the owner\"}");
        var (built, port) = await StartHost(new CoreOptions { Enabled = true, Url = core.Url, Token = "the-token", TimeoutSeconds = 5 });
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);
            var posted = await http.PostAsJsonAsync("http://127.0.0.1:" + port + "/admin/chat",
                new { text = "this one is asked about", author = "owner" });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, posted.StatusCode);
            var body = await posted.Content.ReadAsStringAsync();
            Assert.Contains("waiting for the owner", body);
            Assert.Empty(ChatStore.Read(built.Database, null, 50));
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_core_that_is_not_answering_is_a_sentence_rather_than_a_lost_message()
    {
        // Nothing is listening on this port: the door is configured and the process is gone, which is the state the
        // owner would meet if the core crashed.
        var (built, port) = await StartHost(new CoreOptions { Enabled = true, Url = "http://127.0.0.1:" + FreePort(), Token = "the-token", TimeoutSeconds = 2 });
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);
            var posted = await http.PostAsJsonAsync("http://127.0.0.1:" + port + "/admin/chat",
                new { text = "nobody will write this", author = "owner" });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, posted.StatusCode);
            var body = await posted.Content.ReadAsStringAsync();
            Assert.Contains("could not be written", body);
            Assert.Contains("core", body);
            Assert.Empty(ChatStore.Read(built.Database, null, 50));
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }
}
