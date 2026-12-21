using System.Security.Cryptography;
using System.Text;
using Bridge.Core.Configuration;
using Bridge.Core.Data;

namespace Bridge.Core.Security;

public sealed record OAuthClient(string ClientId, string ClientName, string[] RedirectUris, DateTimeOffset CreatedAt);

public sealed record TokenResult(string AccessToken, string RefreshToken, int ExpiresIn, string Scope, string TokenType = "Bearer");

public sealed record TokenValidation(bool Valid, string? ClientId, string? Scope, string? Reason);

/// <summary>
/// OAuth 2.1 authorization-code flow with PKCE (S256 only), opaque bearer tokens stored hashed,
/// refresh-token rotation, and a one-time pairing code that issues the same kind of token so the
/// bridge has exactly one authorization path at runtime.
/// </summary>
public sealed class OAuthService
{
    public const string DefaultScope = "bridge";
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
        using var conn = _db.Open();
        Sql.Exec(conn, """
            INSERT INTO oauth_client (client_id, client_name, redirect_uris, created_at)
            VALUES ($id, $name, $uris, $ts)
            """,
            ("$id", clientId),
            ("$name", string.IsNullOrWhiteSpace(clientName) ? "unnamed client" : clientName.Trim()),
            ("$uris", string.Join('\n', uris)),
            ("$ts", DateTimeOffset.UtcNow.ToString("O")));

        return new OAuthClient(clientId, clientName, uris, DateTimeOffset.UtcNow);
    }

    public OAuthClient? GetClient(string clientId)
    {
        using var conn = _db.Open();
        var rows = Sql.Query(conn, "SELECT * FROM oauth_client WHERE client_id = $id", r => new OAuthClient(
            r.GetString(0), r.GetString(1),
            r.GetString(2).Split('\n', StringSplitOptions.RemoveEmptyEntries),
            DateTimeOffset.Parse(r.GetString(3))), ("$id", clientId));
        return rows.Count == 0 ? null : rows[0];
    }

    public bool IsRedirectUriAllowed(OAuthClient client, string redirectUri)
        => client.RedirectUris.Any(u => string.Equals(u, redirectUri, StringComparison.Ordinal));

    /// <summary>
    /// A consent request the owner has actually been shown. The nonce is minted when the page is
    /// rendered, bound to every parameter of that specific request, single use and short lived, so a POST
    /// that nobody looked at cannot approve anything.
    /// </summary>
    private sealed record ConsentRequest(string ClientId, string RedirectUri, string CodeChallenge,
        string? CodeChallengeMethod, string? Scope, string? State, DateTimeOffset ExpiresAt);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ConsentRequest> _consents = new();

    public static readonly TimeSpan ConsentLifetime = TimeSpan.FromMinutes(5);

    public string CreateConsentRequest(string clientId, string redirectUri, string codeChallenge,
        string? codeChallengeMethod, string? scope, string? state)
    {
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        _consents[nonce] = new ConsentRequest(clientId, redirectUri, codeChallenge, codeChallengeMethod, scope, state,
            DateTimeOffset.UtcNow.Add(ConsentLifetime));
        SweepConsents();
        return nonce;
    }

    /// <summary>
    /// Consumes a nonce. Returns false when it is unknown, expired, already used, or does not match the
    /// parameters being submitted - which covers a replay, a stale page, and a form assembled by hand.
    /// </summary>
    public bool TryRedeemConsent(string? nonce, string clientId, string redirectUri, string codeChallenge,
        string? codeChallengeMethod, string? scope, string? state)
    {
        if (string.IsNullOrWhiteSpace(nonce)) return false;
        if (!_consents.TryRemove(nonce, out var request)) return false;
        if (request.ExpiresAt < DateTimeOffset.UtcNow) return false;
        return string.Equals(request.ClientId, clientId, StringComparison.Ordinal)
               && string.Equals(request.RedirectUri, redirectUri, StringComparison.Ordinal)
               && string.Equals(request.CodeChallenge, codeChallenge, StringComparison.Ordinal)
               && string.Equals(request.CodeChallengeMethod ?? "", codeChallengeMethod ?? "", StringComparison.Ordinal)
               && string.Equals(request.Scope ?? "", scope ?? "", StringComparison.Ordinal)
               && string.Equals(request.State ?? "", state ?? "", StringComparison.Ordinal);
    }

    private void SweepConsents()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in _consents)
            if (entry.Value.ExpiresAt < now) _consents.TryRemove(entry.Key, out _);
    }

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
        if (record.RevokedAt is not null) { error = "token_revoked"; return null; }
        if (record.ExpiresAt < DateTimeOffset.UtcNow) { error = "token_expired"; return null; }
        if (!string.Equals(record.ClientId, clientId, StringComparison.Ordinal)) { error = "client_mismatch"; return null; }

        Sql.Exec(conn, "UPDATE oauth_token SET revoked_at = $ts WHERE token_hash = $hash",
            ("$ts", DateTimeOffset.UtcNow.ToString("O")), ("$hash", hash));

        return Issue(conn, clientId, record.Scope, record.Family);
    }

    private TokenResult Issue(Microsoft.Data.Sqlite.SqliteConnection conn, string clientId, string scope, string? familyId)
    {
        var access = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var refresh = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        var accessLifetime = Math.Clamp(_options.AccessTokenLifetimeSeconds, 60, 86_400);
        var refreshLifetime = Math.Clamp(_options.RefreshTokenLifetimeSeconds, accessLifetime, 31_536_000);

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

        return new TokenResult(access, refresh, accessLifetime, scope);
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
