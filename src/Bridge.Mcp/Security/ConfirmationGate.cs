using System.Collections.Concurrent;
using Bridge.Core.Data;

namespace Bridge.Mcp.Security;

/// <summary>
/// A change to the machine waits for the owner, once, on the machine itself.
///
/// The elevation switch decides whether the bridge may do administrator things at all. This gate is the
/// narrower question a delete or a write asks: this exact call, right now, by this client. The first
/// attempt is refused with an id and journalled; the owner approves or declines it in the dashboard, which
/// only runs on the machine; the client retries the same call and it runs.
///
/// The approval is bound to the call, not to the tool: tool name, named target and the arguments hash all
/// have to match. An approval for deleting one file cannot be spent on deleting another, and it is spent
/// once. Nothing about the decision travels through the model, so a client cannot approve itself by
/// echoing a value it was handed.
/// </summary>
public sealed class ConfirmationGate
{
    public const string SettingKey = "confirmation.enabled";

    /// <summary>How long a request waits for the owner before it has to be asked again.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly BridgeDatabase _db;
    private readonly ConcurrentDictionary<string, Pending> _pending = new();

    public ConfirmationGate(BridgeDatabase db) => _db = db;

    /// <summary>
    /// Tools that change something the owner would notice if it went wrong: destruction, file writes,
    /// and settings that outlive the call. Driving the desktop (clicks, typing, launching an app) is the
    /// surface this bridge exists for and is journalled rather than confirmed.
    /// </summary>
    private static readonly string[] AlwaysConfirm =
    {
        "filesystem.write_text", "filesystem.move", "filesystem.copy", "filesystem.create_directory",
        "system.env_set", "system.env_set_machine",
        "network.port_map_add", "network.port_map_remove", "network.firewall",
        "ngrok.authtoken", "tunnel.start", "tunnel.stop"
    };

    public static bool NeedsConfirmation(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return false;
        if (DestructiveGate.IsDestructive(toolName)) return true;
        return AlwaysConfirm.Contains(toolName.Trim(), StringComparer.OrdinalIgnoreCase);
    }

    public static string[] CoveredTools() => AlwaysConfirm
        .Concat(new[] { "any tool whose name says delete, remove, kill, uninstall, wipe, purge, truncate, revoke, reset or terminate" })
        .ToArray();

    /// <summary>True unless the owner switched it off. A missing or unreadable row means on.</summary>
    public bool IsEnabled()
    {
        try
        {
            using var conn = _db.Open();
            var rows = Sql.Query(conn, "SELECT value FROM settings WHERE key = $key LIMIT 1",
                r => r.GetString(0), ("$key", SettingKey));
            if (rows.Count == 0) return true;
            return !string.Equals(rows[0], "false", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    public bool Set(bool enabled)
    {
        var previous = IsEnabled();
        using var conn = _db.Open();
        Sql.Exec(conn, """
            INSERT INTO settings (key, value, updated_at) VALUES ($key, $value, $ts)
            ON CONFLICT(key) DO UPDATE SET value = $value, updated_at = $ts
            """,
            ("$key", SettingKey),
            ("$value", enabled ? "true" : "false"),
            ("$ts", DateTimeOffset.UtcNow.ToString("O")));
        return previous;
    }

    /// <summary>Records a call that is waiting for the owner and returns it.</summary>
    public Pending Create(string tool, string? target, string? argsHash, string? client)
    {
        Prune();
        var entry = new Pending(
            Id: Guid.NewGuid().ToString("n")[..8],
            Tool: tool,
            Target: target,
            ArgsHash: argsHash,
            Client: client,
            CreatedAt: DateTimeOffset.UtcNow,
            ExpiresAt: DateTimeOffset.UtcNow + Lifetime,
            State: "pending");
        _pending[entry.Id] = entry;
        return entry;
    }

    public IReadOnlyList<Pending> Waiting()
    {
        Prune();
        return _pending.Values.Where(p => p.State == "pending").OrderBy(p => p.CreatedAt).ToList();
    }

    public Pending? Find(string id) => id is not null && _pending.TryGetValue(id, out var p) ? p : null;

    /// <summary>The owner said yes. The entry stays approved until the call comes back, once.</summary>
    public Pending? Approve(string id)
    {
        Prune();
        if (id is null || !_pending.TryGetValue(id, out var entry) || entry.State != "pending") return null;
        var approved = entry with { State = "approved" };
        _pending[id] = approved;
        return approved;
    }

    public Pending? Decline(string id)
    {
        Prune();
        if (id is null || !_pending.TryGetValue(id, out var entry) || entry.State != "pending") return null;
        var declined = entry with { State = "denied" };
        _pending[id] = declined;
        return declined;
    }

    /// <summary>
    /// True when this exact call has been approved and the approval is now spent. Tool, target and
    /// arguments hash must all match; anything else is a different call and needs its own answer.
    /// </summary>
    public bool Consume(string tool, string? target, string? argsHash, out Pending? entry)
    {
        entry = null;
        Prune();
        var match = _pending.Values.FirstOrDefault(p =>
            p.State == "approved"
            && string.Equals(p.Tool, tool, StringComparison.OrdinalIgnoreCase)
            && string.Equals(p.Target ?? "", target ?? "", StringComparison.Ordinal)
            && string.Equals(p.ArgsHash ?? "", argsHash ?? "", StringComparison.Ordinal));

        if (match is null) return false;
        _pending.TryRemove(match.Id, out _);
        entry = match;
        return true;
    }

    private void Prune()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, entry) in _pending)
            if (entry.ExpiresAt <= now) _pending.TryRemove(id, out _);
    }

    public sealed record Pending(string Id, string Tool, string? Target, string? ArgsHash, string? Client,
        DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, string State);
}
