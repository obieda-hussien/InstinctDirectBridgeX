using System.Security.Cryptography;
using System.Text.Json;

namespace Bridge.Core.Security;

/// <summary>
/// One phone that paired, and what it is allowed to be: a label the owner can recognise, when it paired,
/// when it was last used, and when it stops working on its own.
/// </summary>
public sealed record MobileSessionState(
    string Id, string Token, string Label, DateTimeOffset CreatedAt, DateTimeOffset LastUsedAt, DateTimeOffset ExpiresAt,
    string? PublicKey = null,
    /// <summary>
    /// The phone's ECDH public key, which the page registers at pairing. The bridge encrypts the page's
    /// contents to it, so what travels through the tunnel provider is ciphertext: it can drop it, and it
    /// can see how large it is, and that is all. A separate key from the signing one on purpose - an
    /// ECDSA key signs and cannot derive a shared secret.
    /// </summary>
    string? StateKey = null,
    /// <summary>
    /// The device this session was paired on. A second cookie carries the same value, and a request that
    /// has the session token without it is not this phone: a token copied out of one place is not enough
    /// to open the page from another.
    /// </summary>
    string? DeviceId = null,
    /// <summary>When the token was last replaced. A session that is used rotates on its own.</summary>
    DateTimeOffset? RotatedAt = null,
    /// <summary>How long this session lives from its last rotation, in hours.</summary>
    int LifetimeHours = 12)
{
    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt;
}

