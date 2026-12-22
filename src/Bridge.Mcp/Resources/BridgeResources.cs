using System.ComponentModel;
using Bridge.Mcp.Runtime;
using Bridge.Mcp.Security;
using Bridge.Mcp.Tools;
using ModelContextProtocol.Server;

namespace Bridge.Mcp.Resources;

/// <summary>
/// The bridge's read-only facts as MCP resources, so a client can read them without spending a tool
/// call and without guessing when to look.
///
/// Every resource that has a tool twin returns exactly what the tool returns: the methods here call the
/// tool methods rather than rebuilding the payload. Two code paths would eventually answer two
/// different things, and an agent reading "the bridge says X" while another calls a tool that says Y is
/// worse than having no resource at all. A unit test asserts the pairs are byte-identical.
///
/// Nothing here is readable that the tool surface does not already answer. No token, no secret, no path
/// outside the data directory, and no machine identity beyond what bridge.status already prints to any
/// paired client. Every read is journalled by ToolGuard as a resource_read, with the client and the
/// token fingerprint, so the journal still answers "who looked at this machine".
/// </summary>
[McpServerResourceType]
public sealed class BridgeResources
{
    private readonly BridgeTools _tools;
    private readonly BridgeRuntime _runtime;
    private readonly ToolAuthorizer _authorizer;

    public BridgeResources(BridgeTools tools, BridgeRuntime runtime, ToolAuthorizer authorizer)
    {
        _tools = tools;
        _runtime = runtime;
        _authorizer = authorizer;
    }

    [McpServerResource(UriTemplate = "bridge://status", Name = "bridge-status",
        Title = "Bridge status", MimeType = "application/json")]
    [Description("Version, uptime, active permission profile, counters and device facts. Identical to the bridge.status tool result.")]
    public string Status() => _tools.Status();

    [McpServerResource(UriTemplate = "bridge://capabilities", Name = "bridge-capabilities",
        Title = "Tool catalog", MimeType = "application/json")]
    [Description("Every tool this bridge exposes, with category, whether it mutates state and whether it needs elevation. Identical to bridge.capabilities with no filter.")]
    public string Capabilities() => _tools.Capabilities(null);

    /// <summary>
    /// What the active profile actually allows, resolved rather than declared: the same
    /// <see cref="ToolAuthorizer"/> the MCP endpoint uses answers here, so an agent can read what it
    /// may do instead of discovering it by being refused.
    /// </summary>
    [McpServerResource(UriTemplate = "bridge://permissions", Name = "bridge-permissions",
        Title = "Active permissions", MimeType = "application/json")]
    [Description("The active permission profile and, for every tool, whether that profile allows it and why not. Resolved by the same authorizer the endpoint uses.")]
    public string Permissions() => ToolResult.Guard(() =>
    {
        var profile = _runtime.ActiveProfile;
        var tools = ToolCatalog.All.Select(tool =>
        {
            var result = _authorizer.Authorize(tool.Name, profile);
            return new
            {
                name = tool.Name,
                category = tool.Category.ToString(),
                allowed = result.IsAllowed,
                reason = result.IsAllowed ? null : result.Reason,
                requires_elevation = tool.RequiresElevation,
                mutating = tool.Mutating
            };
        }).ToList();

        return new
        {
            profile,
            count = tools.Count,
            allowed = tools.Count(t => t.allowed),
            denied = tools.Count(t => !t.allowed),
            tools
        };
    });

    [McpServerResource(UriTemplate = "bridge://audit/tail", Name = "bridge-audit-tail",
        Title = "Audit journal tail", MimeType = "application/json")]
    [Description("The 50 most recent audit journal entries, newest first. Identical to bridge.audit_tail with its default limit.")]
    public string AuditTail() => _tools.AuditTail(50);
}
