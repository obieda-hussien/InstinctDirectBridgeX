using Bridge.Core.Data;

namespace Bridge.Mcp.Security;

/// <summary>
/// One explicit switch for administrator operations: the answer to "may this machine do admin things
/// right now", visible in the dashboard and changeable without a restart.
///
/// The default is enabled, because that is what the bridge did before this existed and silently removing a
/// capability is its own kind of surprise. What changes is that the state is a named setting the owner can
/// see and flip: when it is off, every tool that needs elevation is refused with that reason, and the
/// refusal is journalled like any other denial.
///
/// UAC remains the second gate. This switch decides whether the bridge may ask at all; Windows still asks
/// the owner before anything runs elevated.
/// </summary>
public sealed class ElevationGate
{
    public const string SettingKey = "elevation.enabled";

    private readonly BridgeDatabase _db;

    public ElevationGate(BridgeDatabase db) => _db = db;

    /// <summary>True unless the owner switched it off. A missing or unreadable row means enabled.</summary>
    public bool IsEnabled()
    {
        try
        {
            using var conn = _db.Open();
            var rows = Sql.Query(conn,
                "SELECT value FROM settings WHERE key = $key LIMIT 1",
                r => r.GetString("value"), ("$key", SettingKey));
            if (rows.Count == 0) return true;
            return !string.Equals(rows[0], "false", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>Writes the switch and returns what it was before, so the caller can journal the change.</summary>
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
}
