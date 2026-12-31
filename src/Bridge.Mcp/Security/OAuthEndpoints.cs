using System.Net;
using System.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Logging;
using Bridge.Core.Security;
using Bridge.Mcp.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace Bridge.Mcp.Security;

/// <summary>
/// OAuth 2.1 authorization server for the bridge: discovery metadata, dynamic client registration,
/// the authorization-code flow with PKCE S256, token exchange, refresh rotation, revocation, and the
/// one-time pairing code that issues the same bearer tokens.
/// </summary>
public static class OAuthEndpoints
{
    public static void MapOAuth(this WebApplication app, BridgeOptions options, BridgeDatabase db, AuditJournal audit,
        Bridge.Mcp.Core.CoreOauth? coreOauth = null)
    {
        var oauth = new OAuthService(db, options.Security);
        // Where the writes go, decided once for this installation: the core when it is running, the host when there is no
        // core at all. Never per request - a host that writes because the core was slow is two writers again.
        var writes = new OAuthWrites(oauth, coreOauth);

        static string Issuer(HttpRequest request) => request.Scheme + "://" + request.Host;

        app.MapGet("/.well-known/oauth-authorization-server", (HttpRequest request) =>
        {
            var issuer = Issuer(request);
            return Results.Json(new
            {
                issuer,
                authorization_endpoint = issuer + "/oauth/authorize",
                token_endpoint = issuer + "/oauth/token",
                registration_endpoint = issuer + "/oauth/register",
                revocation_endpoint = issuer + "/oauth/revoke",
                response_types_supported = new[] { "code" },
                grant_types_supported = new[] { "authorization_code", "refresh_token" },
                code_challenge_methods_supported = new[] { "S256" },
                token_endpoint_auth_methods_supported = new[] { "none" },
                scopes_supported = new[] { OAuthService.DefaultScope }
            });
        });

        app.MapGet("/.well-known/oauth-protected-resource", (HttpRequest request) =>
        {
            var issuer = Issuer(request);
            return Results.Json(new
            {
                resource = issuer + options.Server.McpPath,
                authorization_servers = new[] { issuer },
                scopes_supported = new[] { OAuthService.DefaultScope },
                bearer_methods_supported = new[] { "header" },
                resource_name = Bridge.Core.Runtime.BridgeIdentity.DisplayName
            });
        });

        app.MapPost("/oauth/register", async (HttpRequest request) =>
        {
            var body = await ReadJsonAsync(request);
            if (body is null) return Results.BadRequest(new { error = "invalid_client_metadata" });

            var name = body.Value.TryGetProperty("client_name", out var n) ? n.GetString() : "unnamed client";
            var uris = new List<string>();
            if (body.Value.TryGetProperty("redirect_uris", out var list) && list.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var item in list.EnumerateArray())
                    if (item.GetString() is { } uri) uris.Add(uri);

            var (clientId, refusal) = await writes.RegisterClientAsync(name ?? "unnamed client", uris);
            if (clientId is null)
                return Results.BadRequest(new { error = "invalid_redirect_uri", error_description = refusal });
            audit.Record("oauth", "client_registered", "accepted", target: clientId,
                detail: (name ?? "unnamed client") + " -> " + string.Join(",", uris));
            return Results.Json(new
            {
                client_id = clientId,
                client_name = name ?? "unnamed client",
                redirect_uris = uris,
                token_endpoint_auth_method = "none",
                grant_types = new[] { "authorization_code", "refresh_token" },
                response_types = new[] { "code" }
            });
        });

        app.MapGet("/oauth/authorize", (HttpRequest request) =>
        {
            var query = request.Query;
            var clientId = query["client_id"].ToString();
            var redirectUri = query["redirect_uri"].ToString();
            var codeChallenge = query["code_challenge"].ToString();
            var method = query["code_challenge_method"].ToString();
            var state = query["state"].ToString();
            var scope = query["scope"].ToString();

            var client = oauth.GetClient(clientId);
            if (client is null) return Results.Content(ErrorPage("Unknown client", "This client is not registered with the bridge."), "text/html");
            if (!oauth.IsRedirectUriAllowed(client, redirectUri))
                return Results.Content(ErrorPage("Bad redirect", "That redirect URI is not registered for this client."), "text/html");
            if (string.IsNullOrWhiteSpace(codeChallenge))
                return Results.Content(ErrorPage("PKCE required", "The bridge only accepts authorization requests with a code_challenge (S256)."), "text/html");

            // The consent page may only be served to a browser on this machine, and only it may issue a
            // code. A request that arrived through the tunnel is told where to approve it instead.
            if (!IsLocalDirect(request))
                return Results.Content(ErrorPage("Approve this on the machine",
                    "A client asked for access to this bridge. This page cannot approve it over the internet. " +
                    "Open this link on the machine that runs the bridge and approve it there: " +
                    "https://127.0.0.1:" + options.Server.Port + "/oauth/authorize" + (request.QueryString.Value ?? "")),
                    "text/html");

            var consent = ConsentStore.Create(clientId, redirectUri, codeChallenge, method, scope, state);
            request.HttpContext.Response.Cookies.Append(ConsentCookie, consent.Csrf, ConsentCookieOptions(request));
            return Results.Content(ConsentPage(client.ClientName, string.IsNullOrWhiteSpace(scope) ? OAuthService.DefaultScope : scope, consent), "text/html");
        });

        // The decision comes from the consent page the bridge served, on this machine, with the
        // double-submit token it set. Nothing about the request is taken from the form: the pending
        // record decides which client, redirect URI and challenge are authorized, so neither can be
        // swapped between the page and the approval.
        app.MapPost("/oauth/authorize", async (HttpRequest request) =>
        {
            if (!IsLocalDirect(request))
                return Results.Content(ErrorPage("Not approved",
                    "A request to authorize a client is only accepted on the machine that runs the bridge."), "text/html");

            var form = await request.ReadFormAsync();
            var requestId = form["request_id"].ToString();
            var submitted = form["csrf"].ToString();
            var approved = string.Equals(form["decision"].ToString(), "approve", StringComparison.OrdinalIgnoreCase);

            var pending = ConsentStore.Find(requestId);
            if (pending is null)
                return Results.Content(ErrorPage("Expired",
                    "This approval request has expired or was already used. Start the client's sign-in again."), "text/html");

            // The cookie is checked before anything is consumed: a bad attempt must not burn the pending
            // approval, or a stranger could cancel the owner's sign-in by posting a wrong token.
            var cookie = request.Cookies[ConsentCookie];
            if (string.IsNullOrEmpty(cookie) || !FixedEquals(cookie, submitted) || !FixedEquals(submitted, pending.Csrf))
            {
                audit.Record("oauth", "authorization", "denied", target: pending.ClientId,
                    detail: "consent form did not carry the token the bridge set");
                return Results.Content(ErrorPage("Refused",
                    "The approval did not come from the consent page the bridge served."), "text/html");
            }

            // Consumed atomically: two approvals arriving at once must not both turn one record into a
            // code. Take-and-remove is one step, so exactly one of them can win.
            var consent = ConsentStore.Take(requestId);
            if (consent is null)
                return Results.Content(ErrorPage("Expired",
                    "This approval request has expired or was already used. Start the client's sign-in again."), "text/html");

            request.HttpContext.Response.Cookies.Delete(ConsentCookie, ConsentCookieOptions(request));

            var client = oauth.GetClient(consent.ClientId);
            if (client is null)
                return Results.Content(ErrorPage("Unknown client", "This client is not registered with the bridge."), "text/html");

            var separator = consent.RedirectUri.Contains('?') ? '&' : '?';
            if (!approved)
            {
                audit.Record("oauth", "authorization", "denied", target: consent.ClientId, detail: "owner declined the consent prompt");
                return Results.Redirect(consent.RedirectUri + separator + "error=access_denied" + StateSuffix(consent.State));
            }

            var (code, error) = await writes.CreateCodeAsync(consent.ClientId, consent.RedirectUri, consent.CodeChallenge, consent.Method, consent.Scope);
            if (code is null)
                return Results.Redirect(consent.RedirectUri + separator + "error=" + WebUtility.UrlEncode(error) + StateSuffix(consent.State));

            audit.Record("oauth", "authorization", "granted", target: consent.ClientId,
                detail: "authorization code issued to " + client.ClientName + " after approval on the machine");
            return Results.Redirect(consent.RedirectUri + separator + "code=" + WebUtility.UrlEncode(code) + StateSuffix(consent.State));
        });

        app.MapPost("/oauth/token", async (HttpRequest request) =>
        {
            // The token endpoint is reachable from the internet once the tunnel is on, so a request with
            // the wrong content type must be a 400, not an unhandled exception per request.
            IFormCollection form;
            try { form = await request.ReadFormAsync(); }
            catch
            {
                return TokenError("invalid_request",
                    "send the body as application/x-www-form-urlencoded, with grant_type, refresh_token "
                    + "and client_id as form fields; a JSON body is not read here");
            }
            var grantType = form["grant_type"].ToString();

            // On the tunnel origin this endpoint does one job: exchange a refresh token that a client
            // already holds. The authorization-code exchange stays loopback-only, because the code comes
            // from the browser consent flow, which is not exposed. A paired client renews itself for the
            // refresh token's lifetime instead of needing the owner at the keyboard every hour.
            if (request.HttpContext.Connection.LocalPort == options.Tunnel.OriginPort &&
                !string.Equals(grantType, "refresh_token", StringComparison.Ordinal))
            {
                audit.Record("oauth", "token_issued", "denied",
                    detail: "grant " + grantType + " refused on the tunnel origin; only refresh_token is accepted there");
                return TokenError("unsupported_grant_type",
                    "only grant_type=refresh_token is accepted on this address; the authorization-code "
                    + "exchange happens on the machine itself, not through the tunnel");
            }

            if (string.Equals(grantType, "authorization_code", StringComparison.Ordinal))
            {
                var (tokens, error) = await writes.ExchangeAsync(form["code"].ToString(), form["client_id"].ToString(),
                    form["redirect_uri"].ToString(), form["code_verifier"].ToString());
                if (tokens is null) return TokenError(error ?? "invalid_grant");
                audit.Record("oauth", "token_issued", "accepted", target: form["client_id"].ToString(), detail: "authorization_code");
                return Results.Json(TokenPayload(tokens));
            }

            if (string.Equals(grantType, "refresh_token", StringComparison.Ordinal))
            {
                var (tokens, error) = await writes.RefreshAsync(form["refresh_token"].ToString(), form["client_id"].ToString());
                if (tokens is null) return TokenError(error ?? "invalid_grant");
                audit.Record("oauth", "token_issued", "accepted", target: form["client_id"].ToString(), detail: "refresh_token rotated");
                return Results.Json(TokenPayload(tokens));
            }

            return TokenError("unsupported_grant_type",
                "grant_type must be refresh_token, or authorization_code on the machine itself");
        });

        app.MapPost("/oauth/revoke", async (HttpRequest request) =>
        {
            IFormCollection form;
            try { form = await request.ReadFormAsync(); }
            catch { return TokenError("invalid_request"); }
            var token = form["token"].ToString();
            if (!string.IsNullOrWhiteSpace(token))
            {
                await writes.RevokeAsync(token);
                audit.Record("oauth", "token_revoked", "accepted", detail: "client requested revocation");
            }
            return Results.Ok(new { revoked = true });
        });

        // Pairing: the owner reads a short code in the dashboard and pastes it into the client once.
        if (options.Security.AllowPairingFallback)
        {
            app.MapPost("/pair", async (HttpRequest request) =>
            {
                var body = await ReadJsonAsync(request);
                if (body is null) return Results.BadRequest(new { error = "invalid_request" });
                var code = body.Value.TryGetProperty("code", out var c) ? c.GetString() : null;
                var name = body.Value.TryGetProperty("client_name", out var n) ? n.GetString() : null;
                if (string.IsNullOrWhiteSpace(code)) return Results.BadRequest(new { error = "code_required" });

                var (tokens, error) = await writes.RedeemPairingAsync(code!, name);
                if (tokens is null)
                {
                    // A code that is already spent must stop being shown on the page: a code the owner can
                    // still read and paste is a code he will paste into an error he cannot explain.
                    if (error == "pairing_code_already_used")
                        Bridge.Core.Security.ClientPairingCodeStore.Clear(options.DataDirectory);
                    audit.Record("oauth", "pairing", "denied", detail: error ?? "invalid_pairing_code");
                    return Results.Json(new { error }, statusCode: StatusCodes.Status400BadRequest);
                }

                Bridge.Core.Security.ClientPairingCodeStore.Clear(options.DataDirectory);

                audit.Record("oauth", "pairing", "accepted", target: name, detail: "pairing code redeemed");
                return Results.Json(TokenPayload(tokens));
            });
        }
    }

