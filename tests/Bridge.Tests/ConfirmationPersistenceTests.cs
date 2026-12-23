using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Logging;
using Bridge.Mcp.Security;
using Bridge.Mcp.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// A request waiting for the owner used to live only in memory: a restart forgot it, and nothing outside
/// the running process could say what was waiting. The row is the record now, and this is what proves it -
/// a second gate on the same database sees the request the first one created, and the tool that reads it
/// returns it without a path.
/// </summary>
public sealed class ConfirmationPersistenceTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "bridge-confirmdb-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly BridgeDatabase _db;
    private readonly AuditJournal _audit;

    public ConfirmationPersistenceTests()
    {
        Directory.CreateDirectory(_directory);
        _db = new BridgeDatabase(BridgePaths.DatabasePath(_directory));
        _db.Migrate();
        _audit = new AuditJournal(_db, NullLogger<AuditJournal>.Instance);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_directory, true); } catch { }
    }

    [Fact]
    public void A_waiting_request_survives_the_process_that_created_it()
    {
        var first = new ConfirmationGate(_db);
        var created = first.Create("filesystem.write_text", @"C:\Users\abdul\Documents\report.md", "hash-1", "a client");

        // A new gate is what a restart looks like: same database, empty memory.
        var second = new ConfirmationGate(_db);
        var rows = second.Recent();

        var row = Assert.Single(rows);
        Assert.Equal(created.Id, row.Id);
        Assert.Equal("pending", row.State);
        Assert.Equal("filesystem.write_text", row.Tool);
        Assert.Equal("hash-1", row.ArgsHash);
        Assert.True(row.ExpiresAt > DateTimeOffset.UtcNow);
    }

    [Fact]
    public void An_answer_is_written_down_too()
    {
        var gate = new ConfirmationGate(_db);
        var created = gate.Create("filesystem.delete", "/tmp/notes.txt", "hash-2", null);
        Assert.NotNull(gate.Approve(created.Id));

        var row = Assert.Single(new ConfirmationGate(_db).Recent());
        Assert.Equal("approved", row.State);
    }

    [Fact]
    public void The_tool_lists_what_is_waiting_and_shows_no_path()
    {
        var gate = new ConfirmationGate(_db);
        gate.Create("filesystem.write_text", @"C:\Users\abdul\secret\report.md", "hash-3", "client");

        var json = new ConfirmationTools(gate, _audit).Pending();
        using var document = JsonDocument.Parse(json);
        // Every tool answers inside the same envelope, so a caller reads one shape whatever it called.
        var root = document.RootElement.GetProperty("data");

        Assert.Equal(1, root.GetProperty("count").GetInt32());
        var item = root.GetProperty("waiting")[0];
        Assert.Equal("filesystem.write_text", item.GetProperty("tool").GetString());
        Assert.Equal("report.md", item.GetProperty("target").GetString());
        Assert.DoesNotContain("abdul", json);
        Assert.DoesNotContain("C:\\\\", json);
        // The nonce is what the phone signs; a session has no business reading it.
        Assert.DoesNotContain("nonce", json);
    }

    [Fact]
    public void Reading_the_list_does_not_decide_anything()
    {
        var gate = new ConfirmationGate(_db);
        var created = gate.Create("filesystem.delete", "/tmp/a.txt", "hash-4", null);

        new ConfirmationTools(gate, _audit).Pending();
        new ConfirmationTools(gate, _audit).Pending();

        Assert.Equal("pending", Assert.Single(gate.Recent()).State);
        Assert.NotNull(gate.Find(created.Id));
    }
}
