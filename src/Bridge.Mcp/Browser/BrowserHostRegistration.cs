using System.Text.Json;
using Microsoft.Win32;

namespace Bridge.Mcp.Browser;

/// <summary>
/// Tells Chrome and Edge where the native host is.
///
/// The installer copies the extension; this writes the two things a browser needs before it will start a host at
/// all: a manifest file naming the executable and the one extension allowed to talk to it, and a registry value
/// per browser that points at that manifest. Both live under the user's own hive, so nothing here needs
/// elevation, and uninstalling is the same list walked backwards.
///
/// It lives in the bridge rather than in the installer script because the manifest is JSON containing Windows
/// paths: written by hand in NSIS it is a quoting accident waiting to happen, and written here it is testable
/// without installing anything.
/// </summary>
public static class BrowserHostRegistration
{
    public const string HostName = "com.instinct.bridge";

    /// <summary>The extension's id, pinned by the key in its manifest. Read from the installed copy when it is
    /// there, so the id has one source of truth and a store build later only changes that file.</summary>
    public const string FallbackExtensionId = "ablgppelbcfiifpojojggmkcpcdohjcn";

    /// <summary>Every browser that reads this key. Chromium is here because the e2e loads the extension in it;
    /// Edge because it is the other browser the owner actually opens.</summary>
    public static readonly IReadOnlyList<string> BrowserKeys = new[]
    {
        @"Software\Google\Chrome\NativeMessagingHosts\" + HostName,
        @"Software\Microsoft\Edge\NativeMessagingHosts\" + HostName,
        @"Software\Chromium\NativeMessagingHosts\" + HostName
    };

    public static string ManifestPath(string installDirectory) =>
        Path.Combine(installDirectory, HostName + ".json");

    /// <summary>The manifest's text. Absolute path to the executable, stdio transport, and exactly one origin:
    /// a manifest that allowed two would let a second extension answer for the first.</summary>
    public static string ManifestJson(string executablePath, string extensionId) =>
        JsonSerializer.Serialize(new
        {
            name = HostName,
            description = Bridge.Core.Runtime.BridgeIdentity.DisplayName,
            path = executablePath,
            type = "stdio",
            allowed_origins = new[] { "chrome-extension://" + extensionId + "/" }
        }, new JsonSerializerOptions { WriteIndented = true });

    /// <summary>The extension id from the installed copy, or the pinned one when that file is missing.</summary>
    public static string ExtensionId(string installDirectory)
    {
        var file = Path.Combine(installDirectory, "browser-extension", "ID.txt");
        try
        {
            if (File.Exists(file))
            {
                var id = File.ReadAllText(file).Trim();
                if (id.Length == 32 && id.All(char.IsAsciiLetterOrDigit)) return id;
            }
        }
        catch (IOException) { }
        return FallbackExtensionId;
    }

    /// <summary>
    /// Writes the manifest and the three registry values. Returns the paths and keys it touched, so the caller
    /// can report them and an uninstall can undo exactly what an install did.
    /// </summary>
    public static IReadOnlyList<string> Register(string installDirectory, string executablePath)
    {
        var manifest = ManifestPath(installDirectory);
        Directory.CreateDirectory(installDirectory);
        File.WriteAllText(manifest, ManifestJson(executablePath, ExtensionId(installDirectory)));

        var written = new List<string> { manifest };
        if (!OperatingSystem.IsWindows()) return written;

        foreach (var key in BrowserKeys)
        {
            using var registry = Registry.CurrentUser.CreateSubKey(key);
            registry?.SetValue(null, manifest, RegistryValueKind.String);
            written.Add(@"HKCU\" + key);
        }
        return written;
    }

    /// <summary>Undoes Register: the manifest and the keys. A key that was never written is not an error, and a
    /// browser that is not installed keeps its own keys untouched.</summary>
    public static IReadOnlyList<string> Unregister(string installDirectory)
    {
        var removed = new List<string>();
        var manifest = ManifestPath(installDirectory);
        try
        {
            if (File.Exists(manifest))
            {
                File.Delete(manifest);
                removed.Add(manifest);
            }
        }
        catch (IOException) { }

        if (!OperatingSystem.IsWindows()) return removed;

        foreach (var key in BrowserKeys)
        {
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
                removed.Add(@"HKCU\" + key);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException) { }
        }
        return removed;
    }
}
