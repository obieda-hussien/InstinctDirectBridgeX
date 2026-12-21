using Bridge.Core.Data;
using Bridge.Core.Domain;
using Microsoft.Extensions.Logging;

namespace Bridge.Core.Logging;

/// <summary>Every authorization decision and every tool execution lands here, in SQLite, append-only.</summary>
public sealed class AuditJournal
{
    private readonly BridgeDatabase _db;
    private readonly ILogger<AuditJournal> _logger;

    public AuditJournal(BridgeDatabase db, ILogger<AuditJournal> logger)
    {
        _db = db;
        _logger = logger;
    }

    public long Record(string actor, string action, string decision, string? toolName = null, string? target = null,
        string detail = "", string? correlationId = null, string? argsHash = null)
    {
        var ts = DateTimeOffset.UtcNow.ToString("O");
        try
        {
            using var conn = _db.Open();
            Sql.Exec(conn, """
                INSERT INTO audit_event (ts, actor, action, tool_name, target, decision, detail, correlation_id, args_hash)
                VALUES ($ts, $actor, $action, $tool, $target, $decision, $detail, $corr, $hash)
                """,
                ("$ts", ts), ("$actor", actor), ("$action", action), ("$tool", toolName), ("$target", target),
                ("$decision", decision), ("$detail", detail), ("$corr", correlationId), ("$hash", argsHash));
            return Sql.ScalarLong(conn, "SELECT last_insert_rowid();");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "audit write failed for {Action}/{Tool}", action, toolName);
            return -1;
        }
        finally
        {
            _logger.LogInformation("audit {Actor} {Action} {Tool} {Decision} {Detail}", actor, action, toolName, decision, detail);
        }
    }

    public IReadOnlyList<AuditEvent> Tail(int limit = 200)
    {
        using var conn = _db.Open();
        return Sql.Query(conn, "SELECT * FROM audit_event ORDER BY id DESC LIMIT $limit", r => new AuditEvent(
            r.GetInt64(r.GetOrdinal("id")),
            DateTimeOffset.Parse(r.GetString(r.GetOrdinal("ts"))),
            r.GetString(r.GetOrdinal("actor")),
            r.GetString(r.GetOrdinal("action")),
            r.GetStringOrNull("tool_name"),
            r.GetStringOrNull("target"),
            r.GetString(r.GetOrdinal("decision")),
            r.GetString(r.GetOrdinal("detail")),
            r.GetStringOrNull("correlation_id")), ("$limit", limit));
    }

    public string? LastTimestamp()
    {
        using var conn = _db.Open();
        return Sql.ScalarString(conn, "SELECT ts FROM audit_event ORDER BY id DESC LIMIT 1;");
    }
}
