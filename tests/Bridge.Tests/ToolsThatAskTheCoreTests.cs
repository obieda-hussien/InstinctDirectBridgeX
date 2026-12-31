using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Logging;
using Bridge.Core.Security;
using Bridge.Mcp.Core;
using Bridge.Mcp.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The tools whose store moved to the core, and the one thing that has to be true about them: they ask the core, and
/// what comes back is what the core said.
///
/// This exists because the first version of the queue port looked right and was not. It read the answer one level too
/// deep, found nothing, and quietly served the host's own copy instead - invisible, because both sides read the same
/// folder and answered the same thing. A test that names a value only the core could have produced is the difference
/// between a port and a claim of one.
/// </summary>
public sealed class ToolsThatAskTheCoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "tools-core-" + Guid.NewGuid().ToString("N"));
    private readonly BridgeDatabase _db;
    private readonly AuditJournal _audit;

    public ToolsThatAskTheCoreTests()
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

    private BridgeOptions Options() => new() { DataDirectory = _directory, DeviceName = "the machine" };

    [Fact]
    public void The_queue_is_read_from_the_core_when_there_is_one()
    {
        using var core = new StubCore("{\"ok\":true,\"data\":{\"pending\":1,\"from_the_owner\":true,\"commands\":[{\"id\":\"cmd-from-the-core\",\"state\":\"pending\"}]}}");
        var tools = new CommandTools(Options(), _audit, new CoreDoor(core.Url, "the-token"));

        var answer = tools.List();

        Assert.Equal("commands.list", core.Tool);
        Assert.Equal("the-token", core.Token);
        Assert.Contains("cmd-from-the-core", answer);
        // One envelope, and the data is an object. A quoted document inside the data would make every caller parse
        // twice, and the first version of this did exactly that.
        Assert.StartsWith("{\"ok\":true,\"data\":{\"pending\":1", answer);
    }

    [Fact]
    public void A_refusal_from_the_core_is_the_answer_and_not_a_reason_to_write_it_here()
    {
        // The second writer is the failure this port exists to remove, so a core that says no gets no host fallback.
        using var core = new StubCore("{\"ok\":false,\"error\":\"no command was waiting\"}");
        var tools = new CommandTools(Options(), _audit, new CoreDoor(core.Url, "the-token"));

        var answer = tools.Claim("cmd-1", "a session");

        Assert.Equal("commands.claim", core.Tool);
        Assert.Contains("\"ok\":false", answer);
        Assert.Contains("no command was waiting", answer);
    }

    [Fact]
    public void With_no_core_the_host_still_answers_from_its_own_queue()
    {
        var tools = new CommandTools(Options(), _audit, new CoreDoor("", ""));

        var answer = tools.List();

        Assert.Contains("\"ok\":true", answer);
        Assert.Contains("\"data\":{\"pending\":0", answer);
    }

    [Fact]
    public void An_answer_the_door_cannot_read_fails_loudly_instead_of_being_served_from_the_host()
    {
        // The shape that cost a phone instruction: the core was asked, the core did the work, and the answer could not be
        // read - so the host answered from its own copy and reported nothing waiting. A core that says ok with nothing in
        // it is now a failure the caller can see, and the host's own queue is not touched.
        MobileCommandStore.Add(_directory, "how much space is left on C:", "the phone", DateTimeOffset.UtcNow);
        using var core = new StubCore("{\"ok\":true}");
        var tools = new CommandTools(Options(), _audit, new CoreDoor(core.Url, "the-token"));

        var answer = tools.Claim(null, "a session");

        Assert.Equal("commands.claim", core.Tool);
        Assert.Contains("\"ok\":false", answer);
        Assert.Contains("nothing this door could read", answer);
        Assert.DoesNotContain("claimed", answer);
        Assert.Single(MobileCommandStore.Waiting(_directory));
    }

    [Fact]
    public void A_core_that_is_not_answering_is_a_failure_and_not_a_reason_to_claim_it_here()
    {
        // Same rule, the other way a call goes wrong: a configured door that nobody is behind. The instruction stays
        // waiting for a core that can answer, rather than being taken by a path that would never write the answer back.
        MobileCommandStore.Add(_directory, "how much space is left on C:", "the phone", DateTimeOffset.UtcNow);
        var port = StubCore.FreePort();
        var tools = new CommandTools(Options(), _audit, new CoreDoor("http://127.0.0.1:" + port, "the-token"));

        var answer = tools.Claim(null, "a session");

        Assert.Contains("\"ok\":false", answer);
        Assert.Single(MobileCommandStore.Waiting(_directory));
    }

    [Fact]
    public void The_notes_are_read_and_marked_by_the_core_in_one_call()
    {
        using var core = new StubCore("{\"ok\":true,\"data\":{\"count\":1,\"kind\":\"notes from the owner, not commands\",\"notes\":[{\"id\":\"note-from-the-core\",\"text\":\"the build is red\"}]}}");
        var tools = new NotesTools(Options(), _audit, new CoreDoor(core.Url, "the-token"));

        var answer = tools.Read();

        Assert.Equal("notes.read", core.Tool);
        Assert.Equal(1, core.Calls);
        Assert.Contains("note-from-the-core", answer);
        Assert.Contains("the build is red", answer);
    }
}
