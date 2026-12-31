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
///
/// Three things about this file come from a machine where every piece was in place and the card stayed grey:
/// a key is written and then read back (a write that silently did nothing used to look exactly like a write), the
/// key list covers the Chrome channels and the Chromium browsers a person may actually be running (a stable
/// Chrome key is invisible to Chrome Beta), and Inspect() exists so one command can say which of those is true.
/// </summary>
public static class BrowserHostRegistration
{
    public const string HostName = "com.instinct.bridge";

    /// <summary>The extension's id, pinned by the key in its manifest. Read from the installed copy when it is
    /// there, so the id has one source of truth and a store build later only changes that file.</summary>
    public const string FallbackExtensionId = "ablgppelbcfiifpojojggmkcpcdohjcn";

    /// <summary>Every browser that reads this key, including the release channels. A browser reads the value
    /// under its own name only: a person running Chrome Beta finds nothing under "Google\Chrome", and the
    /// symptom is indistinguishable from a missing install.</summary>
    public static readonly IReadOnlyList<string> BrowserKeys = new[]
    {
        @"Software\Google\Chrome\NativeMessagingHosts\" + HostName,
        @"Software\Google\Chrome Beta\NativeMessagingHosts\" + HostName,
        @"Software\Google\Chrome Dev\NativeMessagingHosts\" + HostName,
        @"Software\Google\Chrome SxS\NativeMessagingHosts\" + HostName,
        @"Software\Chromium\NativeMessagingHosts\" + HostName,
        @"Software\Microsoft\Edge\NativeMessagingHosts\" + HostName,
        @"Software\Microsoft\Edge Beta\NativeMessagingHosts\" + HostName,
        @"Software\Microsoft\Edge Dev\NativeMessagingHosts\" + HostName,
        @"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\" + HostName,
        @"Software\Vivaldi\NativeMessagingHosts\" + HostName
    };

    public static string ManifestPath(string installDirectory) =>
        Path.Combine(installDirectory, HostName + ".json");

    /// <summary>Where an install records what it managed to register, so a support check can tell an install that
    /// registered from one that was only half-written.</summary>
    public static string ReceiptPath(string installDirectory) =>
        Path.Combine(installDirectory, "browser-host.json");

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

    public sealed record Result(string Manifest, IReadOnlyList<string> Written, IReadOnlyList<string> Failed, string Receipt);

