using System.Diagnostics;

namespace Bridge.Core.Runtime;

/// <summary>
/// Starting the host from the window that is looking for it.
///
/// The dashboard is the thing a person opens when the bridge is not running: the icon in the Start menu, the
/// shortcut on the desktop, the window that was already open when Windows restarted. Until now the answer it
/// gave was "Cannot reach the bridge admin API" and a Refresh button, which is a sentence about the problem and
/// no way to act on it. This finds the host that ships next to the window and starts it.
///
/// It decides no policy: it starts the same executable the installer put there, with the same data directory the
/// window is already reading, and says what happened in one sentence. A window that cannot start the host says
/// why in the same place it would have said "started", because an empty box where a button was is how a person
/// concludes the button is broken.
/// </summary>
public static class BridgeLauncher
{
    /// <summary>The host the installer puts next to the dashboard.</summary>
    public const string ServerExeName = "InstinctBridgeX.exe";

    /// <summary>
    /// The host beside this window, or null when this build does not carry one. The <paramref name="exists"/>
    /// seam is what makes "beside this window" testable on a machine where neither file exists.
    /// </summary>
    public static string? Resolve(string? appDirectory, string exeName = ServerExeName, Func<string, bool>? exists = null)
    {
        if (string.IsNullOrWhiteSpace(appDirectory)) return null;
        var path = Path.Combine(appDirectory, exeName);
        return (exists ?? File.Exists)(path) ? path : null;
    }

    /// <summary>
    /// Starts it and returns the sentence to show. <paramref name="start"/> returns false when Windows refused;
    /// the default starts it detached from this window, so closing the dashboard does not close the bridge.
    /// </summary>
    public static LauncherResult Start(string? path, string? dataDirectory = null, Func<string, string?, bool>? start = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new LauncherResult(false,
                "This build does not carry " + ServerExeName + " next to the dashboard, so this window cannot start it. "
                + "Start \"" + BridgeIdentity.DisplayName + "\" from the Start menu.");
        }

        try
        {
            var started = (start ?? StartDetached)(path!, dataDirectory);
            return started
                ? new LauncherResult(true, "Starting the bridge. This window reconnects by itself within a few seconds.")
                : new LauncherResult(false, "Windows refused to start " + Path.GetFileName(path) + ". Start it from the Start menu.");
        }
        catch (Exception error)
        {
            return new LauncherResult(false, "The bridge could not be started: " + error.Message);
        }
    }

    /// <summary>
    /// The real start. The data directory is passed as the window's own, so a bridge started from here reads the
    /// database, the token and the paired devices the window is already showing rather than a fresh set.
    /// </summary>
    private static bool StartDetached(string path, string? dataDirectory)
    {
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(path) ?? Environment.CurrentDirectory
        };
        if (!string.IsNullOrWhiteSpace(dataDirectory)) info.Arguments = "--data=\"" + dataDirectory + "\"";
        return Process.Start(info) is not null;
    }
}

/// <summary>What to say after a start was attempted: whether it began, and the sentence for the window.</summary>
public sealed record LauncherResult(bool Started, string Message);
