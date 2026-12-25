using Bridge.Core.Data;
using Bridge.Core.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The journal is what the owner reads when he wants to know what happened. A journal that can be edited
/// quietly answers a different question, so each row now chains to the one before it and the head is signed.
/// These tests break it three ways and expect each break to be named.
/// </summary>
public class AuditChainTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "auditchain-" + Guid.NewGuid().ToString("N"));
    private readonly BridgeDatabase _db;
    private readonly AuditJournal _journal;

    public AuditChainTests()
    {
        Directory.CreateDirectory(_directory);
        _db = new BridgeDatabase(Path.Combine(_directory, "bridge.db"));
        _db.Migrate(_ => { });
        _journal = new AuditJournal(_db, NullLogger<AuditJournal>.Instance);
        _journal.SignWith(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    private void WriteRows(int count)
    {
        for (var i = 0; i < count; i++)
            _journal.Record("client:test", "tool_call", "ok", "desktop.list_windows", detail: "row " + i);
    }

    [Fact]
    public void An_untouched_journal_verifies()
    {
        WriteRows(5);
        var report = _journal.Verify();
        Assert.True(report.Ok, report.Reason);
        Assert.Equal(5, report.Checked);
        Assert.Null(report.BrokenAt);
    }

    [Fact]
    public void An_edited_row_is_found_and_named()
    {
        WriteRows(5);
        using (var conn = _db.Open())
            Sql.Exec(conn, "UPDATE audit_event SET detail = 'something else' WHERE id = 3;");

        var report = _journal.Verify();

        Assert.False(report.Ok);
        Assert.Equal(3, report.BrokenAt);
        Assert.Contains("hash", report.Reason);
    }

    [Fact]
    public void A_deleted_row_leaves_a_hole_that_is_found()
    {
        WriteRows(5);
        using (var conn = _db.Open())
            Sql.Exec(conn, "DELETE FROM audit_event WHERE id = 4;");

        var report = _journal.Verify();

        Assert.False(report.Ok);
        Assert.Equal(5, report.BrokenAt);
        Assert.Contains("missing", report.Reason);
    }

    [Fact]
    public void A_rewritten_tail_does_not_match_the_signed_head()
    {
        WriteRows(3);
        // An attacker with the database but not the key: rewrite a row and recompute every hash after it, the
        // way a checksum-only chain would allow.
        using (var conn = _db.Open())
        {
            Sql.Exec(conn, "UPDATE audit_event SET detail = 'rewritten' WHERE id = 2;");
            var rows = Sql.Query(conn,
                "SELECT id, ts, actor, action, tool_name, target, decision, detail, correlation_id, args_hash, prev_hash FROM audit_event ORDER BY id;",
                r => (Id: r.GetInt64(r.GetOrdinal("id")), Ts: r.GetString(r.GetOrdinal("ts")),
                      Actor: r.GetString(r.GetOrdinal("actor")), Action: r.GetString(r.GetOrdinal("action")),
                      Tool: r.GetStringOrNull("tool_name"), Target: r.GetStringOrNull("target"),
                      Decision: r.GetString(r.GetOrdinal("decision")), Detail: r.GetString(r.GetOrdinal("detail")),
                      Corr: r.GetStringOrNull("correlation_id"), Args: r.GetStringOrNull("args_hash"),
                      Prev: r.GetStringOrNull("prev_hash")));
            var previous = AuditJournal.Genesis;
            foreach (var row in rows)
            {
                var text = string.Join("\u001f", previous, row.Ts, row.Actor, row.Action, row.Tool ?? "", row.Target ?? "",
                    row.Decision, row.Detail, row.Corr ?? "", row.Args ?? "");
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
                Sql.Exec(conn, "UPDATE audit_event SET prev_hash = $p, row_hash = $r WHERE id = $id;",
                    ("$p", previous), ("$r", hash), ("$id", row.Id));
                previous = hash;
            }
        }

        var report = _journal.Verify();

        // The chain itself is consistent now - that is exactly what a checksum-only journal would miss - and
        // the signed head is what catches it.
        Assert.False(report.Ok);
        Assert.Contains("signed", report.Reason);
    }

    [Fact]
    public void Rows_written_before_the_chain_are_reported_as_unchecked_not_as_a_break()
    {
        using (var conn = _db.Open())
            Sql.Exec(conn, """
                INSERT INTO audit_event (ts, actor, action, decision, detail)
                VALUES ('2026-12-24T10:00:00Z', 'client:old', 'tool_call', 'ok', 'from before the chain');
                """);
        WriteRows(2);

        var report = _journal.Verify();

        Assert.True(report.Ok, report.Reason);
        // Two chained rows, not three: the older row has no hash and is honestly counted as unchecked.
        Assert.Equal(2, report.Checked);
    }
}
