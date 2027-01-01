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

    [Fact]
    public void The_tools_that_change_something_out_there_are_marked_mutating_so_the_gate_asks()
    {
        // The catalog is what the confirmation gate reads. A tool that changes a page but is not marked here is
        // a tool that runs without the owner hearing about it.
        foreach (var name in new[] { "browser.click", "browser.type", "browser.download" })
            Assert.True(ToolCatalog.Find(name)!.Mutating, name + " must be mutating");

        foreach (var name in new[] { "browser.status", "browser.tabs", "browser.open", "browser.read" })
            Assert.False(ToolCatalog.Find(name)!.Mutating, name + " reads and must not ask");
    }

    [Fact]
    public async Task A_click_that_matches_nothing_is_an_error_and_says_so()
    {
        var channel = new FakeChannel
        {
            Reply = BrowserReply.Ok(new { clicked = false, reason = "nothing on the page matches that selector" })
        };
        var answer = await Tools(channel).Click("#gone");

        Assert.Contains("browser.not_found", answer);              // not a quiet success
        Assert.Contains("nothing on the page matches", answer);
        Assert.Equal(1, Rows());
    }

    [Fact]
    public async Task Typing_never_writes_the_text_into_the_journal()
    {
        var channel = new FakeChannel { Reply = BrowserReply.Ok(new { typed = true, tag = "input" }) };
        await Tools(channel).Type("#password", "hunter2-not-a-real-secret");

        Assert.Equal("type", channel.Sent.Single().Action);
        Assert.Equal("hunter2-not-a-real-secret", channel.Sent.Single().Arguments!.Value.GetProperty("text").GetString());

        using var conn = _db.Open();
        var detail = Bridge.Core.Data.Sql.ScalarString(conn,
            "SELECT group_concat(coalesce(detail,'') || coalesce(target,''), ' ') FROM audit_event;");
        Assert.DoesNotContain("hunter2", detail);                  // the row proves it happened, not what was typed
        Assert.Contains("#password", detail);
    }

    [Fact]
    public async Task A_download_that_is_not_a_web_address_is_refused_before_it_reaches_the_browser()
    {
        var channel = new FakeChannel();
        var answer = await Tools(channel).Download("file:///C:/Users/me/secret.txt");

        Assert.Contains("browser.bad_url", answer);
        Assert.Empty(channel.Sent);
    }

    [Fact]
    public async Task Scrolling_and_hovering_are_reads_and_a_selector_that_matches_nothing_says_so()
    {
        var channel = new FakeChannel { Reply = BrowserReply.Ok(new { scrolled = true, to = 900, atEnd = false }) };
        await Tools(channel).Scroll(by: 900);
        Assert.Equal("scroll", channel.Sent.Single().Action);
        Assert.Equal(900, channel.Sent.Single().Arguments!.Value.GetProperty("by").GetInt32());

        var missing = new FakeChannel
        {
            Reply = BrowserReply.Ok(new { hovered = false, reason = "nothing on the page matches that selector" })
        };
        var answer = await Tools(missing).Hover("#menu");
        Assert.Contains("browser.not_found", answer);
        Assert.False(ToolCatalog.Find("browser.scroll")!.Mutating);
        Assert.False(ToolCatalog.Find("browser.hover")!.Mutating);
    }

    /// A wait that found the element answers with what it saw; a wait that ran out is an error that says how long it
    /// waited. Reporting the second as success is the failure this tool exists to prevent - an agent told "ok" goes on
    /// to read a page that never had the element.
    [Fact]
    public async Task Waiting_answers_with_what_it_saw_and_a_wait_that_ran_out_is_an_error()
    {
        var found = new FakeChannel { Reply = BrowserReply.Ok(new { found = true, visible = true, usable = true, tag = "div", waitedMs = 750 }) };
        var answer = await Tools(found).Wait("#late", timeoutMs: 5000);
        Assert.Contains("\"waitedMs\":750", answer);
        Assert.Equal("wait", found.Sent.Single().Action);
        Assert.Equal(5000, found.Sent.Single().Arguments!.Value.GetProperty("timeoutMs").GetInt32());
        Assert.False(ToolCatalog.Find("browser.wait")!.Mutating);

        var missed = new FakeChannel
        {
            Reply = BrowserReply.Ok(new { found = false, waitedMs = 5000, reason = "nothing matched that selector before the wait ran out" })
        };
        var refused = await Tools(missed).Wait("#never", timeoutMs: 5000);
        Assert.Contains("browser.not_found", refused);
        Assert.Contains("waited 5000ms", refused);
    }

    /// A page whose content lives in an iframe is a page that reads as empty until you look inside it. The frame id
    /// travels on every action that can be given one, so "which document" is never guessed.
    [Fact]
    public async Task Frames_are_listed_and_every_action_can_be_sent_into_one()
    {
        var channel = new FakeChannel
        {
            Reply = BrowserReply.Ok(new { tabId = 7, frames = new[] { new { frameId = 0, url = "https://example.com/", title = "Example", textLength = 12, top = true } } })
        };
        var listed = await Tools(channel).Frames();
        Assert.Contains("\"frameId\":0", listed);
        Assert.Equal("frames", channel.Sent.Single().Action);
        Assert.False(ToolCatalog.Find("browser.frames")!.Mutating);

        var framed = new FakeChannel { Reply = BrowserReply.Ok(new { clicked = true, changed = true, tag = "button" }) };
        await Tools(framed).Click("#pay", tabId: 7, frame: 3);
        Assert.Equal(3, framed.Sent.Single().Arguments!.Value.GetProperty("frame").GetInt32());

        var read = new FakeChannel { Reply = BrowserReply.Ok(new { text = "inside the frame", title = "f", url = "u" }) };
        await Tools(read).Read(tabId: 7, frame: 2);
        Assert.Equal(2, read.Sent.Single().Arguments!.Value.GetProperty("frame").GetInt32());

        var typed = new FakeChannel { Reply = BrowserReply.Ok(new { typed = true, tag = "input" }) };
        await Tools(typed).Type("#card", "4111", tabId: 7, frame: 4);
        Assert.Equal(4, typed.Sent.Single().Arguments!.Value.GetProperty("frame").GetInt32());

        var waited = new FakeChannel { Reply = BrowserReply.Ok(new { found = true, waitedMs = 10 }) };
        await Tools(waited).Wait("#done", 1000, true, 7, 5);
        Assert.Equal(5, waited.Sent.Single().Arguments!.Value.GetProperty("frame").GetInt32());

        var text = new FakeChannel { Reply = BrowserReply.Ok(new { text = "frame words", source = "body" }) };
        await Tools(text).Text(null, 7, 6);
        Assert.Equal(6, text.Sent.Single().Arguments!.Value.GetProperty("frame").GetInt32());
    }

    /// The readable text is the page's words without its furniture, and a selector that matched nothing says so rather
    /// than answering an empty string - which would read as a page with no text on it.
    [Fact]
    public async Task Reading_the_text_says_which_root_it_read_and_a_missing_selector_is_an_error()
    {
        var channel = new FakeChannel
        {
            Reply = BrowserReply.Ok(new { text = "The article's first paragraph.", source = "article", words = 4, chars = 29 })
        };
        var answer = await Tools(channel).Text();
        Assert.Contains("first paragraph", answer);
        Assert.Equal("text", channel.Sent.Single().Action);
        Assert.False(ToolCatalog.Find("browser.text")!.Mutating);

        var missing = new FakeChannel
        {
            Reply = BrowserReply.Ok(new { text = "", source = "nothing", reason = "nothing on the page matches that selector" })
        };
        var refused = await Tools(missing).Text("#gone");
        Assert.Contains("browser.not_found", refused);
    }
}
