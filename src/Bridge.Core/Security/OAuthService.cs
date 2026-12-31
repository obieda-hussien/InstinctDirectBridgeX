using System.Security.Cryptography;
using System.Text;
using Bridge.Core.Configuration;
using Bridge.Core.Data;

namespace Bridge.Core.Security;

/// <summary>
/// A client that may act through the bridge. The record is the thing that carries the name a person sees, what kind of
/// client it is, what it may do and whether it has been revoked - so a card can name who made a call, and revoking one
/// client is revoking one client.
/// </summary>
public sealed record OAuthClient(
    string ClientId,
    string ClientName,
    string[] RedirectUris,
    DateTimeOffset CreatedAt,
    string Kind = OAuthService.KindRemote,
    string Access = OAuthService.AccessAsk,
    DateTimeOffset? RevokedAt = null,
    DateTimeOffset? LastSeenAt = null)
{
    public bool IsRevoked => RevokedAt is not null;
    public bool IsReadOnly => string.Equals(Access, OAuthService.AccessReadOnly, StringComparison.Ordinal);
}

public sealed record TokenResult(string AccessToken, string RefreshToken, int ExpiresIn, string Scope,
    string TokenType = "Bearer", string ClientId = "");

public sealed record TokenValidation(bool Valid, string? ClientId, string? Scope, string? Reason);

/// <summary>
/// OAuth 2.1 authorization-code flow with PKCE (S256 only), opaque bearer tokens stored hashed,
/// refresh-token rotation, and a one-time pairing code that issues the same kind of token so the
/// bridge has exactly one authorization path at runtime.
/// </summary>
public sealed class OAuthService
{
    public const string DefaultScope = "bridge";

    /// <summary>A client that connected from somewhere else.</summary>
    public const string KindRemote = "remote";
    /// <summary>The bridge's own long-lived client, which only ever talks to this machine's loopback.</summary>
    public const string KindLocal = "local";
    /// <summary>The one client an existing installation's token is migrated to.</summary>
    public const string KindOwner = "owner";

    /// <summary>Reads, and any write goes through the confirmation gate.</summary>
    public const string AccessAsk = "ask";
    /// <summary>Reads only. A write is refused with a sentence, not silently dropped.</summary>
    public const string AccessReadOnly = "read-only";

