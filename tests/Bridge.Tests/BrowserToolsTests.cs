using System.Text.Json;
using Bridge.Core.Data;
using Bridge.Core.Logging;
using Bridge.Mcp.Browser;
using Bridge.Mcp.Runtime;
using Bridge.Mcp.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The browser tools are ordinary tools, so what has to hold is what holds for the rest of them: a refusal is
/// an answer with a code, a success is the page's own answer and nothing added, and every call that reaches a
/// browser leaves a row behind. The channel is faked here because a browser is not the thing under test.
/// </summary>
public class BrowserToolsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "browsertools-" + Guid.NewGuid().ToString("N"));
    private readonly BridgeDatabase _db;
    private readonly AuditJournal _audit;

    public BrowserToolsTests()
    {
        Directory.CreateDirectory(_directory);
        _db = new BridgeDatabase(Path.Combine(_directory, "bridge.db"));
        _db.Migrate(_ => { });
        _audit = new AuditJournal(_db, NullLogger<AuditJournal>.Instance);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    private sealed class FakeChannel : IBrowserChannel
    {
        public List<(string Action, JsonElement? Arguments)> Sent { get; } = new();
        public BrowserReply Reply { get; set; } = BrowserReply.Ok(new { tabId = 7, url = "https://example.com/", title = "Example" });

        public bool IsAttached => true;

        public Task<BrowserReply> SendAsync(string action, JsonElement? arguments, CancellationToken cancellationToken = default)
        {
            Sent.Add((action, arguments));
            return Task.FromResult(Reply);
        }
    }

    private BrowserTools Tools(FakeChannel channel) => new(new BrowserController(), channel, _audit);

    private long Rows()
    {
        using var conn = _db.Open();
        return Bridge.Core.Data.Sql.ScalarLong(conn, "SELECT count(*) FROM audit_event;");
    }

    [Fact]
    public async Task Opening_a_page_sends_the_url_and_returns_what_the_page_said()
    {
        var channel = new FakeChannel();
        var answer = await Tools(channel).Open("https://example.com/a?b=1");

        Assert.Contains("\"ok\":true", answer);
        Assert.Contains("\"tabId\":7", answer);
        Assert.Equal("open", channel.Sent.Single().Action);
        Assert.Equal("https://example.com/a?b=1", channel.Sent.Single().Arguments!.Value.GetProperty("url").GetString());
        Assert.Equal(1, Rows());                                  // the call left evidence
    }

    [Theory]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("javascript:alert(1)")]
    [InlineData("chrome://settings")]
    [InlineData("not a url")]
    public async Task Only_http_and_https_reach_the_browser(string url)
    {
        var channel = new FakeChannel();
        var answer = await Tools(channel).Open(url);

        Assert.Contains("browser.bad_url", answer);
        Assert.Empty(channel.Sent);                               // refused before anything was asked of a browser
        Assert.Equal(0, Rows());
    }

    [Fact]
    public async Task A_browser_that_is_gone_is_an_error_with_a_code_and_a_row()
    {
        var channel = new FakeChannel { Reply = BrowserReply.Fail("no browser is connected") };
        var answer = await Tools(channel).Read();

        Assert.Contains("browser.unavailable", answer);
        Assert.Contains("no browser is connected", answer);
        Assert.Equal(1, Rows());
    }

    [Fact]
    public async Task Reading_a_tab_names_the_tab_it_reads()
    {
        var channel = new FakeChannel();
        await Tools(channel).Read(42);

        Assert.Equal("read", channel.Sent.Single().Action);
        Assert.Equal(42, channel.Sent.Single().Arguments!.Value.GetProperty("tabId").GetInt32());
    }

    [Fact]
    public void Status_says_plainly_that_no_browser_is_connected()
    {
        var answer = Tools(new FakeChannel()).Status();

        Assert.Contains("\"connected\":false", answer);
        Assert.Contains("open Chrome or Edge", answer);           // the next step is in the answer, not only in the docs
    }

    [Fact]
    public void Every_browser_tool_is_in_the_catalog_so_the_gate_can_authorize_it()
    {
        // A tool missing from the catalog is denied by name at the door, which reads to an agent as "not found"
        // rather than "not allowed". The catalog is the list the gate reads, so the two must agree.
        foreach (var name in new[] { "browser.status", "browser.open", "browser.read", "browser.tabs" })
        {
            var descriptor = ToolCatalog.Find(name);
            Assert.NotNull(descriptor);
            Assert.False(string.IsNullOrWhiteSpace(descriptor!.Description));
        }
    }
}
