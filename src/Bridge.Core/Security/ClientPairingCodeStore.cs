using System.Security.Cryptography;

namespace Bridge.Core.Security;

/// <summary>A one-time code for an agent, and the moment it stops working.</summary>
public sealed record ClientPairingCodeState(string Code, DateTimeOffset ExpiresAt)
{
    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt;
}

/// <summary>
/// The client pairing code, kept in the clear for as long as it lives.
///
/// The code itself is stored hashed where it is redeemed, and a hash cannot be shown to anyone. But the
/// owner needs to be able to hand the code over without assembling anything, and the phone page is the one
/// place he always has open. So the plaintext copy lives here, for the five minutes the code is worth
/// anything, and is deleted the moment it is redeemed - the same lifetime and the same single use as the
/// hash, with one extra place it exists.
///
/// It is not a token and cannot act: it turns into a session only by being redeemed at /pair, once, and it
/// is never sent anywhere but this machine's own phone page, sealed to that phone's key.
/// </summary>
public static class ClientPairingCodeStore
{
    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, "client.code");

    public static ClientPairingCodeState Mint(string dataDirectory, string code, DateTimeOffset expiresAt)
    {
        var state = new ClientPairingCodeState(code, expiresAt);
        try
        {
            Directory.CreateDirectory(dataDirectory);
            var path = PathFor(dataDirectory);
            File.WriteAllText(path, state.Code + "\n" + state.ExpiresAt.ToString("O") + "\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (IOException)
        {
            // A code that cannot be written down still works; it just cannot be shown on the page.
        }
        return state;
    }

    /// <summary>The code still worth showing, or null when there is none or it has expired.</summary>
    public static ClientPairingCodeState? Read(string dataDirectory, DateTimeOffset now)
    {
        var path = PathFor(dataDirectory);
        if (!File.Exists(path)) return null;
        string[] lines;
        try { lines = File.ReadAllLines(path); }
        catch (IOException) { return null; }
        if (lines.Length < 2 || lines[0].Trim().Length == 0) return null;
        if (!DateTimeOffset.TryParse(lines[1].Trim(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var expires))
            return null;
        var state = new ClientPairingCodeState(lines[0].Trim(), expires);
        return state.IsExpired(now) ? null : state;
    }

    /// <summary>Forgets the code: it was redeemed, or a newer one replaced it.</summary>
    public static void Clear(string dataDirectory)
    {
        try { File.Delete(PathFor(dataDirectory)); }
        catch (IOException) { /* the file outliving its code costs nothing: Read refuses an expired one */ }
    }
}
