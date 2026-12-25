using Bridge.Core.Data;
using Bridge.Core.Domain;
using Bridge.Mcp.Runtime;

namespace Bridge.Mcp.Security;

public enum AuthorizationOutcome
{
    Allowed,
    Denied
}

public sealed record AuthorizationResult(AuthorizationOutcome Outcome, string Reason, bool RequiresElevation)
{
    public bool IsAllowed => Outcome == AuthorizationOutcome.Allowed;
}

/// <summary>
/// The single gate every tool call passes through. Profiles:
///   Standard       - read and run as the signed-in user; elevated tools are refused outright.
///   Elevated       - Standard plus elevated tools, each of which still triggers a UAC consent prompt.
///   OwnerFullTrust - the machine owner's own choice: no per-tool restriction (still fully audited).
/// The per-tool table is consulted so a future dashboard toggle can revoke individual tools.
/// </summary>
public sealed class ToolAuthorizer
{
    public const string Standard = "Standard";
    public const string Elevated = "Elevated";
    public const string OwnerFullTrust = "OwnerFullTrust";

    private readonly BridgeDatabase _db;

    public ToolAuthorizer(BridgeDatabase db) => _db = db;

    public AuthorizationResult Authorize(string toolName, string profile)
    {
        var descriptor = ToolCatalog.Find(toolName);
        if (descriptor is null)
            return new AuthorizationResult(AuthorizationOutcome.Denied, "unknown tool: " + toolName, false);

        var normalized = Normalize(profile);

        // The group switch comes before every profile, including OwnerFullTrust: turning a group off is the
        // owner's own instruction, and a profile that ignored it would make the switch decorative. The per-tool
        // row is checked after, so the two can only ever subtract from each other.
        var group = ToolGroups.GroupOf(toolName);
        if (!ToolGroups.IsAllowed(_db, normalized, group))
            return new AuthorizationResult(AuthorizationOutcome.Denied,
                "the " + group + " group is off in the " + normalized + " profile", descriptor.RequiresElevation);

        if (normalized == OwnerFullTrust)
            return new AuthorizationResult(AuthorizationOutcome.Allowed, "owner full trust", descriptor.RequiresElevation);

        if (descriptor.RequiresElevation && normalized == Standard)
            return new AuthorizationResult(AuthorizationOutcome.Denied,
                "tool requires the Elevated or OwnerFullTrust profile", true);

        var allowed = ReadToolAllowed(toolName, normalized);
        if (allowed is null)
            return new AuthorizationResult(AuthorizationOutcome.Denied, "no authorization row for tool", descriptor.RequiresElevation);
        if (allowed == false)
            return new AuthorizationResult(AuthorizationOutcome.Denied, "tool is disabled in the " + normalized + " profile", descriptor.RequiresElevation);

        return new AuthorizationResult(AuthorizationOutcome.Allowed, normalized, descriptor.RequiresElevation);
    }

    public static string Normalize(string? profile) => (profile ?? "").Trim().ToLowerInvariant() switch
    {
        "standard" => Standard,
        "elevated" => Elevated,
        "ownerfulltrust" or "owner" or "full" => OwnerFullTrust,
        _ => Standard
    };

    private bool? ReadToolAllowed(string toolName, string profile)
    {
        try
        {
            using var conn = _db.Open();
            var rows = Sql.Query(conn, """
                SELECT t.allowed FROM tool_authorization t
                JOIN permission_profile p ON p.id = t.profile_id
                WHERE t.tool_name = $tool AND p.name = $profile
                LIMIT 1
                """, r => r.GetBool("allowed"), ("$tool", toolName), ("$profile", profile));
            return rows.Count == 0 ? null : rows[0];
        }
        catch
        {
            return null;
        }
    }

    public static IReadOnlyList<string> Profiles => new[] { Standard, Elevated, OwnerFullTrust };
}