    private static string StateSuffix(string? state)
        => string.IsNullOrEmpty(state) ? "" : "&state=" + WebUtility.UrlEncode(state);

    private static object TokenPayload(TokenResult tokens) => new
    {
        access_token = tokens.AccessToken,
        token_type = tokens.TokenType,
        expires_in = tokens.ExpiresIn,
        refresh_token = tokens.RefreshToken,
        scope = tokens.Scope,
        // The client needs this to refresh: /oauth/token requires it, and a paired client has no other
        // way to learn which client id it was issued under.
        client_id = tokens.ClientId
    };

    /// <summary>
    /// A refusal that says what to fix. The base sentence is unchanged so a client that matches on it keeps
    /// working; <paramref name="detail"/> is appended when the reason is something the caller can act on.
    /// A wrong content type used to answer "refused" and nothing else, which costs a client author a round
    /// of guessing at the one moment they have no other way in.
    /// </summary>
    private static IResult TokenError(string error, string? detail = null) => Results.Json(new
    {
        error,
        error_description = detail is null
            ? "the token request was refused"
            : "the token request was refused: " + detail
    }, statusCode: StatusCodes.Status400BadRequest);

    /// <summary>
    /// The largest JSON body these routes will read: client metadata and a pairing code, with room to
    /// spare. Without it the endpoint buffered whatever arrived, so an unauthenticated caller could make
    /// the bridge hold a body as large as the server's own limit for no reason.
    /// </summary>
    internal const long MaxJsonBytes = 16 * 1024;

