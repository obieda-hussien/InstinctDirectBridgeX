using System.IO;
using Bridge.Core.Configuration;

namespace Bridge.Server;

/// <summary>
/// The native host's own account of what happened, in a file.
///
/// Chrome gives a host stderr and nothing else, and on Windows the host is started by the browser with no console
/// attached, so everything written there is thrown away. That is how a browser that never connects looks exactly
/// like a bridge that is not running: both are silence. This writes the same lines to a file in the data
/// directory, where the person who owns the machine can read them.
/// </summary>
internal static class NativeHostLog
{
    /// <summary>Bounded on purpose: a host that lives as long as the browser must not grow a log forever.</summary>
    private const long Limit = 512 * 1024;

    private static readonly object Gate = new();
    private static string? _path;

    /// <summary>Starts a log for this run and returns the line writer. A log that cannot be opened is not an
    /// error: stderr still gets everything, and a host that refuses to start because it cannot log is worse.</summary>
    public static Action<string> Open()
    {
        try
        {
            var data = Environment.GetEnvironmentVariable("BRIDGE_DataDirectory");
            if (string.IsNullOrWhiteSpace(data)) data = BridgePaths.DefaultDataDirectory();
            var directory = BridgePaths.LogDirectory(data);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "native-host.log");
            if (File.Exists(path) && new FileInfo(path).Length > Limit)
                File.Move(path, path + ".1", overwrite: true);
            _path = path;
        }
        catch (Exception)
        {
            _path = null;
        }
        return Write;
    }

    private static void Write(string line)
    {
        try { Console.Error.WriteLine("native host: " + line); } catch (IOException) { }
        if (_path is null) return;
        lock (Gate)
        {
            try { File.AppendAllText(_path, DateTimeOffset.UtcNow.ToString("O") + " " + line + Environment.NewLine); }
            catch (Exception) { /* a log that cannot be written must not take the host with it */ }
        }
    }
}
