using Bridge.Mcp.Runtime;
using Bridge.Mcp.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// A tool that changes something has two places to be written in: the catalog's Mutating flag, which puts it in
/// the task journal's checkpoints, and the confirmation gate's list, which decides whether the owner is asked.
/// They are separate on purpose - the owner can switch the gate off and keep the journal - and separate is exactly
/// how one of them gets forgotten.
///
/// This test does not demand that every mutating tool is asked about: driving the desktop is the surface the
/// bridge exists for, and it is journalled rather than confirmed. It demands that every mutating tool is either
/// asked about or named in the exception list below, so a new one cannot slip through without somebody deciding.
/// </summary>
public sealed class ConfirmationCoverageTests
{
    /// <summary>
    /// Mutating tools the owner is not asked about, each for a reason. Adding to this list is a decision; adding a
    /// mutating tool to the catalog without touching either list is an accident, and the test catches it.
    /// </summary>
    private static readonly string[] JournalledNotAsked =
    {
        // Driving the desktop is the point of the product. Every call is in the journal with its arguments.
        "desktop.activate_window", "desktop.set_window_state", "desktop.move_window", "desktop.move_mouse",
        "desktop.click", "desktop.scroll", "desktop.type_text", "desktop.send_keys", "desktop.clipboard_set",
        "desktop.uia_action", "applications.launch", "process.start", "process.start_elevated",
        // A shell line is the product's oldest surface. The gate still asks when the line starts with a command
        // whose whole job is to destroy - the DestructiveCommands rule - and the elevation switch decides whether
        // an elevated one may ask at all. Everything else is journalled.
        "shell.run", "shell.run_elevated",
        // The bridge's own conversation. It writes one row in its own table and nothing else.
        "chat.post",
        // Task lifecycle: stopping or resolving work the owner already started, recorded in the journal.
        "tasks.cancel", "tasks.recover", "tasks.resolve", "tasks.start", "tasks.start_async", "tasks.batch",
    };

    [Fact]
    public void Every_mutating_tool_is_either_asked_about_or_named_as_journalled_only()
    {
        var mutating = ToolCatalog.All.Where(tool => tool.Mutating).Select(tool => tool.Name).ToList();
        Assert.True(mutating.Count > 20, "expected the catalog's mutating tools, saw " + mutating.Count);

        var unaccounted = mutating
            .Where(name => !ConfirmationGate.NeedsConfirmation(name))
            .Where(name => !JournalledNotAsked.Contains(name, StringComparer.OrdinalIgnoreCase))
            .OrderBy(name => name)
            .ToList();

        Assert.True(unaccounted.Count == 0,
            "mutating tools that are neither confirmed nor listed as journalled-only: " + string.Join(", ", unaccounted));
    }

    [Fact]
    public void The_exception_list_does_not_outlive_the_tools_it_names()
    {
        // A stale entry is how a list like this stops meaning anything: it keeps claiming a tool is fine after the
        // tool was removed or became confirmed, and the next reader trusts it.
        var names = ToolCatalog.All.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stale = JournalledNotAsked.Where(name => !names.Contains(name)).ToList();
        Assert.True(stale.Count == 0, "the exception list names tools that are not in the catalog: " + string.Join(", ", stale));

        var nowAsked = JournalledNotAsked.Where(name => ConfirmationGate.NeedsConfirmation(name)).ToList();
        Assert.True(nowAsked.Count == 0, "the exception list names tools that are confirmed now: " + string.Join(", ", nowAsked));
    }

    [Fact]
    public void A_write_is_a_write_whatever_it_is_encoded_as()
    {
        // The hole this test was written for: filesystem.write_text was confirmed and filesystem.write_base64 was
        // not, so the same act - a file appearing on the machine - had one gated spelling and one open one.
        Assert.True(ConfirmationGate.NeedsConfirmation("filesystem.write_text"));
        Assert.True(ConfirmationGate.NeedsConfirmation("filesystem.write_base64"));
    }
    [Fact]
    public void The_gate_names_only_tools_that_exist_and_change_something()
    {
        // The mirror of the first test, and the one that found two real defects: network.firewall sat in the gate
        // although it only reads the firewall's state, and three names (the tunnel's start and stop, the ngrok
        // token) were left behind when the tunnel stopped being a tool. A read in the list teaches the owner that
        // the question is noise; a name that is not a tool claims coverage of nothing.
        var catalog = ToolCatalog.All.ToDictionary(tool => tool.Name, StringComparer.OrdinalIgnoreCase);
        var unknown = new List<string>();
        var notMutating = new List<string>();
        foreach (var name in ConfirmationGate.GatedTools())
        {
            if (!catalog.TryGetValue(name, out var tool)) { unknown.Add(name); continue; }
            if (!tool.Mutating) notMutating.Add(name);
        }

        Assert.True(unknown.Count == 0, "the gate names tools that are not in the catalog: " + string.Join(", ", unknown));
        Assert.True(notMutating.Count == 0, "the gate asks about tools that change nothing: " + string.Join(", ", notMutating));
    }
}
