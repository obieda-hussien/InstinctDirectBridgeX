using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Bridge.Core.Data;
using Bridge.Core.Configuration;

namespace Bridge.Core.Domain;

/// <summary>Stable identity for this machine. On Windows it hashes MachineGuid; elsewhere a persisted GUID file.</summary>
public static class DeviceIdentity
{
    public static DeviceInfo ResolveAndPersist(BridgeDatabase db, BridgeOptions options)
    {
        var machineGuid = ReadMachineGuid(options.DataDirectory);
        var os = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsMacOS() ? "macOS" : "Unknown";
        var osVersion = Environment.OSVersion.Version.ToString();
        var arch = RuntimeInformation.OSArchitecture.ToString();
        var user = Environment.UserName;
        var elevated = IsElevated();
        var name = string.IsNullOrWhiteSpace(options.DeviceName) ? Environment.MachineName : options.DeviceName;

        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(machineGuid + "|" + BridgePaths.ProductName)))[..32].ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;

        using var conn = db.Open();
        var existing = Sql.Query(conn, "SELECT * FROM device WHERE id=$id", r => new DeviceInfo(
            r.GetString(r.GetOrdinal("id")),
            r.GetString(r.GetOrdinal("machine_guid")),
            r.GetString(r.GetOrdinal("name")),
            r.GetString(r.GetOrdinal("os")),
            r.GetString(r.GetOrdinal("os_version")),
            r.GetString(r.GetOrdinal("architecture")),
            r.GetString(r.GetOrdinal("user_name")),
            r.GetBool("is_elevated"),
            DateTimeOffset.Parse(r.GetString(r.GetOrdinal("first_seen"))),
            DateTimeOffset.Parse(r.GetString(r.GetOrdinal("last_seen")))), ("$id", id));

        var firstSeen = existing.Count > 0 ? existing[0].FirstSeen : now;

        Sql.Exec(conn, """
            INSERT INTO device (id, machine_guid, name, os, os_version, architecture, user_name, is_elevated, first_seen, last_seen)
            VALUES ($id, $guid, $name, $os, $ver, $arch, $user, $elev, $first, $last)
            ON CONFLICT(id) DO UPDATE SET
                name=$name, os=$os, os_version=$ver, architecture=$arch,
                user_name=$user, is_elevated=$elev, last_seen=$last
            """,
            ("$id", id), ("$guid", machineGuid), ("$name", name), ("$os", os), ("$ver", osVersion),
            ("$arch", arch), ("$user", user), ("$elev", elevated ? 1 : 0),
            ("$first", firstSeen.ToString("O")), ("$last", now.ToString("O")));

        return new DeviceInfo(id, machineGuid, name, os, osVersion, arch, user, elevated, firstSeen, now);
    }

    private static string ReadMachineGuid(string dataDirectory)
    {
        var cache = Path.Combine(dataDirectory, "machine-id.txt");
        if (File.Exists(cache))
        {
            var cached = File.ReadAllText(cache).Trim();
            if (cached.Length > 0) return cached;
        }

        string value = "";
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                value = key?.GetValue("MachineGuid") as string ?? "";
            }
            catch { value = ""; }
        }
        if (string.IsNullOrWhiteSpace(value) && OperatingSystem.IsLinux() && File.Exists("/etc/machine-id"))
        {
            try { value = File.ReadAllText("/etc/machine-id").Trim(); } catch { value = ""; }
        }
        if (string.IsNullOrWhiteSpace(value)) value = Guid.NewGuid().ToString("D");

        try
        {
            Directory.CreateDirectory(dataDirectory);
            File.WriteAllText(cache, value);
        }
        catch { /* cache is an optimisation only */ }
        return value;
    }

    public static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }
}
