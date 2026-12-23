using System.Text.Json;
using Bridge.Mcp.Omni;
using Bridge.Mcp.Runtime;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The catalogue a paired phone receives. It has to be the machine's real list - that is the whole point of
/// sending it instead of an empty array - and it has to be bounded and free of anything but names.
/// </summary>
public class OmniCapabilityCatalogTests
{
    [Fact]
    public void The_catalogue_is_the_real_tool_list()
    {
        var root = JsonDocument.Parse(OmniCapabilityCatalog.BuildJson()).RootElement;

        Assert.Equal(1, root.GetProperty("version").GetInt32());
        var tools = root.GetProperty("tools");
        Assert.True(tools.GetArrayLength() > 0, "a catalogue with no tools is the empty answer this replaces");
        Assert.True(tools.GetArrayLength() <= OmniCapabilityCatalog.MaxTools);

        var names = tools.EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains(ToolCatalog.All[0].Name, names);
    }

    [Fact]
    public void Each_entry_says_what_it_is_and_whether_it_is_held()
    {
        var tools = JsonDocument.Parse(OmniCapabilityCatalog.BuildJson()).RootElement.GetProperty("tools");
        foreach (var tool in tools.EnumerateArray())
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.GetProperty("name").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(tool.GetProperty("category").GetString()));
            Assert.True(tool.TryGetProperty("confirm", out var confirm));
            Assert.Contains(confirm.ValueKind, new[] { JsonValueKind.True, JsonValueKind.False });

            // Nothing that would let a peer fill a call in: a name, a category, two flags.
            Assert.Equal(4, tool.EnumerateObject().Count());
        }
    }

    [Fact]
    public void The_transport_capabilities_are_the_ones_the_sidecar_answers()
    {
        var root = JsonDocument.Parse(OmniCapabilityCatalog.BuildJson()).RootElement;
        var advertised = root.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()).ToList();

        Assert.Equal(new[] { "desktop.status", "desktop.tools", "desktop.ping" }, advertised);
    }

    [Fact]
    public void A_write_tool_is_marked_as_held()
    {
        var tools = JsonDocument.Parse(OmniCapabilityCatalog.BuildJson()).RootElement.GetProperty("tools");
        var write = tools.EnumerateArray().FirstOrDefault(t => t.GetProperty("name").GetString() == "filesystem.write_text");
        Assert.NotEqual(JsonValueKind.Undefined, write.ValueKind);
        Assert.True(write.GetProperty("confirm").GetBoolean());
    }
}
