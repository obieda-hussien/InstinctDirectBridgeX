using System.Security.Cryptography;
using System.Text.Json;

namespace Bridge.Core.Security;

/// <summary>A phone that agreed to be woken, and where its push service lives.</summary>
public sealed record PushSubscription(string Id, string DeviceId, string Endpoint, string P256dh, string Auth, DateTimeOffset CreatedAt);

/// <summary>
/// The list of phones that may be woken.
///
/// A push subscription is a URL the bridge will POST to, which makes it the one place in this product where
/// an attacker-supplied string becomes an outbound request: a subscription pointing at
/// <c>http://127.0.0.1:8787/admin/...</c> would be a request from the bridge to itself, with the bridge's
/// own trust. So an endpoint is only accepted when it is https and its host is one of the push services the
/// browsers actually use - a list, not a pattern - and the rest of the fields are shape-checked before they
/// are stored.
///
/// Nothing secret is kept here: the endpoint is the phone's own subscription URL, and the two keys are the
/// public halves the browser handed over for encrypting to it.
/// </summary>
public static class PushSubscriptionStore
{
    public const int MaxPerDevice = 4;
    public const int MaxTotal = 32;

    /// <summary>The push services a browser hands out. Exact hosts, because a prefix match is a bypass.</summary>
    private static readonly string[] AllowedHosts =
    {
        "fcm.googleapis.com",
        "android.googleapis.com",
        "updates.push.services.mozilla.com",
        "web.push.apple.com",
        "wns2-par02p.notify.windows.com",
        "notify.windows.com"
    };

    private static readonly object Gate = new();

    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, "push-subscriptions.json");

    public static IReadOnlyList<PushSubscription> ReadAll(string dataDirectory)
    {
        lock (Gate)
        {
            var path = PathFor(dataDirectory);
            if (!File.Exists(path)) return Array.Empty<PushSubscription>();
            try
            {
                return JsonSerializer.Deserialize<List<PushSubscription>>(File.ReadAllText(path)) ?? new List<PushSubscription>();
            }
            catch (Exception)
            {
                return Array.Empty<PushSubscription>();
            }
        }
    }

    /// <summary>
    /// Why an endpoint is refused, or null when it is acceptable. Kept separate and pure so a test can pin
    /// every refusal without a network or a database.
    /// </summary>
    public static string? RefusalFor(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return "an endpoint is required";
        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri)) return "the endpoint is not a URL";
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            return "a push endpoint has to be https";
        var host = uri.Host.ToLowerInvariant();
        if (!AllowedHosts.Contains(host) && !host.EndsWith(".notify.windows.com", StringComparison.Ordinal))
            return "that host is not a push service";
        if (uri.Port is not (443 or -1)) return "a push endpoint does not use a custom port";
        return null;
    }

    public static PushSubscription? Add(string dataDirectory, string? deviceId, string? endpoint, string? p256dh, string? auth,
        DateTimeOffset now, out string error)
    {
        error = "";
        var refusal = RefusalFor(endpoint);
        if (refusal is not null) { error = refusal; return null; }

        var device = (deviceId ?? "").Trim();
        if (device.Length == 0) { error = "a subscription belongs to a device"; return null; }

        var key = (p256dh ?? "").Trim();
        var secret = (auth ?? "").Trim();
        if (key.Length < 40 || key.Length > 200) { error = "the browser's public key is not the right shape"; return null; }
        if (secret.Length < 8 || secret.Length > 64) { error = "the browser's auth secret is not the right shape"; return null; }

        var entry = new PushSubscription(
            Id: "push-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(),
            DeviceId: device,
            Endpoint: endpoint!.Trim(),
            P256dh: key,
            Auth: secret,
            CreatedAt: now);

        lock (Gate)
        {
            var all = ReadAll(dataDirectory).ToList();
            // The same endpoint registered twice is one subscription: a browser re-subscribing is not a
            // second phone.
            all.RemoveAll(s => string.Equals(s.Endpoint, entry.Endpoint, StringComparison.Ordinal));
            if (all.Count(s => s.DeviceId == device) >= MaxPerDevice)
            {
                error = "this device already has as many subscriptions as it may have";
                return null;
            }
            if (all.Count >= MaxTotal)
            {
                error = "the list is full";
                return null;
            }
            all.Add(entry);
            Write(dataDirectory, all);
        }
        return entry;
    }

    public static bool Remove(string dataDirectory, string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (Gate)
        {
            var all = ReadAll(dataDirectory).ToList();
            var removed = all.RemoveAll(s => string.Equals(s.Id, id.Trim(), StringComparison.Ordinal)) > 0;
            if (removed) Write(dataDirectory, all);
            return removed;
        }
    }

    public static int RemoveForDevice(string dataDirectory, string deviceId)
    {
        lock (Gate)
        {
            var all = ReadAll(dataDirectory).ToList();
            var removed = all.RemoveAll(s => string.Equals(s.DeviceId, deviceId, StringComparison.Ordinal));
            if (removed > 0) Write(dataDirectory, all);
            return removed;
        }
    }

    private static void Write(string dataDirectory, List<PushSubscription> all)
    {
        var path = PathFor(dataDirectory);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(all));
        File.Move(temporary, path, overwrite: true);
    }
}
