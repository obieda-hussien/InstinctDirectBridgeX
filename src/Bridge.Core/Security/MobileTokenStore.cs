using System.Security.Cryptography;
using System.Text;

namespace Bridge.Core.Security;

/// <summary>The token a phone uses to read the mobile page, and the moment it stops working.</summary>
public sealed record MobileTokenState(string Token, DateTimeOffset ExpiresAt)
{
    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt;
}

/// <summary>
/// The read-only token behind the mobile page. Separate from the dashboard token on purpose: the
/// dashboard token can approve, stop and change things, and a link on a phone is the easiest thing in
/// this product to leave lying around in a browser history or a chat. This one only opens a page that
/// reads, it expires on its own, and regenerating it costs nothing else.
/// </summary>
public static class MobileTokenStore
{
    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, "mobile.token");

    public static MobileTokenState? Read(string dataDirectory)
    {
        var path = PathFor(dataDirectory);
        if (!File.Exists(path)) return null;
        string[] lines;
        try { lines = File.ReadAllLines(path); }
        catch (IOException) { return null; }
        if (lines.Length < 2 || lines[0].Trim().Length == 0) return null;
        if (!DateTimeOffset.TryParse(lines[1].Trim(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var expires))
            return null;
        return new MobileTokenState(lines[0].Trim(), expires);
    }

    /// <summary>The current token, minted if there is none. Never extends an existing one.</summary>
    public static MobileTokenState Ensure(string dataDirectory, int lifetimeDays, DateTimeOffset now) =>
        Read(dataDirectory) ?? Regenerate(dataDirectory, lifetimeDays, now);

    public static MobileTokenState Regenerate(string dataDirectory, int lifetimeDays, DateTimeOffset now)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var state = new MobileTokenState(token, now.AddDays(Math.Clamp(lifetimeDays, 1, 365)));
        Directory.CreateDirectory(dataDirectory);
        var path = PathFor(dataDirectory);
        File.WriteAllText(path, token + "\n" + state.ExpiresAt.ToString("O") + "\n");
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception)
        {
            // A file mode that cannot be set is not a reason to refuse to serve the page; on Windows the
            // data directory is already per-user.
        }
        return state;
    }

    /// <summary>Constant-time comparison, so a wrong token cannot be found one character at a time.</summary>
    public static bool Matches(string? provided, MobileTokenState? state, DateTimeOffset now)
    {
        if (state is null || string.IsNullOrEmpty(provided) || state.IsExpired(now)) return false;
        var a = Encoding.UTF8.GetBytes(provided);
        var b = Encoding.UTF8.GetBytes(state.Token);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}
