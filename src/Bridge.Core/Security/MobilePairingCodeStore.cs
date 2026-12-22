using System.Security.Cryptography;

namespace Bridge.Core.Security;

/// <summary>A short code the phone types once, and the moment it stops working.</summary>
public sealed record MobilePairingCodeState(string Code, DateTimeOffset ExpiresAt)
{
    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt;
}

/// <summary>
/// The one-time code that turns a phone into a mobile session.
///
/// It exists because the alternative - the session token in the link - puts a long-lived secret in a URL,
/// and a URL ends up in the tunnel provider's request log, in a screenshot and in a chat message. A code
/// that dies the moment it is used costs nothing when it leaks, and the long-lived token never leaves the
/// cookie it was set in.
///
/// The alphabet has no 0/O/1/I: this is read off a laptop screen and typed on a phone.
/// </summary>
public static class MobilePairingCodeStore
{
    private const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    public const int Length = 8;

    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, "mobile.pairing");

    public static MobilePairingCodeState Mint(string dataDirectory, DateTimeOffset now, int lifetimeMinutes = 10)
    {
        var code = new char[Length];
        for (var i = 0; i < code.Length; i++) code[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];

        var state = new MobilePairingCodeState(new string(code), now.AddMinutes(Math.Clamp(lifetimeMinutes, 1, 60)));
        Directory.CreateDirectory(dataDirectory);
        var path = PathFor(dataDirectory);
        File.WriteAllText(path, state.Code + "\n" + state.ExpiresAt.ToString("O") + "\n");
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception)
        {
            // Same reasoning as the session token: a file mode that cannot be set does not stop the page.
        }
        return state;
    }

    public static MobilePairingCodeState? Read(string dataDirectory)
    {
        var path = PathFor(dataDirectory);
        if (!File.Exists(path)) return null;
        string[] lines;
        try { lines = File.ReadAllLines(path); }
        catch (IOException) { return null; }
        if (lines.Length < 2 || lines[0].Trim().Length == 0) return null;
        if (!DateTimeOffset.TryParse(lines[1].Trim(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var expires))
            return null;
        return new MobilePairingCodeState(lines[0].Trim(), expires);
    }

    /// <summary>
    /// True at most once per code. A wrong or expired code leaves the file alone, so a typo does not burn
    /// the code the owner is looking at; a code that is accepted is deleted before the caller is told yes.
    /// </summary>
    public static bool Redeem(string dataDirectory, string? code, DateTimeOffset now)
    {
        var state = Read(dataDirectory);
        if (state is null || state.IsExpired(now)) return false;
        var typed = (code ?? "").Trim().ToUpperInvariant();
        if (typed.Length == 0 || !FixedTimeEquals(state.Code, typed)) return false;

        try { File.Delete(PathFor(dataDirectory)); }
        catch (IOException) { return false; }
        return true;
    }

    private static bool FixedTimeEquals(string expected, string provided)
    {
        if (expected.Length != provided.Length) return false;
        var difference = 0;
        for (var i = 0; i < expected.Length; i++) difference |= expected[i] ^ provided[i];
        return difference == 0;
    }
}
