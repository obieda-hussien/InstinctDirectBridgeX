using System.Security.Cryptography;
using System.Text;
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

    /// <summary>The key that signs the head of the chain. Without it a chain can be recomputed by whoever
    /// edited it, which is the difference between a checksum and evidence.</summary>
    private byte[]? _key;

    /// <summary>Serialises "read the last hash, write the next row": two writers that both read the same
    /// previous hash would fork the chain, and a fork looks exactly like tampering.</summary>
    private readonly object _chain = new();

    public const string Genesis = "0000000000000000000000000000000000000000000000000000000000000000";

    public void SignWith(byte[] key) => _key = key;

    public long Record(string actor, string action, string decision, string? toolName = null, string? target = null,
        string detail = "", string? correlationId = null, string? argsHash = null)
    {
        var ts = DateTimeOffset.UtcNow.ToString("O");
        try
        {
            using var conn = _db.Open();
            lock (_chain)
            {
                var previous = Sql.ScalarString(conn,
                    "SELECT row_hash FROM audit_event WHERE row_hash IS NOT NULL ORDER BY id DESC LIMIT 1;") ?? Genesis;
                var rowHash = Hash(previous, ts, actor, action, toolName, target, decision, detail, correlationId, argsHash);
                Sql.Exec(conn, """
                    INSERT INTO audit_event (ts, actor, action, tool_name, target, decision, detail, correlation_id, args_hash,
                                             prev_hash, row_hash)
                    VALUES ($ts, $actor, $action, $tool, $target, $decision, $detail, $corr, $hash, $prev, $row)
                    """,
                    ("$ts", ts), ("$actor", actor), ("$action", action), ("$tool", toolName), ("$target", target),
                    ("$decision", decision), ("$detail", detail), ("$corr", correlationId), ("$hash", argsHash),
                    ("$prev", previous), ("$row", rowHash));
                var id = Sql.ScalarLong(conn, "SELECT last_insert_rowid();");
                RememberHead(id, rowHash);
                return id;
            }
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

    /// <summary>How many rows the journal holds. The log page returns a tail, and a reader has to be able to tell
    /// whether the fifty rows in front of them are the whole journal or the newest fifty of something longer.</summary>
    public long Count()
    {
        using var conn = _db.Open();
        return Sql.ScalarLong(conn, "SELECT COUNT(*) FROM audit_event;");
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

    /// <summary>
    /// Recomputes the chain and says where it breaks.
    ///
    /// Three things are checked: every row's hash matches its own fields and the hash before it (an edit), the
    /// ids have no holes (a deletion), and the head the host last signed still matches (a rewrite of the whole
    /// tail by someone who had the database but not the key).
    /// </summary>
    public AuditChainReport Verify()
    {
        using var conn = _db.Open();
        var rows = Sql.Query(conn, """
            SELECT id, ts, actor, action, tool_name, target, decision, detail, correlation_id, args_hash, prev_hash, row_hash
            FROM audit_event ORDER BY id
            """, r => new AuditRow(
                r.GetInt64(r.GetOrdinal("id")),
                r.GetString(r.GetOrdinal("ts")),
                r.GetString(r.GetOrdinal("actor")),
                r.GetString(r.GetOrdinal("action")),
                r.GetStringOrNull("tool_name"),
                r.GetStringOrNull("target"),
                r.GetString(r.GetOrdinal("decision")),
                r.GetString(r.GetOrdinal("detail")),
                r.GetStringOrNull("correlation_id"),
                r.GetStringOrNull("args_hash"),
                r.GetStringOrNull("prev_hash"),
                r.GetStringOrNull("row_hash")));

        long? previousId = null;
        var expectedPrev = Genesis;
        var chained = 0;
        long? lastId = null;
        string? lastHash = null;
        foreach (var row in rows)
        {
            if (previousId is not null && row.Id != previousId + 1)
                return new AuditChainReport(false, chained, row.Id, "a row is missing between " + previousId + " and " + row.Id);
            previousId = row.Id;
            // A row from before the chain existed has no hashes. The chain starts at the first one that does,
            // and verification says how many rows it could actually check.
            if (row.RowHash is null)
            {
                expectedPrev = Genesis;
                continue;
            }
            if (!string.Equals(row.PrevHash, expectedPrev, StringComparison.Ordinal))
                return new AuditChainReport(false, chained, row.Id, "the row does not point at the row before it");
            var recomputed = Hash(row.PrevHash!, row.Ts, row.Actor, row.Action, row.ToolName, row.Target,
                row.Decision, row.Detail, row.CorrelationId, row.ArgsHash);
            if (!string.Equals(recomputed, row.RowHash, StringComparison.Ordinal))
                return new AuditChainReport(false, chained, row.Id, "the row's contents do not match its hash");
            expectedPrev = row.RowHash;
            chained++;
            lastId = row.Id;
            lastHash = row.RowHash;
        }

        if (_key is not null && lastId is not null && lastHash is not null)
        {
            var head = ReadHead();
            if (head is not null && (head.Value.Id != lastId || !string.Equals(head.Value.Hash, lastHash, StringComparison.Ordinal)))
                return new AuditChainReport(false, chained, lastId, "the journal no longer ends where the host signed it");
            if (head is not null && !string.Equals(head.Value.Mac, Mac(lastId.Value, lastHash), StringComparison.Ordinal))
                return new AuditChainReport(false, chained, lastId, "the signed head does not match this machine's key");
        }
        return new AuditChainReport(true, chained, null, "");
    }

    public sealed record AuditRow(long Id, string Ts, string Actor, string Action, string? ToolName, string? Target,
        string Decision, string Detail, string? CorrelationId, string? ArgsHash, string? PrevHash, string? RowHash);

    /// <summary>What verification found. `Checked` is how many rows it could actually walk, not how many exist.</summary>
    public sealed record AuditChainReport(bool Ok, int Checked, long? BrokenAt, string Reason);

    private string Hash(string previous, string ts, string actor, string action, string? tool, string? target,
        string decision, string detail, string? correlationId, string? argsHash)
    {
        var text = string.Join("\u001f", previous, ts, actor, action, tool ?? "", target ?? "", decision,
            detail, correlationId ?? "", argsHash ?? "");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private string Mac(long id, string hash) =>
        Convert.ToHexString(HMACSHA256.HashData(_key!, Encoding.UTF8.GetBytes(id + ":" + hash))).ToLowerInvariant();

    private string HeadPath => Path.Combine(Path.GetDirectoryName(_db.DatabasePath) ?? ".", "secrets", "audit.head");

    private void RememberHead(long id, string hash)
    {
        if (_key is null) return;
        try
        {
            var path = HeadPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, id + "\n" + hash + "\n" + Mac(id, hash));
        }
        catch (Exception error)
        {
            _logger.LogWarning(error, "the audit head could not be written; verification will fall back to the chain alone");
        }
    }

    private (long Id, string Hash, string Mac)? ReadHead()
    {
        try
        {
            var path = HeadPath;
            if (!File.Exists(path)) return null;
            var lines = File.ReadAllLines(path);
            if (lines.Length < 3 || !long.TryParse(lines[0], out var id)) return null;
            return (id, lines[1], lines[2]);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public string? LastTimestamp()
    {
        using var conn = _db.Open();
        return Sql.ScalarString(conn, "SELECT ts FROM audit_event ORDER BY id DESC LIMIT 1;");
    }
}
