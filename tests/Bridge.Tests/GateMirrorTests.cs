using System.Text.Json;
using Bridge.Mcp.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The confirmation gate's lists live in <c>core/registry/gate.json</c> so the Rust core and this host cannot decide
/// differently. This is the host's half of that promise: every tool the file says always asks, this gate asks about,
/// and every tool it says never asks, this gate lets through. A port that adds a tool to one side and not the other
/// fails here rather than in front of the owner.
/// </summary>
public sealed class GateMirrorTests
{
    private static JsonDocument MirrorFile() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "core", "registry", "gate.json")));

    private static List<string> Names(JsonDocument document, string name) =>
        document.RootElement.GetProperty(name).EnumerateArray().Select(item => item.GetString()!).ToList();

    private static (List<string> Always, List<string> Never, List<string> Destructive) Mirror()
    {
        using var document = MirrorFile();
        return (Names(document, "always_confirm"), Names(document, "never_confirm"), Names(document, "destructive_commands"));
    }

    [Fact]
    public void The_shared_files_are_valid_json()
    {
        // The Rust core reads these with a small hand-written parser that is forgiving on purpose, so a stray comma would
        // not fail there - it would quietly drop a tool from the registry or a name from the gate. This is the check with
        // a real parser in it, and it exists because exactly that happened: an insertion left a trailing comma and the
        // registry served eleven tools while the file looked like twelve.
        foreach (var name in new[] { "tools.json", "gate.json" })
        {
            var path = Path.Combine(RepositoryRoot(), "core", "registry", name);
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            Assert.True(document.RootElement.TryGetProperty(name == "tools.json" ? "tools" : "always_confirm", out var list));
            Assert.True(list.GetArrayLength() > 0, name + " is not empty");
        }

        using var tools = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "core", "registry", "tools.json")));
        var names = tools.RootElement.GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()!).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());   // two tools with one name is one tool with two behaviours
        foreach (var tool in tools.RootElement.GetProperty("tools").EnumerateArray())
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.GetProperty("summary").GetString()), "every tool says what it is for");
            Assert.True(tool.GetProperty("returns").GetArrayLength() > 0, "every tool says what it returns");
        }
    }

    [Fact]
    public void Every_tool_the_shared_file_says_asks_is_asked_about_here()
    {
        var (always, _, _) = Mirror();
        Assert.True(always.Count >= 8, "the shared ask list is the product's safety story, not an empty list");
        var missing = always.Where(tool => !ConfirmationGate.NeedsConfirmation(tool)).ToList();
        Assert.True(missing.Count == 0,
            "the shared gate file says these ask, and this host does not ask: " + string.Join(", ", missing));
    }

    [Fact]
    public void No_tool_the_shared_file_says_never_asks_is_asked_about_here()
    {
        var (_, never, _) = Mirror();
        var wrong = never.Where(tool => ConfirmationGate.NeedsConfirmation(tool)).ToList();
        Assert.True(wrong.Count == 0,
            "the shared gate file says these never ask, and this host asks: " + string.Join(", ", wrong));
    }

    [Fact]
    public void A_destructive_command_in_the_shared_file_is_destructive_here()
    {
        var (_, _, destructive) = Mirror();
        foreach (var verb in destructive.Where(verb => verb != "-delete"))
        {
            Assert.True(ConfirmationGate.DestructiveCommand(verb + " something.txt"),
                "the shared gate file calls " + verb + " destructive and this host does not");
        }
    }

    [Fact]
    public void A_name_that_says_it_destroys_is_destructive_here_too()
    {
        // The list was not enough: filesystem.delete was never in always_confirm, and the host covered it with a rule
        // that reads the tool's name. A core that only read the list would have let a delete through without a
        // question, so the rule is ported and both sides read the same verbs.
        using var document = MirrorFile();
        foreach (var verb in Names(document, "destructive_verbs"))
        {
            Assert.True(DestructiveGate.IsDestructive("filesystem." + verb), verb + " should be destructive here");
            Assert.True(ConfirmationGate.NeedsConfirmation("filesystem." + verb), verb + " should ask here");
        }
        foreach (var compound in Names(document, "not_destructive_compounds"))
            Assert.False(DestructiveGate.IsDestructive("network." + compound), compound + " is a safety feature, not a destruction");
    }

    [Fact]
    public void No_tool_the_shared_file_says_never_asks_has_a_destructive_name()
    {
        // The two rules have to agree about the same tool: an entry in never_confirm whose name says "delete" is a
        // contradiction, and whichever rule ran first would win by accident.
        using var document = MirrorFile();
        var never = Names(document, "never_confirm");
        var wrong = never.Where(tool => DestructiveGate.IsDestructive(tool)).ToList();
        Assert.True(wrong.Count == 0, "these are in never_confirm and their name says they destroy: " + string.Join(", ", wrong));
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "InstinctDirectBridgeX.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }
}