    private static async Task<System.Text.Json.JsonElement?> ReadJsonAsync(HttpRequest request)
    {
        if (request.ContentLength is > MaxJsonBytes) return null;
        try
        {
            using var document = await System.Text.Json.JsonDocument.ParseAsync(request.Body);
            return document.RootElement.Clone();
        }
        catch { return null; }
    }

    private static string ConsentPage(string clientName, string scope, Consent consent)
    {
        static string H(string value) => WebUtility.HtmlEncode(value ?? "");
        var builder = new StringBuilder();
        builder.Append("""
            <!doctype html><html><head><meta charset="utf-8"><title>Authorize a client</title>
            <style>
              body{background:#0b1220;color:#e7eef9;font-family:Segoe UI,system-ui,sans-serif;margin:0;padding:48px}
              .card{max-width:560px;margin:0 auto;background:#111c2e;border:1px solid #1e3050;border-radius:10px;padding:28px}
              h1{font-size:18px;margin:0 0 4px} .muted{color:#8fa3bf;font-size:13px}
              .client{font-size:20px;font-weight:600;margin:18px 0 6px;color:#22d3ee}
              ul{color:#8fa3bf;font-size:13px;line-height:1.6}
              button{border:0;border-radius:6px;padding:10px 18px;font-size:14px;cursor:pointer;margin-right:10px}
              .approve{background:#22d3ee;color:#06121c;font-weight:600} .deny{background:#1e3050;color:#e7eef9}
            </style></head><body><div class="card">
            <h1>" + Bridge.Core.Runtime.BridgeIdentity.DisplayName + "</h1>
            <div class="muted">A client is asking for permission to control this machine.</div>
            """);
        builder.Append("<div class=\"client\">").Append(H(clientName)).Append("</div>");
        builder.Append("<div class=\"muted\">Scope: ").Append(H(scope)).Append("</div>");
        builder.Append("<ul><li>Read and run commands as your Windows user</li><li>See your screens and windows</li>");
        builder.Append("<li>Act through the tools your permission profile allows</li><li>Every call is written to the audit journal</li></ul>");
        builder.Append("<form method=\"post\" action=\"/oauth/authorize\">");
        builder.Append("<input type=\"hidden\" name=\"request_id\" value=\"").Append(H(consent.RequestId)).Append("\">");
        builder.Append("<input type=\"hidden\" name=\"csrf\" value=\"").Append(H(consent.Csrf)).Append("\">");
        builder.Append("<button class=\"approve\" name=\"decision\" value=\"approve\">Allow</button>");
        builder.Append("<button class=\"deny\" name=\"decision\" value=\"deny\">Deny</button>");
        builder.Append("</form></div></body></html>");
        return builder.ToString();
    }