/// <summary>
/// The phones that may open the mobile page.
///
/// It is a list rather than one token because the owner asked for one thing above all: a line that says
/// who is connected from a phone and when, with a way to cut a session off in one press. A single shared
/// token cannot answer "which phone", and revoking it would log out the phone in his hand to get rid of
/// the one he does not recognise.
///
/// The token itself never leaves the cookie it was set in. Nothing here is logged.
/// </summary>
public static class MobileSessionStore
{
    private static readonly object Gate = new();

    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, "mobile.sessions.json");

    public static IReadOnlyList<MobileSessionState> ReadAll(string dataDirectory)
    {
        lock (Gate)
        {
            var path = PathFor(dataDirectory);
            if (!File.Exists(path)) return Array.Empty<MobileSessionState>();
            try
            {
                var list = JsonSerializer.Deserialize<List<MobileSessionState>>(File.ReadAllText(path));
                return list is null ? Array.Empty<MobileSessionState>() : list;
            }
            catch (Exception)
            {
                // An unreadable file is treated as no sessions: the owner pairs the phone again, which is
                // recoverable, while serving a session from a half-written file is not.
                return Array.Empty<MobileSessionState>();
            }
        }
    }

    public static MobileSessionState Create(string dataDirectory, string? label, int lifetimeHours, DateTimeOffset now)
    {
        var hours = Math.Clamp(lifetimeHours, 1, 24 * 365);
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var session = new MobileSessionState(
            Id: "ms-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(),
            Token: token,
            Label: Clean(label),
            CreatedAt: now,
            LastUsedAt: now,
            ExpiresAt: now.AddHours(hours),
            DeviceId: Convert.ToBase64String(RandomNumberGenerator.GetBytes(18))
                .Replace('+', '-').Replace('/', '_').TrimEnd('='),
            RotatedAt: now,
            LifetimeHours: hours);

        lock (Gate)
        {
            var all = ReadAll(dataDirectory).Where(s => !s.IsExpired(now)).ToList();
            all.Add(session);
            Write(dataDirectory, all);
        }
        return session;
    }

    /// <summary>The live session that owns this token, or null when the token is wrong, expired or revoked.</summary>
    public static MobileSessionState? Find(string dataDirectory, string? token, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        foreach (var session in ReadAll(dataDirectory))
            if (!session.IsExpired(now) && FixedTimeEquals(session.Token, token)) return session;
        return null;
    }

    /// <summary>
    /// Replaces the session token when it is old enough, and pushes the expiry out: a phone that is used
    /// every day keeps working, and a token that leaked stops working the next time the real phone opens
    /// the page. Returns the session as it now stands, or null when the token is not a live session.
    /// </summary>
    public static MobileSessionState? Rotate(string dataDirectory, string? token, DateTimeOffset now,
        TimeSpan? minimumAge = null)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        lock (Gate)
        {
            var all = ReadAll(dataDirectory).ToList();
            var index = all.FindIndex(s => FixedTimeEquals(s.Token, token));
            if (index < 0) return null;
            var session = all[index];
            if (session.IsExpired(now)) return null;

            var rotatedAt = session.RotatedAt ?? session.CreatedAt;
            // Half the session's own lifetime, so a short session renews before it dies rather than at the
            // same moment: a one hour session rotates at thirty minutes, and a token that is never used
            // still stops working an hour after its last rotation.
            var age = minimumAge ?? TimeSpan.FromMinutes(Math.Max(5, session.LifetimeHours * 60 / 2));
            if (now - rotatedAt < age) return session;

            var fresh = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                .Replace('+', '-').Replace('/', '_').TrimEnd('=');
            var updated = session with
            {
                Token = fresh,
                RotatedAt = now,
                LastUsedAt = now,
                ExpiresAt = now.AddHours(Math.Clamp(session.LifetimeHours, 1, 24 * 365))
            };
            all[index] = updated;
            Write(dataDirectory, all);
            return updated;
        }
    }

    /// <summary>
    /// Records that a session was used, at most once per interval: the page refreshes itself every five
    /// seconds, and a disk write per refresh would be a lot of writing for one line in the dashboard.
    /// </summary>
    public static void Touch(string dataDirectory, string? token, DateTimeOffset now, TimeSpan? minimumInterval = null)
    {
        var interval = minimumInterval ?? TimeSpan.FromMinutes(1);
        lock (Gate)
        {
            var all = ReadAll(dataDirectory).ToList();
            var index = all.FindIndex(s => s.Token == token);
            if (index < 0) return;
            if (now - all[index].LastUsedAt < interval) return;
            all[index] = all[index] with { LastUsedAt = now };
            Write(dataDirectory, all);
        }
    }

    /// <summary>
    /// The phone's public key, registered by the phone itself. The private half never leaves the browser:
    /// an approval signed with it is the only thing this key is for.
    /// </summary>
    public static bool SetPublicKey(string dataDirectory, string? token, string? publicKey)
    {
        if (string.IsNullOrWhiteSpace(publicKey)) return false;
        lock (Gate)
        {
            var all = ReadAll(dataDirectory).ToList();
            var index = all.FindIndex(s => s.Token == token);
            if (index < 0) return false;
            all[index] = all[index] with { PublicKey = publicKey };
            Write(dataDirectory, all);
            return true;
        }
    }

    /// <summary>Records the public half of the phone's key-agreement key, against that session only.</summary>
    public static bool SetStateKey(string dataDirectory, string? token, string? stateKey)
    {
        if (string.IsNullOrWhiteSpace(stateKey)) return false;
        lock (Gate)
        {
            var all = ReadAll(dataDirectory).ToList();
            var index = all.FindIndex(s => s.Token == token);
            if (index < 0) return false;
            all[index] = all[index] with { StateKey = stateKey };
            Write(dataDirectory, all);
            return true;
        }
    }

    /// <summary>Cuts one phone off. Returns false when there was no such session, so the caller can say so.</summary>
    public static bool Revoke(string dataDirectory, string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (Gate)
        {
            var all = ReadAll(dataDirectory).ToList();
            var removed = all.RemoveAll(s => string.Equals(s.Id, id, StringComparison.Ordinal)) > 0;
            if (removed) Write(dataDirectory, all);
            return removed;
        }
    }

    /// <summary>Every phone, gone. What the dashboard does when it cannot tell which one to blame.</summary>
    public static int RevokeAll(string dataDirectory)
    {
        lock (Gate)
        {
            var count = ReadAll(dataDirectory).Count;
            Write(dataDirectory, new List<MobileSessionState>());
            return count;
        }
    }

    private static void Write(string dataDirectory, List<MobileSessionState> sessions)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = PathFor(dataDirectory);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(sessions));
        File.Move(temporary, path, overwrite: true);
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception)
        {
            // Same rule as the token file: a mode that cannot be set does not stop the page.
        }
    }

    private static string Clean(string? label)
    {
        var text = (label ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        if (text.Length == 0) return "a phone";
        return text.Length > 40 ? text[..40] : text;
    }

    private static bool FixedTimeEquals(string expected, string provided)
    {
        if (expected.Length != provided.Length) return false;
        var difference = 0;
        for (var i = 0; i < expected.Length; i++) difference |= expected[i] ^ provided[i];
        return difference == 0;
    }
}
