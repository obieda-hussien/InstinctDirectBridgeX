using System.Text.RegularExpressions;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// One place for the colours. A hex value written into the window is a colour the theme cannot reach, and the way a
/// redesign goes wrong is that half the window follows the tokens and the other half keeps the old palette.
///
/// The dictionary in App.xaml is where they live. Everything else asks it.
/// </summary>
public sealed class ThemeTokenTests
{
    private static readonly Regex HexColour = new("#[0-9A-Fa-f]{6}\\b", RegexOptions.Compiled);

    [Fact]
    public void The_window_draws_no_colour_of_its_own()
    {
        var xaml = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Bridge.Dashboard", "MainWindow.xaml"));
        var found = HexColour.Matches(xaml).Select(match => match.Value).Distinct().ToList();
        Assert.True(found.Count == 0, "the window writes these colours instead of asking the tokens: " + string.Join(", ", found));
    }

    [Fact]
    public void No_code_behind_file_writes_a_colour_either()
    {
        var root = Path.Combine(RepositoryRoot(), "src", "Bridge.Dashboard");
        var offenders = new List<string>();
        foreach (var file in Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)) continue;
            if (HexColour.IsMatch(File.ReadAllText(file))) offenders.Add(Path.GetFileName(file));
        }
        Assert.True(offenders.Count == 0, "these files write colours: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Every_token_the_window_asks_for_exists_in_the_dictionary()
    {
        // A StaticResource that names a token nobody defined is a window that will not start, and the failure is at
        // run time on a machine that is not this one.
        var root = RepositoryRoot();
        // Both dictionaries count: the palette in App.xaml, and the window's own styles and converter key.
        var dictionary = File.ReadAllText(Path.Combine(root, "src", "Bridge.Dashboard", "App.xaml"))
            + File.ReadAllText(Path.Combine(root, "src", "Bridge.Dashboard", "MainWindow.xaml"));
        var defined = Regex.Matches(dictionary, "x:Key=\"([A-Za-z0-9]+)\"").Select(match => match.Groups[1].Value).ToHashSet();
        var asked = Regex.Matches(File.ReadAllText(Path.Combine(root, "src", "Bridge.Dashboard", "MainWindow.xaml")),
            "\\{StaticResource ([A-Za-z0-9]+)\\}").Select(match => match.Groups[1].Value).Distinct().ToList();

        var missing = asked.Where(token => !defined.Contains(token)).ToList();
        Assert.True(missing.Count == 0, "the window asks for tokens that are not defined: " + string.Join(", ", missing));
        Assert.True(asked.Count > 10, "expected the window to use the tokens, saw " + asked.Count);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "InstinctDirectBridgeX.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }
}