    private static string ErrorPage(string title, string detail)
    {
        static string H(string value) => WebUtility.HtmlEncode(value ?? "");
        return "<!doctype html><html><head><meta charset=\"utf-8\"><title>" + H(title) + "</title></head>" +
               "<body style=\"background:#0b1220;color:#e7eef9;font-family:Segoe UI,sans-serif;padding:48px\">" +
               "<h1 style=\"font-size:18px\">" + H(title) + "</h1><p style=\"color:#8fa3bf\">" + H(detail) + "</p></body></html>";
    }
    private const string ConsentCookie = "bridge_consent";

    private static readonly string[] ForwardingHeaders = { "CF-Connecting-IP", "X-Forwarded-For", "X-Real-IP", "Forwarded" };

    /// <summary>
    /// True only when the request reached the loopback listener directly: from this machine and with no
    /// forwarding header. Traffic through the tunnel also arrives from 127.0.0.1, so the absence of a
    /// forwarding header is the part that matters.
    /// </summary>
    internal static bool IsLocalDirect(HttpRequest request)
    {
        var connection = request.HttpContext.Connection;
        if (connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote)) return false;
        foreach (var header in ForwardingHeaders)
            if (request.Headers.ContainsKey(header)) return false;
        return true;
    }

    private static CookieOptions ConsentCookieOptions(HttpRequest request) => new()
    {
        HttpOnly = true,
        Secure = request.IsHttps,
        SameSite = SameSiteMode.Strict,
        Path = "/oauth",
        MaxAge = TimeSpan.FromMinutes(5)
    };

    internal static bool FixedEquals(string a, string b)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    internal sealed record Consent(string RequestId, string Csrf, string ClientId, string RedirectUri,
        string CodeChallenge, string Method, string Scope, string State, DateTimeOffset ExpiresAt);

    /// <summary>
    /// The pending consent requests. The record, not the form, decides what is being authorized, so the
    /// redirect URI and the PKCE challenge cannot be swapped between the page and the decision.
    /// </summary>
    internal static class ConsentStore
    {
        private static readonly ConcurrentDictionary<string, Consent> Pending = new();
        private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

        public static Consent Create(string clientId, string redirectUri, string codeChallenge, string method,
            string scope, string state)
        {
            Sweep();
            var consent = new Consent(
                Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant(),
                Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
                clientId, redirectUri, codeChallenge, method, scope, state, DateTimeOffset.UtcNow.Add(Lifetime));
            Pending[consent.RequestId] = consent;
            return consent;
        }

        /// <summary>
        /// Removes and returns the record in one step. Find-then-Remove lets two concurrent approvals both
        /// find it; this cannot, so exactly one of them can turn a pending consent into a code.
        /// </summary>
        public static Consent? Take(string requestId)
        {
            if (string.IsNullOrEmpty(requestId)) return null;
            if (!Pending.TryRemove(requestId, out var consent)) return null;
            return consent.ExpiresAt <= DateTimeOffset.UtcNow ? null : consent;
        }

        public static Consent? Find(string requestId)
        {
            if (string.IsNullOrEmpty(requestId)) return null;
            if (!Pending.TryGetValue(requestId, out var consent)) return null;
            if (consent.ExpiresAt <= DateTimeOffset.UtcNow) { Pending.TryRemove(requestId, out _); return null; }
            return consent;
        }

        public static void Remove(string requestId) => Pending.TryRemove(requestId, out _);

        private static void Sweep()
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var pair in Pending)
                if (pair.Value.ExpiresAt <= now) Pending.TryRemove(pair.Key, out _);
        }
    }
}

