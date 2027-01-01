using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Mcp;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The conversation's read is the core's, with the real binary.
///
/// The writes have been the core's since the cutover, and this closes the loop: the dashboard writes a message through the
/// host, the core stores it, and the dashboard reads it back through the host, which asks the core. What makes the read
/// worth its own test is the shape - the thread as it was asked for, the threads with their unread counts, and the unread
/// count read from the host's own watermark rather than from a second copy of it.
/// </summary>
public sealed class ChatReadSplitTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "chatread-" + Guid.NewGuid().ToString("N"));

    public ChatReadSplitTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    private BridgeOptions Options()
    {
        var options = BridgeOptions.CreateDefault();
        options.DataDirectory = _directory;
        options.Server.Port = StubCore.FreePort();
        options.Tunnel.OriginPort = StubCore.FreePort();
        options.Mobile.LanPort = StubCore.FreePort();
        options.Core.Port = StubCore.FreePort();
        options.Server.RequireHttps = false;
        options.Server.EnableDashboardApi = true;
        options.Mobile.Enabled = false;
        return options;
    }

    [Fact]
    public async Task A_message_written_on_the_dashboard_is_read_back_through_the_core_in_the_shape_the_dashboard_uses()
    {
        if (!File.Exists(Bridge.Mcp.Core.CoreProcess.DefaultBinaryPath()))
        {
            Console.WriteLine("no core binary at " + Bridge.Mcp.Core.CoreProcess.DefaultBinaryPath() + "; the chat read check did not run");
            return;
        }

        var options = Options();
        var built = BridgeHost.Build(Array.Empty<string>(), options: options);
        try
        {
            await built.App.StartAsync();
            Assert.NotNull(built.Core);
            Assert.True(built.Core!.IsRunning, built.Core.NotStarted);

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);
            var origin = "http://127.0.0.1:" + options.Server.Port;

            var posted = await http.PostAsJsonAsync(origin + "/admin/chat",
                new { text = "read back through the core", author = "owner", thread = "Deploys" });
            Assert.True(posted.IsSuccessStatusCode, await posted.Content.ReadAsStringAsync());

            // Read through the host, which asks the core. The thread comes back as it was asked for, not as it is stored.
            var read = await http.GetAsync(origin + "/admin/chat?thread=Deploys&limit=20");
            var body = await read.Content.ReadAsStringAsync();
            Assert.True(read.IsSuccessStatusCode, body);
            var json = JsonDocument.Parse(body).RootElement;
            Assert.Equal("Deploys", json.GetProperty("thread").GetString());

            var messages = json.GetProperty("messages");
            Assert.True(messages.GetArrayLength() >= 1, body);
            var last = messages[messages.GetArrayLength() - 1];
            Assert.Equal("read back through the core", last.GetProperty("text").GetString());
            Assert.Equal("owner", last.GetProperty("author").GetString());
            Assert.Equal(0, last.GetProperty("attachments").GetArrayLength());

            // The thread is listed with its count, and its unread count is the host's watermark read, not a second copy.
            var threads = json.GetProperty("threads");
            Assert.True(threads.GetArrayLength() >= 1, body);
            var found = threads.EnumerateArray().First(t => t.GetProperty("thread").GetString() == "deploys");
            Assert.True(found.GetProperty("messages").GetInt32() >= 1, body);
            Assert.Equal(0, found.GetProperty("unread").GetInt32());

            // A message from the agent is unread to the owner until the owner looks, which is what the watermark says.
            var fromAgent = await http.PostAsJsonAsync(origin + "/admin/chat",
                new { text = "something the owner has not seen", author = "agent", thread = "deploys" });
            Assert.True(fromAgent.IsSuccessStatusCode, await fromAgent.Content.ReadAsStringAsync());
            var again = JsonDocument.Parse(await (await http.GetAsync(origin + "/admin/chat?thread=deploys")).Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(1, again.GetProperty("unread").GetInt32());

            // The owner looks: the watermark moves through the core, and the count the core reports goes to zero.
            var marked = await http.PostAsJsonAsync(origin + "/admin/chat/read", new { thread = "deploys" });
            Assert.True(marked.IsSuccessStatusCode, await marked.Content.ReadAsStringAsync());
            var markedJson = JsonDocument.Parse(await marked.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("deploys", markedJson.GetProperty("thread").GetString());
            Assert.Equal(0, markedJson.GetProperty("unread").GetInt32());
            var after = JsonDocument.Parse(await (await http.GetAsync(origin + "/admin/chat?thread=deploys")).Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(0, after.GetProperty("unread").GetInt32());

            // A file sent with a message is served by the core, as bytes, under the name it was sent with.
            var file = Path.Combine(_directory, "notes.txt");
            await File.WriteAllTextAsync(file, "the bytes the dashboard opens");
            var withFile = await http.PostAsJsonAsync(origin + "/admin/chat",
                new { text = "a file", author = "owner", thread = "deploys", file });
            Assert.True(withFile.IsSuccessStatusCode, await withFile.Content.ReadAsStringAsync());
            var listed = JsonDocument.Parse(await (await http.GetAsync(origin + "/admin/chat?thread=deploys")).Content.ReadAsStringAsync()).RootElement;
            var withAttachments = listed.GetProperty("messages").EnumerateArray()
                .Last(m => m.GetProperty("attachments").GetArrayLength() == 1);
            var attachmentId = withAttachments.GetProperty("attachments")[0].GetProperty("id").GetString()!;
            Assert.Equal("notes.txt", withAttachments.GetProperty("attachments")[0].GetProperty("name").GetString());

            var bytes = await http.GetAsync(origin + "/admin/chat/file/" + attachmentId);
            Assert.True(bytes.IsSuccessStatusCode, await bytes.Content.ReadAsStringAsync());
            Assert.Equal("the bytes the dashboard opens", await bytes.Content.ReadAsStringAsync());
            Assert.Equal("text/plain", bytes.Content.Headers.ContentType?.MediaType);

            // An id nothing was stored under is a 404, not an empty file.
            var missing = await http.GetAsync(origin + "/admin/chat/file/att-nothing");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally
        {
            await built.App.StopAsync();
        }
    }
}
