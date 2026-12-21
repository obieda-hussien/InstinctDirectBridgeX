using Bridge.Core.Configuration;

namespace Bridge.Mcp.Runtime;

/// <summary>
/// "Bring the tunnel back up on its own after a restart", stored as a file rather than a database row.
///
/// Two reasons for the file. It is read by <see cref="TunnelSupervisor"/> while the host is starting,
/// before anything has opened the database, and a flag that decides whether this machine goes on the
/// internet should not depend on a successful migration. And it is the one piece of tunnel state a
/// person may need to fix by hand on a machine they cannot start the window on: delete the file and the
/// tunnel stops coming back.
///
/// It is false until the owner has connected the tunnel by hand at least once. That is the property
/// worth keeping: a bridge that has never been exposed cannot start exposing itself after a reboot.
///
/// Do not "tidy" this into the settings table. The rule it encodes is that a switch deciding whether a
/// machine goes on the internet must not depend on a database migration having run, and it has to be
/// readable - and removable - on a machine whose window will not open.
/// </summary>
public static class TunnelAutoConnect
{
    private static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, "tunnel", "auto-connect");

    public static bool Read(string dataDirectory)
    {
        try
        {
            var path = PathFor(dataDirectory);
            if (!File.Exists(path)) return false;
            return File.ReadAllText(path).Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // An unreadable flag is "no": the safe direction is not exposing the machine.
            return false;
        }
    }

    public static void Write(string dataDirectory, bool enabled)
    {
        var path = PathFor(dataDirectory);
        var directory = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
        File.WriteAllText(path, enabled ? "true" : "false");
    }
}
