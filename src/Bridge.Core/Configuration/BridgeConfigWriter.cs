using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bridge.Core.Configuration;

/// <summary>
/// Writes back the few settings the dashboard owns. The config file is read at startup and never
/// reloaded, so a setting changed from the window has to be persisted here and applied to the running
/// options object, or it disappears on the next start.
///
/// Only the named key is touched: every other line of the file, including keys this build does not
/// know about, is carried through untouched.
/// </summary>
public static class BridgeConfigWriter
{
    /// <summary>
    /// Sets (or, with null or blank, removes) Tunnel:PublicHostname and returns the file written.
    /// </summary>
    public static string SetTunnelPublicHostname(string dataDirectory, string? hostname)
    {
        var path = BridgeConfigLoader.WriteDefaultConfigIfMissing(dataDirectory);
        var root = Read(path);

        if (root["Tunnel"] is not JsonObject tunnel)
        {
            tunnel = new JsonObject();
            root["Tunnel"] = tunnel;
        }

        if (string.IsNullOrWhiteSpace(hostname)) tunnel.Remove("PublicHostname");
        else tunnel["PublicHostname"] = hostname!.Trim();

        Write(path, root);
        return path;
    }

    /// <summary>
    /// Sets Mobile:Enabled and returns the file written. The phone page used to be a hand edit and a
    /// restart; this is the edit, and the host applies it to the running options so the restart is not
    /// needed either.
    /// </summary>
    public static string SetMobileEnabled(string dataDirectory, bool enabled)
    {
        var path = BridgeConfigLoader.WriteDefaultConfigIfMissing(dataDirectory);
        var root = Read(path);

        if (root["Mobile"] is not JsonObject mobile)
        {
            mobile = new JsonObject();
            root["Mobile"] = mobile;
        }
        mobile["Enabled"] = enabled;

        Write(path, root);
        return path;
    }

    private static JsonObject Read(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            // A file this build cannot parse is not overwritten in place: refuse rather than replace
            // the owner's settings with a two-key object.
            throw new InvalidOperationException(
                "bridge.config.json is not valid JSON, so it was left untouched. Fix it by hand, then save again.");
        }
    }

    private static void Write(string path, JsonObject root)
    {
        var text = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, text);
        File.Move(temporary, path, overwrite: true);
    }
}
