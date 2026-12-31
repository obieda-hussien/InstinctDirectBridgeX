using System.IO;
using System.Windows;

namespace Bridge.Dashboard.Theme;

/// <summary>
/// Which palette the window draws with, and where that choice is kept.
///
/// The choice is the owner's, so it outlives the window: it is written to a file next to the dashboard's data and
/// read when the window opens. Two themes, one dictionary swapped in place - the styles above it never change, which
/// is what the tokens were for.
/// </summary>
public static class ThemeManager
{
    public const string Dark = Bridge.Core.Runtime.ThemePreference.Dark;
    public const string Light = Bridge.Core.Runtime.ThemePreference.Light;

    /// <summary>The file the choice lives in, beside the data directory the window is already reading.</summary>
    public static string PathFor(string dataDirectory) => Bridge.Core.Runtime.ThemePreference.PathFor(dataDirectory);

    /// <summary>The theme to open with: what was chosen last, and dark when nothing was.</summary>
    public static string Read(string dataDirectory) => Bridge.Core.Runtime.ThemePreference.Read(dataDirectory);

    /// <summary>Remember the choice, so it survives the window.</summary>
    public static void Write(string dataDirectory, string theme) => Bridge.Core.Runtime.ThemePreference.Write(dataDirectory, theme);

    /// <summary>
    /// Swap the palette. The dictionary at index 0 is the palette - App.xaml merges exactly one there, and the
    /// styles above it resolve by key, so replacing it repaints the window without rebuilding a single style.
    /// </summary>
    public static void Apply(string theme)
    {
        try
        {
            var resources = Application.Current?.Resources;
            if (resources is null) return;
            var palette = new ResourceDictionary
            {
                Source = new Uri("Theme/" + (theme == Light ? "Light" : "Dark") + ".xaml", UriKind.Relative)
            };
            if (resources.MergedDictionaries.Count == 0) resources.MergedDictionaries.Add(palette);
            else resources.MergedDictionaries[0] = palette;
        }
        catch (Exception)
        {
            // A palette that will not load leaves the window with the one it has, which is still readable.
        }
    }
}
