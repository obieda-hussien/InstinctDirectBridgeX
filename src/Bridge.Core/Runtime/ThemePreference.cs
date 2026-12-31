using System.IO;

namespace Bridge.Core.Runtime;

/// <summary>
/// Which palette the owner chose, kept where the rest of the bridge's settings are.
///
/// The choice outlives the window: a person who picked the light theme in a bright room should not have to pick it
/// again every morning. It lives here rather than in the WPF project because it is a file and two strings, and a
/// file and two strings can be tested on a machine with no Windows.
/// </summary>
public static class ThemePreference
{
    public const string Dark = "dark";
    public const string Light = "light";

    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, "dashboard.theme");

    /// <summary>What was chosen last, and dark when nothing was or the file cannot be read.</summary>
    public static string Read(string dataDirectory)
    {
        try
        {
            var path = PathFor(dataDirectory);
            if (!File.Exists(path)) return Dark;
            var text = File.ReadAllText(path).Trim().ToLowerInvariant();
            return text == Light ? Light : Dark;
        }
        catch (Exception)
        {
            return Dark;
        }
    }

    /// <summary>Remember it. A failure to write is not worth an error dialog: the theme still applies.</summary>
    public static void Write(string dataDirectory, string theme)
    {
        try
        {
            Directory.CreateDirectory(dataDirectory);
            File.WriteAllText(PathFor(dataDirectory), theme == Light ? Light : Dark);
        }
        catch (Exception)
        {
            // The window keeps the theme it has.
        }
    }
}