/// <summary>Requires a valid bearer token on the MCP endpoint when OAuth is enabled.</summary>
public static class BearerAuth
{
    public static async Task InvokeAsync(HttpContext context, RequestDelegate next, BridgeOptions options,
        OAuthService oauth, AuditJournal audit, BridgeRuntime runtime)
    {
        // The plain HTTP tool path is authenticated exactly like the MCP path. It is named here on purpose:
        // a route that skipped this would be an unauthenticated proxy into the tool surface.
        // Every door onto the tool registry is named here. A new door that is not is an unauthenticated proxy
        // into the tool surface, which is why the OpenAI pair is listed rather than pattern-matched.
        var needsToken = context.Request.Path.StartsWithSegments(options.Server.McpPath)
                         || context.Request.Path.StartsWithSegments(Public.ToolCallEndpoint.Path)
                         || context.Request.Path.StartsWithSegments(Public.OpenAiToolsEndpoint.ToolsPath)
                         || context.Request.Path.StartsWithSegments(Public.OpenAiToolsEndpoint.CallPath);

        if (!options.Security.RequireOAuth || !needsToken)
        {
            await next(context);
            return;
        }

        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : null;
        var validation = oauth.ValidateAccessToken(token);

        if (!validation.Valid)
        {
            audit.Record("oauth", "bearer_auth", "denied", detail: validation.Reason ?? "invalid token");
            var issuer = context.Request.Scheme + "://" + context.Request.Host;
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate =
                "Bearer resource_metadata=\"" + issuer + "/.well-known/oauth-protected-resource\"";
            await context.Response.WriteAsJsonAsync(new
            {
                error = "invalid_token",
                error_description = Sentence(oauth, validation),
                reason = validation.Reason
            });
            return;
        }

        // The local client belongs to this machine and only works on it: its token lives in a file on disk, so a copy of
        // that file taken off the machine must be worthless. Loopback is the boundary, checked on every call rather than
        // at issue time, because where a token is used is not where it was made.
        if (oauth.GetClient(validation.ClientId!) is { Kind: OAuthService.KindLocal } localClient)
        {
            var remote = context.Connection.RemoteIpAddress;
            if (remote is not null && !System.Net.IPAddress.IsLoopback(remote))
            {
                audit.Record("oauth", "bearer_auth", "denied", target: localClient.ClientId,
                    detail: "the local client was used from " + remote + ", which is not this machine");
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "invalid_token",
                    error_description = "the client \"" + localClient.ClientName
                        + "\" only works on the machine it is installed on. Use a paired client from anywhere else.",
                    reason = "local_client_off_machine"
                });
                return;
            }
        }

        // The connection row, written here because here is where the client is known.
        (context.RequestServices.GetService(typeof(Bridge.Mcp.BridgeHost.ConnectionRecorder))
            as Bridge.Mcp.BridgeHost.ConnectionRecorder)?.Record(
                context.Request.Headers["Mcp-Session-Id"].ToString(), validation.ClientId, context);

        // Who is acting, for the audit journal: the client this token was issued to, and a short
        // fingerprint of the token itself, so two clients of the same kind are distinguishable without
        // ever writing a usable token into a log.
        context.Items[ClientItem] = validation.ClientId;
        context.Items[TokenItem] = Fingerprint(token);

        await next(context);
    }

    /// <summary>
    /// What the caller is told, in words. "token_revoked" is a code for a log; a person or an agent that has just been
    /// cut off needs to know whether to wait, refresh, or ask for a new pairing code - and whether somebody decided
    /// this or it simply ran out.
    /// </summary>
    public static string Sentence(OAuthService oauth, TokenValidation validation)
    {
        switch (validation.Reason)
        {
            case "client_revoked":
            case "token_revoked":
            {
                var client = string.IsNullOrWhiteSpace(validation.ClientId) ? null : oauth.GetClient(validation.ClientId);
                var who = client is null ? "this client" : "the client \"" + client.ClientName + "\"";
                return who + " was revoked on this machine, so its tokens stop working. Nothing was run; "
                       + "ask the owner for a new pairing code if it should be allowed back.";
            }
            case "token_expired":
                return "this token expired. Refresh it, or ask the owner for a new pairing code.";
            default:
                return "a valid bearer token is required. Ask the owner for a pairing code.";
        }
    }

    public const string ClientItem = "bridge.client_id";
    public const string TokenItem = "bridge.token_fingerprint";

    /// <summary>A 12-hex-character SHA-256 prefix of the token. Not reversible into the token.</summary>
    public static string Fingerprint(string? token)
        => string.IsNullOrEmpty(token)
            ? "none"
            : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)))[..12].ToLowerInvariant();
}


