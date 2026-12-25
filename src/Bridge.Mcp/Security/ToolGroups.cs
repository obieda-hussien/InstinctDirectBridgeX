using Bridge.Core.Data;
using Bridge.Core.Domain;
using Bridge.Mcp.Runtime;

namespace Bridge.Mcp.Security;

/// <summary>
/// Permissions one group at a time, so the owner can turn off "shell" without turning off "files".
///
/// The group is the tool's own category - the same word the tools list already uses - because a second
/// taxonomy would drift from the first within a month. Turning a group off refuses its tools by name; it never
/// turns anything on, and the per-tool table is consulted first, so the two can only subtract.
/// </summary>
public static class ToolGroups
{
    public static string GroupOf(string toolName) =>
        (ToolCatalog.Find(toolName)?.Category ?? ToolCategory.Bridge).ToString().ToLowerInvariant();

    public static IReadOnlyList<string> All { get; } = Enum.GetValues<ToolCategory>()
        .Select(category => category.ToString().ToLowerInvariant())
        .ToList();

    /// <summary>A group with no row is on: an install from before this table must not lose its tools.</summary>
    public static bool IsAllowed(BridgeDatabase db, string profile, string group)
    {
        try
        {
            using var conn = db.Open();
            // A list, not a scalar: the scalar readers answer "nothing" and "zero" the same way, and for a
            // permission switch those are opposite answers.
            var rows = Sql.Query(conn,
                "SELECT allowed FROM tool_group_permission WHERE profile_id = $p AND group_name = $g;",
                r => r.GetInt64(r.GetOrdinal("allowed")),
                ("$p", profile), ("$g", group));
            if (rows.Count == 0) return true;
            return rows[0] != 0;
        }
        catch (Exception)
        {
            // A database that cannot answer must not silently widen access, but it must not silently narrow it
            // either: the per-tool table is still the authority, and it is checked after this.
            return true;
        }
    }

    public static void SetAllowed(BridgeDatabase db, string profile, string group, bool allowed)
    {
        using var conn = db.Open();
        // Update first, insert only when nothing was there: two statements rather than an upsert, because the
        // one place this is written is here and the plain form is the one every SQLite version understands.
        var changed = Sql.Exec(conn,
            "UPDATE tool_group_permission SET allowed = $a WHERE profile_id = $p AND group_name = $g;",
            ("$a", allowed ? 1 : 0), ("$p", profile), ("$g", group));
        if (changed == 0)
            Sql.Exec(conn,
                "INSERT INTO tool_group_permission (profile_id, group_name, allowed) VALUES ($p, $g, $a);",
                ("$p", profile), ("$g", group), ("$a", allowed ? 1 : 0));
    }
}
