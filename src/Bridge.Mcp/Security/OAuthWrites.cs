using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Security;
using Bridge.Mcp.Core;

namespace Bridge.Mcp.Security;

/// <summary>
/// Where the OAuth writes go.
///
/// The tables are the store and a store with two writers loses one of them, so the choice between "the core writes" and
/// "the host writes" is made once, for the installation: if the core is running, every write - client, code, token,
/// rotation, revocation, pairing - is a call to the core, and the host writes nothing. If there is no core at all, the
/// host keeps its own path, because a bridge with no core still has to let its owner in.
///
/// What must never happen is a per-request fallback: a host that writes when the core happens to be slow is two writers
/// again, with the added insult that it is invisible.
///
/// Reads are not here on purpose. Reading a table is not writing it, and a bearer check on every request must not become
/// an HTTP round trip.
/// </summary>
public sealed class OAuthWrites
{
    private readonly OAuthService _local;
    private readonly CoreOauth? _core;

    public OAuthWrites(OAuthService local, CoreOauth? core)
    {
        _local = local;
        _core = core;
    }

    /// <summary>True when the core is the writer. Decided once, from whether the core came up with the host.</summary>
    public bool UsesCore => _core is { IsConfigured: true };

    public async Task<(string? ClientId, string? Error)> RegisterClientAsync(string name, IEnumerable<string> uris,
        CancellationToken ct = default)
    {
        if (!UsesCore)
        {
            try
            {
                var client = _local.RegisterClient(name, uris);
                return (client.ClientId, null);
            }
            catch (InvalidOperationException ex)
            {
                return (null, ex.Message);
            }
        }
        var id = await _core!.RegisterClientAsync(name, uris, ct);
        return id is null ? (null, "the bridge could not register that client") : (id, null);
    }

    public async Task<(string? Code, string? Error)> CreateCodeAsync(string clientId, string redirectUri,
        string challenge, string method, string? scope, CancellationToken ct = default)
    {
        if (!UsesCore)
        {
            var (code, error) = _local.CreateAuthorizationCode(clientId, redirectUri, challenge, method, scope);
            return (code, error);
        }
        var created = await _core!.CreateCodeAsync(clientId, redirectUri, challenge, method, scope, ct);
        return created is null
            ? (null, await _core.RefusalCodeAsync("core/oauth/code", new[]
            {
                ("client", clientId), ("redirect", redirectUri), ("challenge", challenge), ("method", method),
                ("scope", scope ?? "")
            }, ct) ?? "invalid_request")
            : (created, null);
    }

    public async Task<(TokenResult? Tokens, string? Error)> ExchangeAsync(string code, string clientId,
        string redirectUri, string verifier, CancellationToken ct = default)
    {
        if (!UsesCore)
        {
            var tokens = _local.ExchangeCode(code, clientId, redirectUri, verifier, out var error);
            return (tokens, error);
        }
        var issued = await _core!.ExchangeCodeAsync(code, clientId, redirectUri, verifier, ct);
        if (issued is not null) return (ToTokens(issued), null);
        return (null, await _core.RefusalCodeAsync("core/oauth/token", new[]
        {
            ("grant", "authorization_code"), ("code", code), ("client", clientId), ("redirect", redirectUri),
            ("verifier", verifier)
        }, ct) ?? "invalid_grant");
    }

    public async Task<(TokenResult? Tokens, string? Error)> RefreshAsync(string refreshToken, string clientId,
        CancellationToken ct = default)
    {
        if (!UsesCore)
        {
            var tokens = _local.Refresh(refreshToken, clientId, out var error);
            return (tokens, error);
        }
        var issued = await _core!.RefreshAsync(refreshToken, clientId, ct);
        if (issued is not null) return (ToTokens(issued), null);
        return (null, await _core.RefusalCodeAsync("core/oauth/token", new[]
        {
            ("grant", "refresh_token"), ("refresh", refreshToken), ("client", clientId)
        }, ct) ?? "invalid_grant");
    }

    public async Task RevokeAsync(string token, CancellationToken ct = default)
    {
        if (UsesCore) await _core!.RevokeAsync(token, ct);
        else _local.Revoke(token);
    }

    public async Task<(string? Code, DateTimeOffset Expires, string? Error)> CreatePairingAsync(string? name,
        int windowSeconds, CancellationToken ct = default)
    {
        if (!UsesCore)
        {
            var (code, expires) = _local.CreatePairing(name);
            return (code, expires, null);
        }
        var created = await _core!.CreatePairingAsync(name ?? "paired client", windowSeconds, ct);
        return created is null
            ? (null, DateTimeOffset.MinValue, "the bridge could not issue a pairing code")
            : (created.Value.Code, created.Value.Expires, null);
    }

    public async Task<(TokenResult? Tokens, string? Error)> RedeemPairingAsync(string code, string? name,
        CancellationToken ct = default)
    {
        if (!UsesCore)
        {
            var tokens = _local.RedeemPairing(code, name, out var error);
            return (tokens, error);
        }
        var issued = await _core!.RedeemPairingAsync(code, name, ct);
        if (issued is not null) return (ToTokens(issued), null);
        return (null, await _core.RefusalCodeAsync("core/oauth/pairing/redeem", new[]
        {
            ("code", code), ("name", name ?? "")
        }, ct) ?? "invalid_pairing_code");
    }

    public async Task<bool> RevokeClientAsync(string clientId, CancellationToken ct = default)
    {
        if (UsesCore) return await _core!.RevokeClientAsync(clientId, ct);
        return _local.RevokeClient(clientId, DateTimeOffset.UtcNow) is not null;
    }

    public async Task<(string? Access, bool Known, string? Error)> SetClientAccessAsync(string clientId, string access,
        CancellationToken ct = default)
    {
        if (!UsesCore)
        {
            var updated = _local.SetClientAccess(clientId, access);
            return updated is null
                ? (_local.GetClient(clientId) is null ? (null, false, "no such client") : (null, true, "a client is either read-only or reads and asks"))
                : (updated.Access, true, null);
        }
        var refusal = await _core!.RefusalCodeAsync("core/oauth/client/access", new[]
        {
            ("client", clientId), ("access", access)
        }, ct);
        return refusal is null
            ? (access.Trim().ToLowerInvariant(), true, null)
            : (null, !refusal.Contains("no such client"), refusal);
    }

    public async Task TouchClientAsync(string clientId, CancellationToken ct = default)
    {
        // A "last seen" stamp is not worth a round trip on every call: it is written when the client list is read instead,
        // and the list is what shows it.
        await Task.CompletedTask;
    }

    private static TokenResult ToTokens(CoreOauth.Issued issued) => new(
        issued.AccessToken, issued.RefreshToken, issued.ExpiresIn, issued.Scope, ClientId: issued.ClientId);
}
