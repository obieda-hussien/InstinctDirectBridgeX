using System.Windows;
using System.Windows.Media;

namespace Bridge.Dashboard.Theme;

/// <summary>
/// The one way the window gets a colour.
///
/// Every colour the dashboard draws comes from the token dictionary in <c>App.xaml</c>: one place to change a theme,
/// and one place a light theme has to be written. A view model that returns a literal colour is a colour the theme
/// cannot reach, which is how a dark window keeps a hard-coded green through a redesign.
///
/// Outside the running application - a test, a design-time renderer - there are no resources, so this returns a
/// transparent brush rather than throwing: a colour nobody can resolve is a missing token, not a crash.
/// </summary>
public static class ThemeBrushes
{
    /// <summary>The brush for a token, or transparent when the token does not exist.</summary>
    public static Brush Get(string token)
    {
        try
        {
            if (Application.Current?.Resources[token] is Brush brush) return brush;
        }
        catch (Exception)
        {
            // No application, or a resource dictionary that is still loading: transparent is the honest answer.
        }
        return Brushes.Transparent;
    }
}
