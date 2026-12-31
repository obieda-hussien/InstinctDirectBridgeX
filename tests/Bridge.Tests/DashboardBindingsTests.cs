using System.Text.RegularExpressions;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// WPF resolves a binding by name at run time and says nothing when the name is wrong: the control is simply
/// empty, and the window looks like a feature that was never finished. That is how a card can ship with a
/// property called <c>CanStartBridge</c> and a binding that reads <c>CanStartBridgex</c> and still build green.
///
/// The test project cannot reference the WPF assembly on the machines this suite runs on, so this reads the two
/// files instead: every <c>{Binding Name}</c> in the window has to name a public property declared on the view
/// model or on one of its row types. It is a source check, and it is the only one that can see this class of
/// mistake without Windows.
/// </summary>
public sealed class DashboardBindingsTests
{
    [Fact]
    public void Every_binding_in_the_window_names_a_property_that_exists()
    {
        var root = RepositoryRoot();
        var xaml = File.ReadAllText(Path.Combine(root, "src", "Bridge.Dashboard", "MainWindow.xaml"));
        var properties = new HashSet<string>(StringComparer.Ordinal);
        // The window binds to its own view model and rows, and inside item templates to the contracts the admin
        // API returns. Both are read, because a binding does not care which assembly a name came from.
        var sources = new[] { "Bridge.Dashboard", "Bridge.Core" }
            .SelectMany(project => Directory.GetFiles(Path.Combine(root, "src", project), "*.cs", SearchOption.AllDirectories));
        foreach (var file in sources)
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)) continue;
            var source = File.ReadAllText(file);
            foreach (Match match in Regex.Matches(source, @"public\s+[\w<>,\[\]\?\.]+\s+(\w+)\s*(\{|=>|;)"))
                properties.Add(match.Groups[1].Value);
            // A row is usually a positional record: its members are the parameters, and a binding reads them
            // exactly the way it reads a property.
            foreach (Match record in Regex.Matches(source, @"public\s+(?:sealed\s+)?record\s+\w+\s*\(([^)]*)\)"))
            {
                foreach (var part in record.Groups[1].Value.Split(','))
                {
                    var name = part.Trim().Split(' ', '=', '\n').LastOrDefault()?.Trim();
                    if (!string.IsNullOrWhiteSpace(name) && Regex.IsMatch(name, @"^[A-Za-z_]\w*$")) properties.Add(name);
                }
            }
        }
        Assert.Contains("IsOffline", properties);
        Assert.Contains("StartBridgeCommand", properties);

        // {Binding Foo}, {Binding Path=Foo}, {Binding Foo, Mode=TwoWay} and the same with a converter. Anything
        // that binds by element name or relative source is a different mechanism and is not what this checks.
        var bound = new List<string>();
        foreach (Match match in Regex.Matches(xaml, @"\{Binding\s+(?:Path=)?([A-Za-z_][\w.]*)"))
        {
            var name = match.Groups[1].Value;
            if (name.Contains('.')) continue;                        // a path into an item, resolved at run time
            if (name is "RelativeSource" or "ElementName" or "Source") continue;
            bound.Add(name);
        }
        Assert.True(bound.Count > 40, "expected the window to carry its usual bindings, saw " + bound.Count);

        var unknown = bound.Where(name => !properties.Contains(name)).Distinct().OrderBy(name => name).ToList();
        Assert.True(unknown.Count == 0,
            "these bindings name no public property on the view model: " + string.Join(", ", unknown));
    }

    [Fact]
    public void The_launcher_card_is_on_the_first_tab_and_only_when_the_bridge_is_down()
    {
        // Two ways to get this wrong and neither shows up in a build: a card that is always visible (a red box
        // on a working bridge) and a card that is never visible (a launcher nobody can reach).
        var xaml = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Bridge.Dashboard", "MainWindow.xaml"));
        var start = xaml.IndexOf("THE BRIDGE IS NOT RUNNING", StringComparison.Ordinal);
        Assert.True(start > 0, "the launcher card is not in the window");
        var card = xaml[Math.Max(0, start - 900)..start];
        Assert.Contains("Binding IsOffline", card);
        Assert.Contains("StartBridgeCommand", xaml);
        Assert.Contains("Binding LauncherLooked", xaml);
        // The first tab, before the start-with-Windows switch that has always been at its top.
        var firstTab = xaml.IndexOf("TabItem Header=\"Status\"", StringComparison.Ordinal);
        var switchAt = xaml.IndexOf("Start the bridge when I sign in to Windows", StringComparison.Ordinal);
        Assert.True(firstTab > 0 && start > firstTab && start < switchAt);
    }

    [Fact]
    public void The_chat_tab_is_the_one_the_view_model_thinks_it_is()
    {
        // The window marks the conversation read when the Chat tab is selected, and WPF hands it an index. If the strip
        // is reordered without the constant moving with it, the window quietly marks the wrong thread read - or none -
        // and the only symptom is a count that never clears.
        var root = RepositoryRoot();
        var xaml = File.ReadAllText(Path.Combine(root, "src", "Bridge.Dashboard", "MainWindow.xaml"));
        var tabs = Regex.Matches(xaml, "<TabItem\\b[^>]*>").Select(match => match.Value).ToList();
        Assert.True(tabs.Count >= 7, "expected the full tab strip, saw " + tabs.Count);

        var chat = tabs.FindIndex(tab => tab.Contains("ChatTabHeader", StringComparison.Ordinal));
        Assert.True(chat >= 0, "the Chat tab no longer carries the unread count in its header");

        var viewModel = File.ReadAllText(Path.Combine(root, "src", "Bridge.Dashboard", "ViewModels", "MainViewModel.cs"));
        Assert.Contains("public const int ChatTabIndex = " + chat + ";", viewModel);

        // The control card jumps to two tabs as well, and a jump to the wrong tab is a button that lies.
        var internet = tabs.FindIndex(tab => tab.Contains("Internet Access", StringComparison.Ordinal));
        var pairing = tabs.FindIndex(tab => tab.Contains("Pairing", StringComparison.Ordinal));
        Assert.True(internet >= 0 && pairing >= 0, "expected the Internet Access and Pairing tabs");
        Assert.Contains("public const int InternetAccessTabIndex = " + internet + ";", viewModel);
        Assert.Contains("public const int PairingTabIndex = " + pairing + ";", viewModel);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "InstinctDirectBridgeX.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }
}
