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

    // A measurement written as a literal: a font size, a family, a corner radius, or a spacing padding on a style.
    private static readonly Regex RawMeasurement = new(
        "(FontSize|FontFamily|CornerRadius)=\"[^\"{]", RegexOptions.Compiled);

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
        // Every dictionary counts: the two palettes, the measurements in Scale.xaml, and the window's own styles.
        var dictionary = File.ReadAllText(Path.Combine(root, "src", "Bridge.Dashboard", "App.xaml"))
            + File.ReadAllText(Path.Combine(root, "src", "Bridge.Dashboard", "MainWindow.xaml"))
            + string.Concat(Directory.GetFiles(Path.Combine(root, "src", "Bridge.Dashboard", "Theme"), "*.xaml")
                .Select(File.ReadAllText));
        var defined = Regex.Matches(dictionary, "x:Key=\"([A-Za-z0-9]+)\"").Select(match => match.Groups[1].Value).ToHashSet();
        // Palette keys are DynamicResource, because a StaticResource is resolved once and a theme swap after that
        // changes nothing: the switch moved the button's label and left every control the colour it was born with.
        var asked = Regex.Matches(File.ReadAllText(Path.Combine(root, "src", "Bridge.Dashboard", "MainWindow.xaml")),
            "\\{(?:Static|Dynamic)Resource ([A-Za-z0-9]+)\\}").Select(match => match.Groups[1].Value).Distinct().ToList();

        var missing = asked.Where(token => !defined.Contains(token)).ToList();
        Assert.True(missing.Count == 0, "the window asks for tokens that are not defined: " + string.Join(", ", missing));
        Assert.True(asked.Count > 10, "expected the window to use the tokens, saw " + asked.Count);
    }

    [Fact]
    public void The_two_palettes_define_the_same_keys()
    {
        // A key in one palette and not the other is a window that half-changes when the theme switches: the controls
        // that ask for the missing key keep the old colour, and nothing says so until somebody looks.
        var root = RepositoryRoot();
        var dark = Keys(Path.Combine(root, "src", "Bridge.Dashboard", "Theme", "Dark.xaml"));
        var light = Keys(Path.Combine(root, "src", "Bridge.Dashboard", "Theme", "Light.xaml"));
        Assert.True(dark.Count > 15, "expected a full palette, saw " + dark.Count);

        var onlyDark = dark.Except(light).OrderBy(key => key).ToList();
        var onlyLight = light.Except(dark).OrderBy(key => key).ToList();
        Assert.True(onlyDark.Count == 0, "in the dark palette only: " + string.Join(", ", onlyDark));
        Assert.True(onlyLight.Count == 0, "in the light palette only: " + string.Join(", ", onlyLight));
    }

    [Fact]
    public void The_palette_is_the_only_place_a_colour_is_written()
    {
        // Both palettes hold the hex values; nothing else in the dashboard does, including the styles.
        var root = Path.Combine(RepositoryRoot(), "src", "Bridge.Dashboard");
        var offenders = new List<string>();
        foreach (var file in Directory.GetFiles(root, "*.*", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)) continue;
            var name = Path.GetFileName(file);
            if (name is "Dark.xaml" or "Light.xaml") continue;
            if (!name.EndsWith(".xaml") && !name.EndsWith(".cs")) continue;
            if (HexColour.IsMatch(File.ReadAllText(file))) offenders.Add(name);
        }
        Assert.True(offenders.Count == 0, "these files write colours outside the palette: " + string.Join(", ", offenders));
    }

    [Fact]
    public void The_theme_choice_outlives_the_window()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bridge-theme-" + Guid.NewGuid().ToString("n"));
        try
        {
            Assert.Equal(Bridge.Core.Runtime.ThemePreference.Dark, Bridge.Core.Runtime.ThemePreference.Read(directory));
            Bridge.Core.Runtime.ThemePreference.Write(directory, Bridge.Core.Runtime.ThemePreference.Light);
            Assert.Equal(Bridge.Core.Runtime.ThemePreference.Light, Bridge.Core.Runtime.ThemePreference.Read(directory));
            Bridge.Core.Runtime.ThemePreference.Write(directory, Bridge.Core.Runtime.ThemePreference.Dark);
            Assert.Equal(Bridge.Core.Runtime.ThemePreference.Dark, Bridge.Core.Runtime.ThemePreference.Read(directory));
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch (Exception) { }
        }
    }

    [Fact]
    public void No_window_file_writes_a_measurement_of_its_own()
    {
        // The same rule as the colours, for the numbers: a font size typed into a view is a size the type scale
        // cannot reach, and a corner radius typed into a view is a corner that will not move when the radii do.
        // Every one of these lives in Theme/Scale.xaml.
        var root = Path.Combine(RepositoryRoot(), "src", "Bridge.Dashboard");
        var offenders = new List<string>();
        foreach (var name in new[] { "App.xaml", "MainWindow.xaml" })
        {
            var text = File.ReadAllText(Path.Combine(root, name));
            foreach (Match match in RawMeasurement.Matches(text)) offenders.Add(name + ": " + match.Value);
        }
        Assert.True(offenders.Count == 0,
            "these measurements are written into the view instead of asked for from the scale: " + string.Join(", ", offenders));
    }

    [Fact]
    public void The_scale_defines_the_measurements_the_window_asks_for()
    {
        // A measurement token that nobody defined is a window that will not start, on somebody else's machine.
        var root = RepositoryRoot();
        var scale = File.ReadAllText(Path.Combine(root, "src", "Bridge.Dashboard", "Theme", "Scale.xaml"));
        var defined = Regex.Matches(scale, "x:Key=\"([A-Za-z0-9]+)\"").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.True(defined.Count >= 25, "expected a full scale, saw " + defined.Count);

        var asked = Regex.Matches(
                File.ReadAllText(Path.Combine(root, "src", "Bridge.Dashboard", "MainWindow.xaml"))
                + File.ReadAllText(Path.Combine(root, "src", "Bridge.Dashboard", "App.xaml")),
                "\\{DynamicResource (Font[A-Za-z0-9]+|Weight[A-Za-z0-9]+|Radius[A-Za-z0-9]+|Pad[A-Za-z0-9]+|CardPadding|PagePadding|Gap[A-Za-z0-9]+|Space[0-9])\\}")
            .Select(m => m.Groups[1].Value).Distinct().ToList();
        var missing = asked.Where(token => !defined.Contains(token)).ToList();
        Assert.True(missing.Count == 0, "the window asks the scale for tokens it does not define: " + string.Join(", ", missing));
        Assert.True(asked.Count >= 15, "expected the window to use the scale, saw " + asked.Count);
    }

    [Fact]
    public void The_two_palettes_tint_the_shadow()
    {
        // The shadow is a colour, so it belongs to the palette: the same black smudge under a light window looks
        // like dirt. A missing tint is a shadow effect with a colour nobody chose.
        var root = Path.Combine(RepositoryRoot(), "src", "Bridge.Dashboard", "Theme");
        foreach (var palette in new[] { "Dark.xaml", "Light.xaml" })
            Assert.Contains("ShadowInk", File.ReadAllText(Path.Combine(root, palette)));
        Assert.Contains("Color=\"{DynamicResource ShadowInk}\"",
            File.ReadAllText(Path.Combine(root, "Scale.xaml")));
    }

    [Fact]
    public void The_keyboard_can_see_where_it_is()
    {
        // The window is driven by a mouse most of the time, which is exactly why a missing focus ring goes unnoticed
        // for months and then blocks the one person who cannot use a mouse - on the approve and deny buttons of all
        // places, which are the two presses in this product where being unsure matters.
        //
        // The ring is drawn by the control's own template, from a collapsed border, and not through WPF's
        // FocusVisualStyle: that mechanism threw at run time the moment a control took keyboard focus, and the only
        // place that showed up was a CI probe clicking buttons on a Windows box.
        var app = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Bridge.Dashboard", "App.xaml"));
        Assert.DoesNotContain("FocusVisualStyle", app);
        foreach (var target in new[] { "Button", "TabItem" })
        {
            var template = Regex.Match(app, "<ControlTemplate TargetType=\"" + target + "\">(.*?)</ControlTemplate>", RegexOptions.Singleline);
            Assert.True(template.Success, "no template for " + target);
            Assert.Contains("x:Name=\"Ring\"", template.Groups[1].Value);
            Assert.Contains("IsKeyboardFocused", template.Groups[1].Value);
        }

        // The ring is a palette colour, so it is visible in both themes rather than a grey that only works in one.
        foreach (var palette in new[] { "Dark.xaml", "Light.xaml" })
            Assert.Contains("x:Key=\"FocusRing\"", File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Bridge.Dashboard", "Theme", palette)));
    }

    [Fact]
    public void Every_input_the_window_shows_is_painted_by_the_palette()
    {
        // The stock text box is white chrome whatever the window is. That is not a subtle mistake: it was a white
        // slab under a dark composer, and it read as a field somebody forgot. Each of these controls has a style in
        // App.xaml, and each style asks the palette for its field colour rather than the system.
        var app = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Bridge.Dashboard", "App.xaml"));
        foreach (var target in new[] { "TextBox", "PasswordBox", "CheckBox" })
        {
            var style = Regex.Match(app, "<Style TargetType=\"" + target + "\">(.*?)</Style>", RegexOptions.Singleline);
            Assert.True(style.Success, "no style for " + target + ", so it draws itself");
            Assert.Contains("DynamicResource", style.Groups[1].Value);
        }
        foreach (var token in new[] { "FieldBackground", "TextPrimary", "PanelBorder" })
            Assert.Contains(token, app);
    }

    private static HashSet<string> Keys(string path) =>
        Regex.Matches(File.ReadAllText(path), "x:Key=\"([A-Za-z0-9]+)\"").Select(m => m.Groups[1].Value).ToHashSet();

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "InstinctDirectBridgeX.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }
}