    /// <summary>
    /// Writes the manifest and every browser key, reads each one back, and writes a receipt. A key that cannot be
    /// created is reported rather than skipped: the installer turns "nothing could be registered" into a failed
    /// install, because a browser card that never turns green is worse than an install that says why.
    /// </summary>
    public static Result Register(string installDirectory, string executablePath)
    {
        var manifest = ManifestPath(installDirectory);
        Directory.CreateDirectory(installDirectory);
        File.WriteAllText(manifest, ManifestJson(executablePath, ExtensionId(installDirectory)));

        var written = new List<string>();
        var failed = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var key in BrowserKeys)
            {
                var label = @"HKCU\" + key;
                try
                {
                    using var registry = Registry.CurrentUser.CreateSubKey(key);
                    if (registry is null)
                    {
                        failed.Add(label + " (the key could not be created)");
                        continue;
                    }
                    registry.SetValue(null, manifest, RegistryValueKind.String);
                    // Read back in the same breath: CreateSubKey answering with a key it cannot write is how a
                    // registration silently disappears, and the next thing the person sees is a grey card.
                    var readBack = registry.GetValue(null) as string;
                    if (!string.Equals(readBack, manifest, StringComparison.OrdinalIgnoreCase))
                    {
                        failed.Add(label + " (it reads '" + (readBack ?? "") + "' after the write)");
                        continue;
                    }
                    written.Add(label);
                }
                catch (Exception exception) when (exception is System.Security.SecurityException
                    or UnauthorizedAccessException or IOException)
                {
                    failed.Add(label + " (" + exception.GetType().Name + ")");
                }
            }
        }

        var receipt = ReceiptPath(installDirectory);
        var lines = new List<string>
        {
            "manifest " + manifest,
            "executable " + executablePath,
            "extension " + ExtensionId(installDirectory),
            "registered " + DateTimeOffset.UtcNow.ToString("O")
        };
        lines.AddRange(written.Select(key => "key " + key));
        lines.AddRange(failed.Select(item => "failed " + item));
        try { File.WriteAllLines(receipt, lines); } catch (IOException) { }
        return new Result(manifest, written, failed, receipt);
    }

    /// <summary>Undoes Register: the manifest, the receipt and the keys. A key that was never written is not an
    /// error, and a browser that is not installed keeps its own keys untouched.</summary>
    public static IReadOnlyList<string> Unregister(string installDirectory)
    {
        var removed = new List<string>();
        foreach (var file in new[] { ManifestPath(installDirectory), ReceiptPath(installDirectory) })
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                    removed.Add(file);
                }
            }
            catch (IOException) { }
        }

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

    public sealed record Inspection(IReadOnlyList<string> Lines, bool Healthy);

    /// <summary>
    /// What a browser will actually find, in the words of the thing that failed. This is the answer to "the
    /// extension is installed and the card is still grey": it names the manifest, the executable it points at,
    /// the origin it allows, and every registry key with the value it currently holds.
    /// </summary>
    public static Inspection Inspect(string installDirectory)
    {
        var lines = new List<string>();
        var healthy = true;
        var manifest = ManifestPath(installDirectory);
        var extension = ExtensionId(installDirectory);

        lines.Add("install    " + installDirectory);
        lines.Add("extension  " + extension + (File.Exists(Path.Combine(installDirectory, "browser-extension", "ID.txt"))
            ? " (from the installed copy)"
            : " (pinned: no browser-extension\\ID.txt here)"));

        if (!File.Exists(manifest))
        {
            lines.Add("manifest   " + manifest + " (missing)");
            healthy = false;
        }
        else
        {
            lines.Add("manifest   " + manifest);
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                var root = document.RootElement;
                var path = root.TryGetProperty("path", out var pathElement) ? pathElement.GetString() ?? "" : "";
                var origins = root.TryGetProperty("allowed_origins", out var originsElement)
                    && originsElement.ValueKind == JsonValueKind.Array
                    ? originsElement.EnumerateArray().Select(item => item.GetString() ?? "").ToArray()
                    : Array.Empty<string>();
                var type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() ?? "" : "";

                lines.Add("  path     " + (path.Length == 0 ? "(none)" : path + (File.Exists(path) ? "" : " (missing)")));
                if (path.Length == 0 || !File.Exists(path)) healthy = false;
                lines.Add("  type     " + (type == "stdio" ? "stdio" : type + " (has to be stdio)"));
                if (type != "stdio") healthy = false;
                var wanted = "chrome-extension://" + extension + "/";
                lines.Add("  origins  " + (origins.Length == 0 ? "(none)" : string.Join(", ", origins)));
                if (!origins.Contains(wanted, StringComparer.Ordinal))
                {
                    lines.Add("           the installed extension is " + wanted + ", which is not allowed");
                    healthy = false;
                }
            }
            catch (JsonException exception)
            {
                lines.Add("  the manifest is not JSON: " + exception.Message);
                healthy = false;
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            lines.Add("keys       (the registry is Windows only; on this machine the browser reads no key)");
            return new Inspection(lines, healthy);
        }

        var pointing = 0;
        foreach (var key in BrowserKeys)
        {
            string? value = null;
            try { value = Registry.CurrentUser.OpenSubKey(key)?.GetValue(null) as string; }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException) { }
            if (string.Equals(value, manifest, StringComparison.OrdinalIgnoreCase))
            {
                pointing++;
                lines.Add("key        HKCU\\" + key + " -> the manifest");
            }
            else if (string.IsNullOrEmpty(value))
            {
                lines.Add("key        HKCU\\" + key + " (absent)");
            }
            else
            {
                lines.Add("key        HKCU\\" + key + " -> " + value + " (not this install)");
            }
        }
        if (pointing == 0)
        {
            lines.Add("           no browser key points at this install, so no browser can start the host");
            healthy = false;
        }
        else
        {
            lines.Add("           " + pointing + " of " + BrowserKeys.Count + " keys point at this install");
        }
        return new Inspection(lines, healthy);
    }
}
