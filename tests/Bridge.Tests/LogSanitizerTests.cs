using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Domain;
using Bridge.Core.Logging;
using Bridge.Mcp.Admin;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// What a phone is allowed to read. The page is sealed to the phone's key since 1.3.0, which stops a
/// provider reading it in transit - it does not stop the bridge from putting a full path, a command line
/// or a token on a screen that lives in someone's pocket. This is the one place that decides, so the page,
/// the JSON and any later reader cannot each invent their own answer.
/// </summary>
public sealed class LogSanitizerTests
{
    [Fact]
    public void A_full_path_becomes_the_file_name()
    {
        Assert.Equal("budget.xlsx", LogSanitizer.Line(@"C:\Users\abdul\Documents\secret\budget.xlsx"));
        Assert.Equal("notes.txt", LogSanitizer.Line("/home/abdul/notes.txt"));
        // A path in the middle of a sentence keeps the sentence.
        Assert.Equal("wrote budget.xlsx ok", LogSanitizer.Line(@"wrote C:\Users\abdul\Documents\budget.xlsx ok"));
    }

    [Fact]
    public void A_line_that_mentions_a_credential_is_not_shown_at_all()
    {
        Assert.Equal("", LogSanitizer.Line("password=hunter2"));
        Assert.Equal("", LogSanitizer.Line("Authorization: Bearer abc.def.ghi"));
        Assert.Equal("", LogSanitizer.Line("refresh_token stored"));
        Assert.Equal("", LogSanitizer.Line("client_secret rotated"));
        // A directory called secret is a directory, not a credential.
        Assert.Equal("budget.xlsx", LogSanitizer.Line(@"C:\Users\abdul\secret\budget.xlsx"));
    }

    [Fact]
    public void Something_shaped_like_a_key_is_masked_even_without_the_word()
    {
        var hex = LogSanitizer.Line("paired with 544c9df3db8c0f7a9b1c2d3e4f5a6b7c");
        Assert.DoesNotContain("544c9df3db8c0f7a9b1c2d3e4f5a6b7c", hex);
        Assert.Contains("[redacted]", hex);

        var jwt = LogSanitizer.Line("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0In0.c2lnbmF0dXJl"); // secrets: allow jwt
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", jwt);
    }

    [Fact]
    public void A_url_keeps_its_address_and_loses_what_was_asked_for()
    {
        var line = LogSanitizer.Line("fetched https://bridge.example/m/state.json?code=ABCD2345 now");
        Assert.Contains("https://bridge.example/...", line);
        Assert.DoesNotContain("state.json", line);
        Assert.DoesNotContain("ABCD2345", line);
    }

    [Fact]
    public void Ordinary_text_is_left_alone()
    {
        Assert.Equal("filesystem.write_text allowed: wrote the report",
            LogSanitizer.Line("filesystem.write_text allowed: wrote the report"));
        // A long word that is not key-shaped survives: redacting everything long would make the page useless.
        Assert.Equal("confirmation gate waiting for the owner",
            LogSanitizer.Line("confirmation gate waiting for the owner"));
    }

    [Fact]
    public void Nothing_it_returns_can_be_a_path_or_a_secret()
    {
        var samples = new[]
        {
            @"C:\Users\abdul\AppData\Local\InstinctBridgeX\dashboard.token",
            "/etc/shadow",
            "Bearer 9f8e7d6c5b4a39281706f5e4d3c2b1a0",
            "token=abcdef0123456789abcdef0123456789"
        };
        foreach (var sample in samples)
        {
            var shown = LogSanitizer.Line(sample);
            Assert.DoesNotContain("abdul", shown);
            // The file name may survive; the directory it lives in may not.
            Assert.DoesNotContain("/etc/", shown);
            Assert.DoesNotContain("9f8e7d6c5b4a39281706f5e4d3c2b1a0", shown);
            Assert.DoesNotContain("abcdef0123456789abcdef0123456789", shown);
        }
    }
}

/// <summary>
/// The projection the phone shows: a task's steps and the last lines it wrote. Read-only by construction -
/// it opens the database and the journal and returns text - and sanitized by the one function above.
/// </summary>
public sealed class ProgressProjectionTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "bridge-progress-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly BridgeDatabase _db;
    private readonly AuditJournal _audit;

    public ProgressProjectionTests()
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

    private void Task(string id, string state, string tool)
    {
        using var conn = _db.Open();
        Sql.Exec(conn, """
            INSERT INTO task (id, created_at, updated_at, state, tool_name, arguments_json)
            VALUES ($id, $now, $now, $state, $tool, '{}')
            """,
            ("$id", id), ("$now", DateTimeOffset.UtcNow.ToString("O")), ("$state", state), ("$tool", tool));
    }

    private void Step(string taskId, int seq, string name, string state)
    {
        using var conn = _db.Open();
        Sql.Exec(conn, """
            INSERT INTO task_step (task_id, seq, name, state, started_at)
            VALUES ($id, $seq, $name, $state, $now)
            """,
            ("$id", taskId), ("$seq", seq), ("$name", name), ("$state", state),
            ("$now", DateTimeOffset.UtcNow.ToString("O")));
    }

    [Fact]
    public void The_phone_sees_the_running_task_its_steps_and_its_lines()
    {
        Task("task-1", "running", "filesystem.write_text");
        Step("task-1", 1, "check the profile", "done");
        Step("task-1", 2, "write the report", "running");
        _audit.Record("tool", "filesystem.write_text", "allowed", toolName: "filesystem.write_text",
            target: @"C:\Users\abdul\secret\report.md",
            detail: "wrote C:\\Users\\abdul\\secret\\report.md for 544c9df3db8c0f7a9b1c2d3e4f5a6b7c",
            correlationId: "task-1");

        var rows = ProgressProjection.Recent(_db, _audit);

        var task = Assert.Single(rows);
        Assert.Equal("task-1", task.Id);
        Assert.Equal("running", task.State);
        Assert.Equal(2, task.Steps.Count);
        Assert.Equal("write the report", task.Steps[1].Name);
        Assert.Equal("running", task.Steps[1].State);

        var text = string.Join(" | ", task.Log);
        Assert.Contains("report.md", text);                       // the file is named
        Assert.DoesNotContain("abdul", text);                     // the path is not
        Assert.DoesNotContain("544c9df3db8c0f7a9b1c2d3e4f5a6b7c", text);
    }

    [Fact]
    public void It_reads_and_never_writes()
    {
        Task("task-2", "succeeded", "shell.run");
        _audit.Record("tool", "shell.run", "allowed", toolName: "shell.run", detail: "ran", correlationId: "task-2");

        var before = ProgressProjection.Recent(_db, _audit);
        var after = ProgressProjection.Recent(_db, _audit);

        Assert.Equal(before.Count, after.Count);
        using var conn = _db.Open();
        // Nothing was appended to the journal by reading it, and the task is still where it was.
        Assert.Equal(1, Sql.ScalarLong(conn, "SELECT COUNT(*) FROM audit_event;"));
        Assert.Equal("succeeded", Sql.Query(conn, "SELECT state FROM task WHERE id = 'task-2'", r => r.GetString(0))[0]);
    }
}
