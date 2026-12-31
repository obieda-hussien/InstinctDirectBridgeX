using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Server;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The two cores, checked against one contract.
///
/// `core/registry/tools.json` is the source of truth for a ported tool: its name, its input schema, what it returns. The
/// Rust core serves that file directly. The host's tools are C# methods whose schemas the MCP SDK builds from their
/// parameters - a second place a shape can be written down, and therefore a second place it can drift.
///
/// This is the test that holds them together: every tool the registry calls ported must exist on the host's surface, and
/// the arguments it takes must be the arguments the registry says it takes. A port that renames `tabId` to `tab_id` on
/// one side fails here rather than in front of an agent that sent the other one.
/// </summary>
public sealed class CrossCoreShapeTests
{
    private static JsonDocument Registry() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "core", "registry", "tools.json")));

    /// <summary>The host's tools, by name, with the parameter names the SDK turns into a schema.</summary>
    private static Dictionary<string, List<string>> HostTools()
    {
        var tools = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var type in typeof(Bridge.Mcp.Tools.ChatTools).Assembly.GetTypes())
        {
            if (type.GetCustomAttribute<McpServerToolTypeAttribute>() is null) continue;
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                var attribute = method.GetCustomAttribute<McpServerToolAttribute>();
                if (attribute?.Name is null) continue;
                tools[attribute.Name] = method.GetParameters()
                    .Where(parameter => parameter.ParameterType != typeof(CancellationToken))
                    .Select(parameter => parameter.Name!)
                    .ToList();
            }
        }
        return tools;
    }

    [Fact]
    public void Every_ported_tool_is_on_the_hosts_surface_with_the_arguments_the_registry_names()
    {
        using var registry = Registry();
        var host = HostTools();
        var wrong = new List<string>();
        var missing = new List<string>();

        foreach (var tool in registry.RootElement.GetProperty("tools").EnumerateArray())
        {
            var name = tool.GetProperty("name").GetString()!;
            if (!tool.TryGetProperty("ported", out var ported) || ported.ValueKind != JsonValueKind.True) continue;
            if (!host.TryGetValue(name, out var arguments))
            {
                missing.Add(name);
                continue;
            }
            var promised = tool.GetProperty("input").GetProperty("properties").EnumerateObject()
                .Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal).ToList();
            var actual = arguments.OrderBy(name => name, StringComparer.Ordinal).ToList();
            // The rule is one-way on purpose: every argument the registry names must be one the host accepts, because a
            // call written from the registry has to work on both cores. The host may take more - it has had more time to
            // grow parameters - and that is additive rather than a disagreement.
            var unaccepted = promised.Where(argument => !actual.Contains(argument, StringComparer.Ordinal)).ToList();
            if (unaccepted.Count > 0)
                wrong.Add(name + ": the registry names [" + string.Join(", ", unaccepted) + "] and the host does not take them; host takes [" + string.Join(", ", actual) + "]");
        }

        Assert.True(missing.Count == 0, "ported in the registry and missing from the host's surface: " + string.Join(", ", missing));
        Assert.True(wrong.Count == 0, "the two cores disagree about the arguments:\n" + string.Join("\n", wrong));
    }

    [Fact]
    public void The_registry_is_the_contract_and_both_sides_read_it()
    {
        // The same file, read by the test above and by the Rust core at compile time. If the file stops parsing, the
        // host's own build is fine and the core serves eleven tools while the file looks like twelve - which happened.
        using var registry = Registry();
        var tools = registry.RootElement.GetProperty("tools").EnumerateArray().ToList();
        Assert.True(tools.Count >= 28, "the registry has the tools the core serves: " + tools.Count);
        foreach (var tool in tools)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.GetProperty("name").GetString()));
            Assert.True(tool.GetProperty("returns").GetArrayLength() > 0, tool.GetProperty("name").GetString() + " says what it returns");
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "InstinctDirectBridgeX.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }
}
