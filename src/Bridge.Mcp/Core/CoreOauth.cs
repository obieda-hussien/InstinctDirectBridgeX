using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bridge.Mcp.Core;

/// <summary>
/// The host's end of the core's OAuth routes.
///
/// The tables are the store, and a store with two writers loses one of them. Everything that writes them - a client
/// record, a pairing code, a code, a token, a rotation, a revocation - is a route on the core's door, and the host asks.
/// Reads stay local: reading the same table is not writing it, and a bearer check on every request should not become an
/// HTTP round trip.
///
/// A core that does not answer is a sentence, never a silent success: a token the host believes it issued and the core
/// never stored is a client that fails at its next call with no explanation anywhere.
/// </summary>
public sealed class CoreOauth
{
    private readonly CoreDoor _core;

    public CoreOauth(CoreDoor core) => _core = core;

    public bool IsConfigured => _core.IsConfigured;

    public sealed record Issued(string AccessToken, string RefreshToken, int ExpiresIn, string Scope, string ClientId);

    public async Task<string?> RegisterClientAsync(string name, IEnumerable<string> redirectUris, CancellationToken ct = default)
    {
        // One redirect per line: the shape the column already holds, so the core does not grow a JSON array parser for
        // one field.
        var body = Body(("name", name), ("uris", string.Join('\n', redirectUris)));
        var answer = await PostAsync("core/oauth/client/register", body, ct);
        return answer is { Ok: true } ? Text(answer, "client") : null;
    }

    public async Task<(string Code, DateTimeOffset Expires)?> CreatePairingAsync(string name, int windowSeconds,
        CancellationToken ct = default)
    {
        var body = Body(("name", name), ("window", windowSeconds.ToString()));
        var answer = await PostAsync("core/oauth/pairing", body, ct);
        if (answer is not { Ok: true }) return null;
        var code = Text(answer, "code");
        var expires = answer.Data?["expires"]?.GetValue<long>() ?? 0;
        return code is null ? null : (code, DateTimeOffset.FromUnixTimeSeconds(expires));
    }

    public async Task<Issued?> RedeemPairingAsync(string code, string? name, CancellationToken ct = default)
        => FromAnswer(await PostAsync("core/oauth/pairing/redeem", Body(("code", code), ("name", name ?? "")), ct));

    public async Task<string?> CreateCodeAsync(string clientId, string redirectUri, string challenge, string method,
        string? scope, CancellationToken ct = default)
    {
        var body = Body(("client", clientId), ("redirect", redirectUri), ("challenge", challenge), ("method", method),
            ("scope", scope ?? ""));
        var answer = await PostAsync("core/oauth/code", body, ct);
        return answer is { Ok: true } ? Text(answer, "code") : null;
    }

    public async Task<Issued?> ExchangeCodeAsync(string code, string clientId, string redirectUri, string verifier,
        CancellationToken ct = default)
        => FromAnswer(await PostAsync("core/oauth/token",
            Body(("grant", "authorization_code"), ("code", code), ("client", clientId), ("redirect", redirectUri),
                ("verifier", verifier)), ct));

    public async Task<Issued?> RefreshAsync(string refreshToken, string clientId, CancellationToken ct = default)
        => FromAnswer(await PostAsync("core/oauth/token",
            Body(("grant", "refresh_token"), ("refresh", refreshToken), ("client", clientId)), ct));

    public async Task<bool> RevokeAsync(string token, CancellationToken ct = default)
        => await PostAsync("core/oauth/revoke", Body(("token", token)), ct) is { Ok: true };

    public async Task<bool> RevokeClientAsync(string clientId, CancellationToken ct = default)
        => await PostAsync("core/oauth/client/revoke", Body(("client", clientId)), ct) is { Ok: true };

    /// <summary>
    /// The machine code the core gave for a refusal - the protocol's word, not the sentence a person reads. The endpoints
    /// answer clients with these codes, so a sentence here would break every client that matches on `error`.
    /// </summary>
    public async Task<string?> RefusalCodeAsync(string route, IEnumerable<(string Key, string Value)> fields,
        CancellationToken ct = default)
        => (await PostAsync(route, Body(fields.ToArray()), ct))?.Code;

    private static Issued? FromAnswer(CoreAnswer? answer)
    {
        if (answer is not { Ok: true }) return null;
        var access = Text(answer, "access");
        var refresh = Text(answer, "refresh");
        if (access is null || refresh is null) return null;
        return new Issued(access, refresh, answer.Data?["expires_in"]?.GetValue<int>() ?? 0,
            Text(answer, "scope") ?? "bridge", Text(answer, "client") ?? "");
    }

    private async Task<CoreAnswer?> PostAsync(string route, string body, CancellationToken ct)
    {
        if (!_core.IsConfigured) return null;
        try
        {
            var page = await _core.PostAsync(route, Encoding.UTF8.GetBytes(body), ct);
            if (page is null) return null;
            var parsed = JsonNode.Parse(Encoding.UTF8.GetString(page.Body)) as JsonObject;
            if (parsed is null) return null;
            var ok = parsed["ok"]?.GetValue<bool>() == true;
            var error = parsed["error"]?.GetValue<string>();
            var code = parsed["code"]?.GetValue<string>();
            return new CoreAnswer(ok, parsed, error ?? (ok ? null : "the core refused without a reason"), code);
        }
        catch (Exception)
        {
            // A core that cannot be reached is not an answer; the caller turns null into its own sentence.
            return null;
        }
    }

    private static string Body(params (string Key, string Value)[] fields)
    {
        var node = new JsonObject();
        foreach (var (key, value) in fields) node[key] = value;
        return node.ToJsonString();
    }

    private static string? Text(CoreAnswer? answer, string field)
        => answer?.Data?[field]?.GetValue<string>();
}
