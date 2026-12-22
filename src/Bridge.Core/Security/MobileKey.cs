using System.Text.Json;

namespace Bridge.Core.Security;

/// <summary>
/// The public half of the key a phone generates for itself.
///
/// Only the shape is checked here - an EC key on P-256 with both coordinates present - because the
/// signature check is what proves the key, and a key that cannot verify a signature is refused there.
/// What this stops is a phone registering something that is not a key at all and the bridge storing it.
/// </summary>
public static class MobileKey
{
    public static (string? Key, string? Error) Normalize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (null, "no key was sent");
        if (json.Length > 2000) return (null, "that key is too large");

        JsonDocument document;
        try { document = JsonDocument.Parse(json); }
        catch (JsonException) { return (null, "that is not JSON"); }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, "that is not a key");

            if (!root.TryGetProperty("kty", out var kty) || kty.GetString() != "EC") return (null, "only an EC key is accepted");
            if (!root.TryGetProperty("crv", out var crv) || crv.GetString() != "P-256") return (null, "only P-256 is accepted");
            if (!root.TryGetProperty("x", out var x) || !IsCoordinate(x.GetString())) return (null, "the x coordinate is missing or not base64url");
            if (!root.TryGetProperty("y", out var y) || !IsCoordinate(y.GetString())) return (null, "the y coordinate is missing or not base64url");

            // Store only the three fields that matter: a JWK can carry extras, and none of them belong in
            // a file the bridge reads back.
            var kept = JsonSerializer.Serialize(new { kty = "EC", crv = "P-256", x = x.GetString(), y = y.GetString() });
            return (kept, null);
        }
    }

    private static bool IsCoordinate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (value.Length is < 40 or > 100) return false;
        foreach (var c in value)
            if (!char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_') return false;
        return true;
    }
}