    public static readonly string[] Kinds = { KindRemote, KindLocal, KindOwner };
    public static readonly string[] Accesses = { AccessAsk, AccessReadOnly };

    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);

    private readonly BridgeDatabase _db;
    private readonly SecurityOptions _options;

    public OAuthService(BridgeDatabase db, SecurityOptions options)
    {
        _db = db;
        _options = options;
    }

    public OAuthClient RegisterClient(string clientName, IEnumerable<string> redirectUris)
    {
        var uris = redirectUris.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).Distinct().ToArray();
        if (uris.Length == 0)
            throw new InvalidOperationException("at least one redirect_uri is required");
        foreach (var uri in uris)
        {
            if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed))
                throw new InvalidOperationException("redirect_uri is not an absolute URI: " + uri);
            var loopback = parsed.IsLoopback || string.Equals(parsed.Host, "localhost", StringComparison.OrdinalIgnoreCase);
            if (parsed.Scheme != Uri.UriSchemeHttps && !(parsed.Scheme == Uri.UriSchemeHttp && loopback))
                throw new InvalidOperationException("redirect_uri must use https, or http on loopback: " + uri);
        }

        var clientId = "bridge-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var name = string.IsNullOrWhiteSpace(clientName) ? "unnamed client" : clientName.Trim();
        var now = DateTimeOffset.UtcNow;
        using var conn = _db.Open();
        Sql.Exec(conn, """
            INSERT INTO oauth_client (client_id, client_name, redirect_uris, created_at, kind, access)
            VALUES ($id, $name, $uris, $ts, $kind, $access)
            """,
            ("$id", clientId),
            ("$name", name),
            ("$uris", string.Join('\n', uris)),
            ("$ts", now.ToString("O")),
            ("$kind", KindRemote),
            ("$access", AccessAsk));

        return new OAuthClient(clientId, name, uris, now, KindRemote, AccessAsk);
    }

    public OAuthClient? GetClient(string clientId)
    {
        using var conn = _db.Open();
        var rows = Sql.Query(conn, ClientSelect + " WHERE client_id = $id", ReadClient, ("$id", clientId));
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>Every client the bridge knows, newest first. What /admin/clients shows.</summary>
    public IReadOnlyList<OAuthClient> ListClients(int limit = 100)
    {
        using var conn = _db.Open();
        return Sql.Query(conn, ClientSelect + " ORDER BY created_at DESC LIMIT $limit", ReadClient, ("$limit", Math.Clamp(limit, 1, 500)));
    }

    /// <summary>
    /// Revokes one client: the record is marked, and every live token that resolves to it is revoked with it. Nothing
    /// about another client changes - a revocation that reached across clients would be a bug wearing a safety story.
    /// Returns the client as it now stands, or null when there is no such client.
    /// </summary>
    public OAuthClient? RevokeClient(string clientId, DateTimeOffset now)
    {
        using var conn = _db.Open();
        var existing = GetClient(clientId);
        if (existing is null) return null;
        Sql.Exec(conn, "UPDATE oauth_client SET revoked_at = COALESCE(revoked_at, $ts) WHERE client_id = $id",
            ("$ts", now.ToString("O")), ("$id", clientId));
        Sql.Exec(conn, "UPDATE oauth_token SET revoked_at = COALESCE(revoked_at, $ts) WHERE client_id = $id",
            ("$ts", now.ToString("O")), ("$id", clientId));
        return GetClient(clientId);
    }

    /// <summary>Sets what a client may do. Only the two values the product offers are accepted.</summary>
    public OAuthClient? SetClientAccess(string clientId, string access)
    {
        var value = (access ?? "").Trim().ToLowerInvariant();
        if (!Accesses.Contains(value)) return null;
        using var conn = _db.Open();
        if (GetClient(clientId) is null) return null;
        Sql.Exec(conn, "UPDATE oauth_client SET access = $access WHERE client_id = $id", ("$access", value), ("$id", clientId));
        return GetClient(clientId);
    }

    /// <summary>Notes that a client was seen, so a card can say when rather than only that.</summary>
    public void TouchClient(string clientId, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return;
        using var conn = _db.Open();
        Sql.Exec(conn, "UPDATE oauth_client SET last_seen_at = $ts WHERE client_id = $id",
            ("$ts", now.ToString("O")), ("$id", clientId));
    }

    private const string ClientSelect =
        "SELECT client_id, client_name, redirect_uris, created_at, kind, access, revoked_at, last_seen_at FROM oauth_client";

    private static OAuthClient ReadClient(System.Data.Common.DbDataReader r) => new(
        r.GetString(0),
        r.GetString(1),
        r.GetString(2).Split('\n', StringSplitOptions.RemoveEmptyEntries),
        DateTimeOffset.Parse(r.GetString(3)),
        r.IsDBNull(4) ? KindRemote : r.GetString(4),
        r.IsDBNull(5) ? AccessAsk : r.GetString(5),
        r.IsDBNull(6) ? null : DateTimeOffset.Parse(r.GetString(6)),
        r.IsDBNull(7) ? null : DateTimeOffset.Parse(r.GetString(7)));

    public bool IsRedirectUriAllowed(OAuthClient client, string redirectUri)
        => client.RedirectUris.Any(u => string.Equals(u, redirectUri, StringComparison.Ordinal));

    /// <summary>Validates an authorization request and returns the code, or null with a reason.</summary>
    public (string? Code, string? Error) CreateAuthorizationCode(string clientId, string redirectUri, string codeChallenge,
        string? codeChallengeMethod, string? scope)
    {
        var client = GetClient(clientId);
        if (client is null) return (null, "unknown_client");
        if (!IsRedirectUriAllowed(client, redirectUri)) return (null, "invalid_redirect_uri");
        if (string.IsNullOrWhiteSpace(codeChallenge)) return (null, "code_challenge_required");
        if (!string.IsNullOrEmpty(codeChallengeMethod) &&
            !string.Equals(codeChallengeMethod, "S256", StringComparison.OrdinalIgnoreCase))
            return (null, "unsupported_code_challenge_method");

        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        using var conn = _db.Open();
        Sql.Exec(conn, """
            INSERT INTO oauth_auth_code (code, client_id, redirect_uri, code_challenge, code_challenge_method, scope, created_at, expires_at)
            VALUES ($code, $client, $redirect, $challenge, 'S256', $scope, $now, $expires)
            """,
            ("$code", code), ("$client", clientId), ("$redirect", redirectUri), ("$challenge", codeChallenge),
            ("$scope", string.IsNullOrWhiteSpace(scope) ? DefaultScope : scope!.Trim()),
            ("$now", now.ToString("O")), ("$expires", now.Add(CodeLifetime).ToString("O")));

        return (code, null);
    }

    public TokenResult? ExchangeCode(string code, string clientId, string redirectUri, string codeVerifier, out string? error)
    {
        error = null;
        using var conn = _db.Open();
        var rows = Sql.Query(conn, "SELECT * FROM oauth_auth_code WHERE code = $code", r => new
        {
            ClientId = r.GetString(1),
            RedirectUri = r.GetString(2),
            Challenge = r.GetString(3),
            Scope = r.GetString(5),
            ExpiresAt = DateTimeOffset.Parse(r.GetString(7)),
            UsedAt = r.GetStringOrNull("used_at")
        }, ("$code", code));

        if (rows.Count == 0) { error = "invalid_grant"; return null; }
        var record = rows[0];
        if (record.UsedAt is not null) { error = "code_already_used"; return null; }
        if (record.ExpiresAt < DateTimeOffset.UtcNow) { error = "code_expired"; return null; }
        if (!string.Equals(record.ClientId, clientId, StringComparison.Ordinal)) { error = "client_mismatch"; return null; }
        if (!string.Equals(record.RedirectUri, redirectUri, StringComparison.Ordinal)) { error = "redirect_uri_mismatch"; return null; }
        if (string.IsNullOrWhiteSpace(codeVerifier)) { error = "code_verifier_required"; return null; }
        if (!VerifyPkce(codeVerifier, record.Challenge)) { error = "invalid_code_verifier"; return null; }

        Sql.Exec(conn, "UPDATE oauth_auth_code SET used_at = $ts WHERE code = $code",
            ("$ts", DateTimeOffset.UtcNow.ToString("O")), ("$code", code));

        return Issue(conn, clientId, record.Scope, familyId: Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());
    }

    public TokenResult? Refresh(string refreshToken, string clientId, out string? error)
    {
        error = null;
        using var conn = _db.Open();
        var hash = Hash(refreshToken);
        var rows = Sql.Query(conn, """
            SELECT client_id, scope, expires_at, revoked_at, family_id FROM oauth_token
            WHERE token_hash = $hash AND kind = 'refresh'
            """, r => new
        {
            ClientId = r.GetString(0),
            Scope = r.GetString(1),
            ExpiresAt = DateTimeOffset.Parse(r.GetString(2)),
            RevokedAt = r.GetStringOrNull("revoked_at"),
            Family = r.GetStringOrNull("family_id")
        }, ("$hash", hash));

        if (rows.Count == 0) { error = "invalid_grant"; return null; }
        var record = rows[0];
        if (record.RevokedAt is not null)
        {
            // A refresh token that was already rotated being presented again means either a replay or a
            // stolen copy. Both are answered the same way: the whole family dies, so the copy the thief
            // is holding is worthless and the real client has to pair again. This is the reuse detection
            // OAuth 2.1 asks for, and it is why rotation alone is not enough.
            if (!string.IsNullOrWhiteSpace(record.Family))
                Sql.Exec(conn, "UPDATE oauth_token SET revoked_at = $ts WHERE family_id = $family AND revoked_at IS NULL",
                    ("$ts", DateTimeOffset.UtcNow.ToString("O")), ("$family", record.Family));
            error = "token_revoked";
            return null;
        }
        if (record.ExpiresAt < DateTimeOffset.UtcNow) { error = "token_expired"; return null; }
        if (!string.Equals(record.ClientId, clientId, StringComparison.Ordinal)) { error = "client_mismatch"; return null; }

        Sql.Exec(conn, "UPDATE oauth_token SET revoked_at = $ts WHERE token_hash = $hash",
            ("$ts", DateTimeOffset.UtcNow.ToString("O")), ("$hash", hash));

        return Issue(conn, clientId, record.Scope, record.Family);
    }

    /// <summary>
    /// The one client that belongs to this machine: created once, named, and never reachable from anywhere but loopback.
    /// A local tool should not have to walk a browser round trip every month to talk to the bridge it is installed with.
    /// </summary>
    public OAuthClient EnsureLocalClient(string name)
    {
        var existing = ListClients(500).FirstOrDefault(c => string.Equals(c.Kind, KindLocal, StringComparison.Ordinal));
        if (existing is not null) return existing;
        var now = DateTimeOffset.UtcNow;
        var clientId = "bridge-local-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        using var conn = _db.Open();
        Sql.Exec(conn, """
            INSERT INTO oauth_client (client_id, client_name, redirect_uris, created_at, kind, access)
            VALUES ($id, $name, '', $ts, $kind, $access)
            """,
            ("$id", clientId),
            ("$name", string.IsNullOrWhiteSpace(name) ? "this machine" : name.Trim()),
            ("$ts", now.ToString("O")),
            ("$kind", KindLocal),
            ("$access", AccessAsk));
        return GetClient(clientId)!;
    }

    /// <summary>
    /// A long-lived pair for the local client. Issued here rather than through a code exchange because the caller is
    /// already the owner on this machine's loopback, and it is refused for any other kind of client - a remote client
    /// asking for a long life is exactly what the authorization-code flow exists to decide.
    /// </summary>
    public TokenResult? IssueLocalToken(string clientId, int accessLifetimeSeconds, int refreshLifetimeSeconds)
    {
        var client = GetClient(clientId);
        if (client is null || !string.Equals(client.Kind, KindLocal, StringComparison.Ordinal) || client.IsRevoked) return null;
        using var conn = _db.Open();
        return Issue(conn, clientId, DefaultScope, familyId: "local-" + clientId,
            accessLifetimeSeconds: accessLifetimeSeconds, refreshLifetimeSeconds: refreshLifetimeSeconds);
    }

    private TokenResult Issue(Microsoft.Data.Sqlite.SqliteConnection conn, string clientId, string scope, string? familyId,
        int? accessLifetimeSeconds = null, int? refreshLifetimeSeconds = null)
    {
        var access = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var refresh = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        var accessLifetime = Math.Clamp(accessLifetimeSeconds ?? _options.AccessTokenLifetimeSeconds, 60, 31_536_000);
        var refreshLifetime = Math.Clamp(refreshLifetimeSeconds ?? _options.RefreshTokenLifetimeSeconds, accessLifetime, 31_536_000);

        Sql.Exec(conn, """
            INSERT INTO oauth_token (token_hash, kind, client_id, scope, issued_at, expires_at, family_id)
            VALUES ($hash, 'access', $client, $scope, $now, $expires, $family)
            """, ("$hash", Hash(access)), ("$client", clientId), ("$scope", scope),
            ("$now", now.ToString("O")), ("$expires", now.AddSeconds(accessLifetime).ToString("O")), ("$family", familyId));

        Sql.Exec(conn, """
            INSERT INTO oauth_token (token_hash, kind, client_id, scope, issued_at, expires_at, family_id)
            VALUES ($hash, 'refresh', $client, $scope, $now, $expires, $family)
            """, ("$hash", Hash(refresh)), ("$client", clientId), ("$scope", scope),
            ("$now", now.ToString("O")), ("$expires", now.AddSeconds(refreshLifetime).ToString("O")), ("$family", familyId));

        return new TokenResult(access, refresh, accessLifetime, scope, ClientId: clientId);
    }

    public TokenValidation ValidateAccessToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return new TokenValidation(false, null, null, "missing_token");
        using var conn = _db.Open();
        var rows = Sql.Query(conn, """
            SELECT client_id, scope, expires_at, revoked_at FROM oauth_token
            WHERE token_hash = $hash AND kind = 'access'
            """, r => new
        {
            ClientId = r.GetString(0),
            Scope = r.GetString(1),
            ExpiresAt = DateTimeOffset.Parse(r.GetString(2)),
            RevokedAt = r.GetStringOrNull("revoked_at")
        }, ("$hash", Hash(token!)));

        if (rows.Count == 0) return new TokenValidation(false, null, null, "unknown_token");
        var record = rows[0];
        if (record.RevokedAt is not null) return new TokenValidation(false, record.ClientId, record.Scope, "token_revoked");
        // Revoking a client revokes its tokens with it, and this is the second lock on the same door: a token row that
        // somehow outlived its client's revocation must not keep working.
        var client = GetClient(record.ClientId);
        if (client is not null && client.IsRevoked)
            return new TokenValidation(false, record.ClientId, record.Scope, "client_revoked");
        if (record.ExpiresAt < DateTimeOffset.UtcNow) return new TokenValidation(false, record.ClientId, record.Scope, "token_expired");
        return new TokenValidation(true, record.ClientId, record.Scope, null);
    }

    public void Revoke(string token)
    {
        using var conn = _db.Open();
        Sql.Exec(conn, "UPDATE oauth_token SET revoked_at = $ts WHERE token_hash = $hash AND revoked_at IS NULL",
            ("$ts", DateTimeOffset.UtcNow.ToString("O")), ("$hash", Hash(token)));
    }

    /// <summary>Creates a short-lived one-time pairing code the owner can read in the dashboard.</summary>
    public (string Code, DateTimeOffset ExpiresAt) CreatePairing(string? clientName)
    {
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(9)).ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        var expires = now.AddSeconds(Math.Clamp(_options.PairingWindowSeconds, 1, 3600));
        using var conn = _db.Open();
        Sql.Exec(conn, """
            INSERT INTO pairing_secret (id, secret_hash, created_at, expires_at, client_name)
            VALUES ($id, $hash, $now, $expires, $client)
            """, ("$id", Guid.NewGuid().ToString("N")), ("$hash", Hash(code)),
            ("$now", now.ToString("O")), ("$expires", expires.ToString("O")), ("$client", clientName));
        return (code, expires);
    }

    public TokenResult? RedeemPairing(string code, string? clientName, out string? error)
    {
        error = null;
        using var conn = _db.Open();
        var rows = Sql.Query(conn, """
            SELECT id, expires_at, used_at FROM pairing_secret WHERE secret_hash = $hash
            """, r => new { Id = r.GetString(0), Expires = DateTimeOffset.Parse(r.GetString(1)), UsedAt = r.GetStringOrNull("used_at") },
            ("$hash", Hash(code)));

        if (rows.Count == 0) { error = "invalid_pairing_code"; return null; }
        var record = rows[0];
        if (record.UsedAt is not null) { error = "pairing_code_already_used"; return null; }
        if (record.Expires < DateTimeOffset.UtcNow) { error = "pairing_code_expired"; return null; }

        Sql.Exec(conn, "UPDATE pairing_secret SET used_at = $ts WHERE id = $id",
            ("$ts", DateTimeOffset.UtcNow.ToString("O")), ("$id", record.Id));

        var clientId = "paired-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        Sql.Exec(conn, """
            INSERT INTO oauth_client (client_id, client_name, redirect_uris, created_at)
            VALUES ($id, $name, '', $ts)
            """, ("$id", clientId), ("$name", string.IsNullOrWhiteSpace(clientName) ? "paired client" : clientName!.Trim()),
            ("$ts", DateTimeOffset.UtcNow.ToString("O")));

        return Issue(conn, clientId, DefaultScope, familyId: Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());
    }

    public static bool VerifyPkce(string codeVerifier, string codeChallenge)
    {
        if (string.IsNullOrWhiteSpace(codeVerifier) || codeVerifier.Length < 43 || codeVerifier.Length > 128) return false;
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        var computed = Base64Url(hash);
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(computed), Encoding.ASCII.GetBytes(codeChallenge));
    }

    public static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
