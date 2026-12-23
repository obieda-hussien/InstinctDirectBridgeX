using System.Text.Json;
using Bridge.Mcp.Runtime;
using Bridge.Mcp.Security;

namespace Bridge.Mcp.Omni;

/// <summary>
/// What this machine tells a paired peer it can do.
///
/// The transport's own answer for <c>desktop.tools</c> used to be an empty array, which meant a phone had
/// to be told out of band what the bridge could do - and a hard-coded list on the phone drifts from the
/// catalogue the moment a tool is added. This builds the answer from the same catalogue the MCP surface
/// uses, so there is one list and it is the real one.
///
/// It says three things about each tool and nothing else: its name, its category, and whether calling it
/// is held for the owner's answer. No description, no arguments, no schema - a paired peer needs to know
/// what exists, not how to fill it in.
/// </summary>
public static class OmniCapabilityCatalog
{
    public const int MaxTools = 200;

    /// <summary>The transport capabilities this peer answers, in the order they are advertised.</summary>
    public static readonly string[] Capabilities = { "desktop.status", "desktop.tools", "desktop.ping" };

    public static string BuildJson()
    {
        var tools = ToolCatalog.All
            .Take(MaxTools)
            .Select(tool => new
            {
                name = tool.Name,
                category = tool.Category.ToString().ToLowerInvariant(),
                confirm = tool.Mutating || ConfirmationGate.NeedsConfirmation(tool.Name),
                elevated = tool.RequiresElevation
            })
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            version = 1,
            capabilities = Capabilities,
            tools
        });
    }
}
