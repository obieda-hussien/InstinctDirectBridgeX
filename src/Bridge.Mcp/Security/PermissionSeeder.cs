using Bridge.Core.Data;
using Bridge.Mcp.Runtime;

namespace Bridge.Mcp.Security;

/// <summary>Creates the three permission profiles and one authorization row per catalog tool.</summary>
public static class PermissionSeeder
{
    public static string Seed(BridgeDatabase db, string defaultProfile, string? activeProfile)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        using var conn = db.Open();
        using var tx = conn.BeginTransaction();

        foreach (var (name, level, description) in new[]
                 {
                     (ToolAuthorizer.Standard, 0, "Read and run as the signed-in user. No elevation, no machine-scope writes."),
                     (ToolAuthorizer.Elevated, 1, "Everything Standard allows plus audited elevation through the UAC helper."),
                     (ToolAuthorizer.OwnerFullTrust, 2, "No per-tool restriction. Intended for the machine owner only. Still fully audited.")
                 })
        {
            using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO permission_profile (id, name, level, description, created_at, updated_at)
                VALUES ($id, $name, $level, $description, $now, $now)
                ON CONFLICT(name) DO UPDATE SET level=$level, description=$description, updated_at=$now
                """;
            insert.Parameters.AddWithValue("$id", "profile-" + name.ToLowerInvariant());
            insert.Parameters.AddWithValue("$name", name);
            insert.Parameters.AddWithValue("$level", level);
            insert.Parameters.AddWithValue("$description", description);
            insert.Parameters.AddWithValue("$now", now);
            insert.ExecuteNonQuery();
        }

        var active = ToolAuthorizer.Normalize(activeProfile ?? defaultProfile);

        foreach (var profile in ToolAuthorizer.Profiles)
        foreach (var tool in ToolCatalog.All)
        {
            var profileId = "profile-" + profile.ToLowerInvariant();
            var allowed = profile == ToolAuthorizer.Standard && tool.RequiresElevation ? 0 : 1;
            using var row = conn.CreateCommand();
            row.Transaction = tx;
            row.CommandText = """
                INSERT INTO tool_authorization (tool_name, profile_id, allowed, requires_elevation, updated_at)
                VALUES ($tool, $profile, $allowed, $elevation, $now)
                ON CONFLICT(tool_name, profile_id) DO UPDATE SET
                    allowed=$allowed, requires_elevation=$elevation, updated_at=$now
                """;
            row.Parameters.AddWithValue("$tool", tool.Name);
            row.Parameters.AddWithValue("$profile", profileId);
            row.Parameters.AddWithValue("$allowed", allowed);
            row.Parameters.AddWithValue("$elevation", tool.RequiresElevation ? 1 : 0);
            row.Parameters.AddWithValue("$now", now);
            row.ExecuteNonQuery();
        }

        tx.Commit();
        return active;
    }
}
