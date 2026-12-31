using System.Text.RegularExpressions;
using Bridge.Core.Runtime;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The product's name is written once, in code. The owner has not chosen the new one yet, and the difference
/// between a rename that is one edit and a rename that is thirty is decided now, while it is cheap.
///
/// The installer is a separate build system and keeps its own copy on purpose: its strings are what an existing
/// install upgrades over, and they move in one deliberate pass with the installer.
/// </summary>
public sealed class BridgeIdentityTests
{
    [Fact]
    public void The_visible_name_is_written_in_one_place_in_code()
    {
        var root = RepositoryRoot();
        var offenders = new List<string>();
        foreach (var file in Directory.GetFiles(Path.Combine(root, "src"), "*.*", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)) continue;
            if (!file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)) continue;
            if (Path.GetFileName(file) == "BridgeIdentity.cs") continue;
            if (File.ReadAllText(file).Contains(BridgeIdentity.DisplayName, StringComparison.Ordinal))
                offenders.Add(Path.GetRelativePath(root, file));
        }

        Assert.True(offenders.Count == 0,
            "the name is written outside BridgeIdentity.cs in: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Every_place_that_shows_the_name_asks_the_constant()
    {
        // A guard against the other failure: deleting the literals and forgetting to put the constant back would
        // leave an empty title, which passes the test above and ships a window with no name.
        var root = RepositoryRoot();
        var callers = new[]
        {
            // The window's title is built in its view model now, because it carries the unread count beside the name.
            Path.Combine("src", "Bridge.Dashboard", "ViewModels", "MainViewModel.cs"),
            Path.Combine("src", "Bridge.Mcp", "Runtime", "SkillText.cs"),
            Path.Combine("src", "Bridge.Core", "AgentPrompt.cs"),
            Path.Combine("src", "Bridge.Mcp", "Public", "InstallDocument.cs"),
            Path.Combine("src", "Bridge.Mcp", "Security", "OAuthEndpoints.cs"),
        };
        foreach (var caller in callers)
        {
            var text = File.ReadAllText(Path.Combine(root, caller));
            Assert.Contains("BridgeIdentity.DisplayName", text);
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
